using DanceLibrary;

namespace m4dModels;

/// <summary>
/// One of the canned searches behind <c>/customsearch</c> and the seasonal Spotify playlists:
/// Holiday (also reached as "christmas"), Halloween and Broadway. The tag set drives both the
/// OData filter (which songs are in) and the rank (how many users added one of the tags), so the
/// two can't drift apart. See architecture/search/custom-search-ranking.md.
/// </summary>
public sealed class CustomSearch
{
    private CustomSearch(string key, string title, string[] names, string[] tags,
        string[] excludedTags = null)
    {
        Key = key;
        Title = title;
        Names = names;
        Tags = tags;
        ExcludedTags = excludedTags ?? [];
        _tagSet = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
        ODataFilter = BuildFilter();
        Description = string.Join(" or ",
            Tags.Select(t => new TagCount(t).TagValue)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(v => $"\"{v}\""));
    }

    public static readonly CustomSearch Holiday = new(
        "holiday", "Holiday", ["holiday", "christmas"],
        ["Holiday:Other", "Christmas:Music", "Holiday:Music"],
        ["Halloween:Other"]);

    public static readonly CustomSearch Halloween = new(
        "halloween", "Halloween", ["halloween"],
        ["Halloween:Other"]);

    public static readonly CustomSearch Broadway = new(
        "broadway", "Broadway", ["broadway"],
        ["Broadway:Music", "Show Tunes:Music", "Musicals:Music", "Broadway And Vocal:Music"]);

    public static IReadOnlyList<CustomSearch> All { get; } = [Holiday, Halloween, Broadway];

    /// <summary>The search a <c>?name=</c> value selects; null for an unknown name.</summary>
    public static CustomSearch Find(string name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : All.FirstOrDefault(s => s.Names.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase));

    /// <summary>Identifies the search in caches; "christmas" and "holiday" share one.</summary>
    public string Key { get; }

    /// <summary>The name the seasonal Spotify playlists start with, e.g. "Holiday Salsa".</summary>
    public string Title { get; }

    /// <summary>The <c>?name=</c> values that select this search.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>A song is in the search when it carries one of these (as a primary tag).</summary>
    public IReadOnlyList<string> Tags { get; }

    /// <summary>A song carrying one of these is left out, whatever else it carries.</summary>
    public IReadOnlyList<string> ExcludedTags { get; }

    /// <summary>The OData filter over all dances.</summary>
    public string ODataFilter { get; }

    /// <summary>The tag values for the page text, e.g. <c>"Holiday" or "Christmas"</c>.</summary>
    public string Description { get; }

    private readonly HashSet<string> _tagSet;

    /// <summary>The OData filter for one dance, or for all dances when there's none.</summary>
    public string ODataFilterFor(DanceObject dance) =>
        dance == null
            ? ODataFilter
            // DanceTags holds the canonical name and eq is case-sensitive
            : $"DanceTags/any(t: t eq '{Escape(dance.Name)}') and ({ODataFilter})";

    /// <summary>
    /// <see cref="ODataFilterFor"/> evaluated in memory, for an index that can't run OData
    /// (the sandbox's SongIndexLocal). Reads the song's tag summary the way
    /// SongIndex.DocumentFromSong indexes it, with aliases mapped to their primary.
    /// </summary>
    public bool Matches(Song song, DanceObject dance, TagManager tagManager = null)
    {
        var tags = new TagSummary(song.TagSummary, tagManager?.TagMap);
        bool Has(string tag)
        {
            var t = new TagCount(tag);
            return tags.GetTagSet(t.TagClass).Contains(t.TagValue);
        }

        return Tags.Any(Has) && !ExcludedTags.Any(Has) &&
            (dance == null || song.DanceRatings.Any(dr => dr.DanceId == dance.Id));
    }

    /// <summary>The Spotify playlist that mirrors this search for one dance.</summary>
    public string PlaylistName(string danceName) => $"{Title} {danceName}";

    /// <summary>
    /// The search and dance a seasonal playlist mirrors, found by enumerating the names
    /// <see cref="PlaylistName"/> gives (not by parsing <paramref name="name"/>); null when the
    /// name isn't one of them.
    /// </summary>
    public static (CustomSearch Search, DanceObject Dance)? FromPlaylistName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        foreach (var search in All.Where(s => name.StartsWith(s.Title + " ", StringComparison.OrdinalIgnoreCase)))
        {
            var dance = Dances.Instance.AllDanceTypes.FirstOrDefault(
                d => string.Equals(search.PlaylistName(d.Name), name, StringComparison.OrdinalIgnoreCase));
            if (dance != null)
            {
                return (search, dance);
            }
        }

        return null;
    }

    /// <summary>
    /// The rank key: how many users' current song-level tags include one of <see cref="Tags"/>.
    /// Each user counts once however many of the tags they added, and bots and playlist owners
    /// count like anyone else. A user's tags are replayed from the history (<c>Tag+</c>,
    /// <c>Tag-</c>, and <c>DeleteTag</c>, which takes the tag from everyone), with aliases
    /// resolved to their primary through <paramref name="tagManager"/> when there is one.
    /// </summary>
    public int CountTaggers(Song song, TagManager tagManager = null) =>
        Taggers(song, tagManager).Count;

    /// <summary>
    /// The users <see cref="CountTaggers"/> counts, each with the search's tags they hold, in the
    /// order they first tagged the song. For the admin ranked search page.
    /// </summary>
    public IReadOnlyList<(string User, IReadOnlyList<string> Tags)> Taggers(Song song,
        TagManager tagManager = null) =>
        [.. UserActivity.Replay(song, tagManager).Users
            .Select(u => (
                u.User,
                Tags: u.SongTags.Where(_tagSet.Contains).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                First: Tags.Select(t => u.FirstSongAction(t)).Where(f => f.HasValue).DefaultIfEmpty().Min()))
            .Where(u => u.Tags.Count > 0)
            .OrderBy(u => u.First)
            .Select(u => (u.User, (IReadOnlyList<string>)u.Tags))];

    private string BuildFilter()
    {
        var include = string.Join(" or ", Tags
            .GroupBy(t => FieldFor(t))
            .Select(g => $"{g.Key}/any(t: {string.Join(" or ", g.Select(t => $"t eq '{Escape(new TagCount(t).TagValue)}'"))})"));
        if (ExcludedTags.Count == 0)
        {
            return include;
        }

        var exclude = string.Join(" and ", ExcludedTags
            .Select(t => $"{FieldFor(t)}/all(t: t ne '{Escape(new TagCount(t).TagValue)}')"));
        return $"({include}) and {exclude}";
    }

    // The index fields the song-level tag classes land in (SongIndex.DocumentFromSong)
    private static string FieldFor(string tag) => new TagCount(tag).TagClass switch
    {
        "Music" => SongIndex.GenreTags,
        "Other" => SongIndex.OtherTags,
        var c => throw new ArgumentOutOfRangeException(nameof(tag), tag, $"No index field for tag class {c}"),
    };

    private static string Escape(string value) => value.Replace("'", "''");
}
