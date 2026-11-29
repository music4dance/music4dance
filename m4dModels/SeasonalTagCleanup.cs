using System.Text.RegularExpressions;

namespace m4dModels;

/// <summary>
/// Finds, and removes, two kinds of seasonal tag that don't belong to the song
/// (see architecture/plans/genre-tag-quality.md):
/// <list type="bullet">
/// <item>Song tags a Spotify-generated mix playlist added on import (its Halloween and Holiday
///   tags), unless a playlist a person put together, imported as the same user, has the song
///   and carries the same tag.</item>
/// <item>Spotify's holiday genres (Christmas, Holiday, ...). Spotify gave every song an artist's
///   genres, so one Christmas album tags all of an artist's songs. One is kept only when something
///   else says the song is a holiday song: the title or an album name, another source's holiday
///   genre, or a Christmas or Holiday tag (a Holiday tag doesn't count on a song tagged
///   Halloween, since Halloween playlists add Holiday too).</item>
/// </list>
/// A removal is a <c>Tag-</c> edit by the user that added the tag, so it shows in the song's
/// history and can be reversed; nobody else's tags change. Dance ratings and dance tags from the
/// mixes are kept.
/// </summary>
public class SeasonalTagCleanup
{
    public const string MixReason = "Spotify-generated mix";
    public const string GenreReason = "Spotify artist genre";

    public sealed record Removal(string UserName, TagList Tags, string Reason);

    private sealed record Source(string UserName, string PlaylistId, TagList Tags, HashSet<string> TrackIds);

    private static readonly Regex s_holidayGenre = new(
        "christmas|holiday|xmas|navidad|weihnacht", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Deliberately broad: a match keeps a Spotify holiday genre, so a false match only leaves a
    // tag in place
    private static readonly Regex s_holidayText = new(
        @"christmas|xmas|x-mas|holiday|santa|claus|snow|winter|jingle|sleigh|no[eë]l|navidad|navide|" +
        @"mistletoe|reindeer|rudolph|frosty|grinch|carol|merry|wonderland|december|nutcracker|" +
        @"hanukkah|chanukah|weihnacht|silent night|stille nacht|noche de paz|tannenbaum|bells|" +
        @"new year|auld lang|yule|nativity|bethlehem|manger|angel|holy|hallelujah|gloria|feliz|" +
        @"holly|gingerbread|chestnut|o come|joy to the world|little drummer|cold outside|natale|" +
        @"nadal|kerst|advent|three kings|reyes|present|season",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly List<Source> _mixes;
    private readonly List<Source> _curated;
    private readonly string _spotifyUser = MusicService.GetService(ServiceType.Spotify).User;

    /// <param name="playlists">
    /// Every <c>SongsFromSpotify</c> playlist, deleted ones included, each with the user name its
    /// songs were imported as (the stored spelling: tag lookups are case-sensitive).
    /// </param>
    public SeasonalTagCleanup(IEnumerable<(PlayList Playlist, string UserName)> playlists)
    {
        var sources = playlists
            .Where(p => p.Playlist.Type == PlayListType.SongsFromSpotify && p.UserName != null)
            .Select(p => (p.Playlist, Source: new Source(
                p.UserName, p.Playlist.Id, new TagList(p.Playlist.SplitTags().SongTags),
                [.. p.Playlist.SongIdList ?? []])))
            .Where(p => !p.Source.Tags.IsEmpty)
            .ToList();

        _mixes = [.. sources.Where(p => p.Playlist.IsSpotifyGeneratedMix).Select(p => p.Source)];
        _curated = [.. sources.Where(p => !p.Playlist.IsSpotifyGeneratedMix).Select(p => p.Source)];
    }

    public IReadOnlyList<string> MixPlaylistIds => [.. _mixes.Select(m => m.PlaylistId)];

    /// <summary>The tags to remove from <paramref name="song"/>, by user; empty when none.</summary>
    public IReadOnlyList<Removal> Plan(Song song)
    {
        if (song == null || song.IsNull)
        {
            return [];
        }

        var tracks = Tracks.For(song);
        var users = song.SongProperties
            .Where(p => p.BaseName is Song.UserField or Song.UserProxy)
            .Select(p => new ModifiedRecord(p.Value).UserName)
            .Where(u => !string.IsNullOrEmpty(u))
            .Distinct()
            .ToList();
        var userTags = users.ToDictionary(u => u, u => song.GetUserTags(u).Tags);

        var removals = PlanMixRemovals(tracks, userTags);
        foreach (var removal in removals)
        {
            userTags[removal.UserName] = Except(userTags[removal.UserName], removal.Tags.Tags);
        }

        var genre = PlanGenreRemoval(song, userTags);
        if (genre != null)
        {
            removals.Add(genre);
        }

        return removals;
    }

    /// <summary>
    /// Appends a <c>Tag-</c> edit to <paramref name="song"/> for each removal, as the user that
    /// added the tags. Returns the removals that changed the song: one is skipped when its user
    /// has no account, or when none of its tags are still there.
    /// </summary>
    public static IReadOnlyList<Removal> Apply(Song song, IEnumerable<Removal> removals,
        Func<string, ApplicationUser> findUser, DanceStatsInstance stats, DateTime? time = null)
    {
        var applied = new List<Removal>();
        foreach (var removal in removals)
        {
            var user = findUser(removal.UserName);
            if (user == null)
            {
                continue;
            }

            song.CreateEditProperties(user, Song.EditCommand, time);
            var removed = song.RemoveTags(removal.Tags.ToString(), user.UserName, stats, song);
            if (removed.IsEmpty)
            {
                song.RemoveEditProperties(Song.EditCommand);
            }
            else
            {
                applied.Add(removal with { Tags = removed });
            }
        }

        return applied;
    }

    /// <summary>
    /// What ties a song to the playlists that imported it. A playlist's SongIds hold the Spotify
    /// id the song had when it was imported, which can later move (a merge, an unmerge, sorting
    /// out a shared id), so the <c>Playlist=</c> an import records in the song's own history
    /// counts too. That record is only there when the import created the song: an import that
    /// merged into an existing song leaves an edit block without it, so SongIds are still needed.
    /// </summary>
    /// <param name="Current">The song's Spotify ids now.</param>
    /// <param name="Ever">Every Spotify id the song's history has given it, removed ones too.</param>
    /// <param name="Recorded">The playlists the song's history names as importing it.</param>
    private sealed record Tracks(HashSet<string> Current, HashSet<string> Ever, HashSet<string> Recorded)
    {
        public static Tracks For(Song song)
        {
            var spotify = MusicService.GetService(ServiceType.Spotify);
            var current = song.GetPurchaseIds(spotify).ToHashSet();
            var key = spotify.BuildPurchaseKey(PurchaseType.Song);
            var ever = song.SongProperties
                .Where(p => p.BaseName == Song.PurchaseField && p.Qualifier == key && !p.IsNull)
                .SelectMany(p => p.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(id => id.Split('[')[0])
                .Concat(current)
                .ToHashSet();
            var recorded = song.SongProperties
                .Where(p => p.BaseName == Song.PlaylistField && !p.IsNull)
                .Select(p => p.Value.Trim())
                .ToHashSet();
            return new Tracks(current, ever, recorded);
        }

        // Removing a tag takes the stronger evidence: the song's id now, or its own record
        public bool ImportedBy(Source source) =>
            source.TrackIds.Overlaps(Current) || Recorded.Contains(source.PlaylistId);

        // Keeping one takes any: an id the song has had at any time counts
        public bool MayHaveBeenImportedBy(Source source) =>
            source.TrackIds.Overlaps(Ever) || Recorded.Contains(source.PlaylistId);
    }

    private List<Removal> PlanMixRemovals(Tracks tracks, Dictionary<string, List<string>> userTags)
    {
        return [.. _mixes
            .Where(mix => tracks.ImportedBy(mix) && userTags.ContainsKey(mix.UserName))
            .GroupBy(mix => mix.UserName)
            .Select(group =>
            {
                var user = group.Key;
                var kept = _curated
                    .Where(c => string.Equals(c.UserName, user, StringComparison.OrdinalIgnoreCase) &&
                        tracks.MayHaveBeenImportedBy(c))
                    .SelectMany(c => c.Tags.Tags);
                var candidates = group.SelectMany(mix => mix.Tags.Tags);
                var remove = Intersect(userTags[user], Except(candidates, kept));
                return remove.Count == 0
                    ? null
                    : new Removal(user, new TagList(remove), $"{MixReason} ({string.Join(", ", group.Select(m => m.PlaylistId))})");
            })
            .Where(r => r != null)];
    }

    private Removal PlanGenreRemoval(Song song, Dictionary<string, List<string>> userTags)
    {
        if (!userTags.TryGetValue(_spotifyUser, out var spotifyTags))
        {
            return null;
        }

        var holiday = spotifyTags.Where(IsHolidayGenre).ToList();
        if (holiday.Count == 0)
        {
            return null;
        }

        var text = string.Join(" ", new[] { song.Title }.Concat(song.Albums.Select(a => a.Name)));
        if (s_holidayText.IsMatch(text ?? ""))
        {
            return null;
        }

        var allTags = userTags.Values.SelectMany(t => t).ToList();
        var others = userTags.Where(kv => kv.Key != _spotifyUser).SelectMany(kv => kv.Value).ToList();
        var halloween = allTags.Any(t => IsTag(t, "Halloween", "Other"));
        var supported = others.Any(IsHolidayGenre) ||
            others.Any(t => IsTag(t, "Christmas", "Other")) ||
            !halloween && others.Any(t => IsTag(t, "Holiday", "Other"));

        return supported ? null : new Removal(_spotifyUser, new TagList(holiday), GenreReason);
    }

    private static bool IsHolidayGenre(string tag)
    {
        var (value, category) = SplitTag(tag);
        return string.Equals(category, "Music", StringComparison.OrdinalIgnoreCase) &&
            s_holidayGenre.IsMatch(value);
    }

    private static bool IsTag(string tag, string value, string category)
    {
        var (v, c) = SplitTag(tag);
        return string.Equals(v, value, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c, category, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Value, string Category) SplitTag(string tag)
    {
        var i = tag.LastIndexOf(':');
        return i < 0 ? (tag, "") : (tag[..i], tag[(i + 1)..]);
    }

    private static List<string> Except(IEnumerable<string> tags, IEnumerable<string> remove)
    {
        var set = remove.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. tags.Where(t => !set.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static List<string> Intersect(IEnumerable<string> tags, IEnumerable<string> keep)
    {
        var set = keep.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. tags.Where(set.Contains).Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
