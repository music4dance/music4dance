using AutoMapper;

using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;

using DanceLibrary;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace m4dModels;

/// <summary>
/// Optional extensibility point for an ISearchServiceManager that wants SongIndex.Create to
/// hand back a specific pre-built SongIndex instance instead of constructing a real Azure-bound
/// one. Used by m4dModels.Sandbox's LocalSearchServiceManager - see
/// architecture/dev-testing/contributor-test-environments.md.
/// </summary>
public interface ISongIndexFactory
{
    SongIndex CreateSongIndex(DanceMusicCoreService dms, string id, bool isNext);
}

public class SongIndex
{
    private static readonly TimeSpan IndexDocumentTimeout = TimeSpan.FromSeconds(20);
    public const string SongIdField = "SongId";
    public const string AltIdField = "AlternateIds";
    public const string MoodField = "Mood";
    public const string BeatField = "Beat";
    public const string AlbumsField = "Albums";
    public const string CreatedField = "Created";
    public const string ModifiedField = "Modified";
    public const string EditedField = "Edited";
    public const string DancesField = "Dances";
    public const string UsersField = "Users";

    /// <summary>
    /// One entry per user and dance with a non-zero net vote, <c>{user}|{danceId}|+</c> or
    /// <c>|-</c>. Added in place, so code must tolerate its absence (see
    /// <see cref="IndexCapabilities"/>); architecture/runbooks/user-votes-index-operations.md.
    /// </summary>
    public const string UserVotesField = "UserVotes";
    public const string CommentsField = "Comments";
    public const string DanceTagsInferred = "DanceTagsInferred"; // TODOIDX: Remove when index is updated
    public const string DanceTempoSubField = "Tempo";
    public const string GenreTags = "GenreTags";
    public const string TempoTags = "TempoTags";
    public const string StyleTags = "StyleTags";
    public const string OtherTags = "OtherTags";
    public const string Votes = "Votes";
    public const string PropertiesField = "Properties";
    public const string AllDances = "Dance_ALL";
    public const string ServiceIds = "ServiceIds";
    public const string LookupStatus = "LookupStatus";

    // Public for testing purposes
    public virtual DanceMusicCoreService DanceMusicService { get; }
    // Which configured index (null for the default), e.g. to keep per-index caches apart
    public string SearchId { get; }
    protected virtual ISearchServiceManager Manager => DanceMusicService.SearchService;

    private SearchClient _client;
    protected virtual SearchClient Client => _client ??= CreateSearchClient();

    protected SearchServiceInfo Info => DanceMusicService.SearchService.GetInfo(SearchId);

    public static SongIndex Create(DanceMusicCoreService dms, string id = null, bool isNext = false)
    {
        // Opt-in escape hatch for hosts (e.g. the no-external-service m4d.Sandbox host, see
        // architecture/dev-testing/contributor-test-environments.md) whose ISearchServiceManager
        // wants to hand back a pre-built SongIndex instead of a real Azure-bound one.
        // SearchServiceManager doesn't implement this, so production construction below is
        // unchanged.
        if (dms.SearchService is ISongIndexFactory factory)
        {
            return factory.CreateSongIndex(dms, id, isNext);
        }

        var info = dms.SearchService.GetInfo(id);
        return isNext || info.Id == "SongIndexExperimental"
            ? new SongIndexNext(dms, id)
            : new SongIndex(dms, id);
    }

    // For Moq
    protected SongIndex()
    {
    }

    public virtual bool IsNext => false;

    /// <summary>
    /// False for an index whose StreamAll doesn't evaluate the OData filter it's given (the
    /// sandbox's SongIndexLocal), so callers that need the filter apply it in memory.
    /// </summary>
    public virtual bool AppliesODataFilters => true;

    protected SongIndex(DanceMusicCoreService dms, string id = null)
    {
        DanceMusicService = dms;
        SearchId = id;
    }

    #region Lookup

    public async Task<Song> FindSong(Guid id)
    {
        try
        {
            return await LoadSong(id);
        }
        catch (RequestFailedException e)
        {
            Trace.WriteLineIf(TraceLevels.General.TraceVerbose, e.Message);
            return null;
        }
    }

    /// <summary>
    /// The song from the index. Throws <see cref="RequestFailedException"/> when the lookup fails:
    /// a 404 when there's no such song, anything else when Search couldn't answer.
    /// </summary>
    protected virtual async Task<Song> LoadSong(Guid id)
    {
        try
        {
            var response = await Client.GetDocumentAsync<SearchDocument>(
                id.ToString(),
                new GetDocumentOptions
                {
                    SelectedFields = {
                    SongIdField,
                    PropertiesField
                }
                });
            var doc = response.Value;
            if (doc == null)
            {
                return null;
            }

            return await CreateSong(doc);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Client registration requires a TokenCredential"))
        {
            // Re-throw with a message that will be caught by upper layers
            throw new InvalidOperationException("Azure Search service is unavailable", ex);
        }
        catch (Exception ex) when (IsSearchTimeout(ex))
        {
            throw SearchTimedOut(ex);
        }
    }

    /// <summary>
    /// True when Azure.Core gave up on a Search request because it ran past
    /// <c>ClientOptions.Retry.NetworkTimeout</c>: a <see cref="TaskCanceledException"/>, or, once
    /// the SDK's retries are used up, an <see cref="AggregateException"/> of the tries, each a
    /// timeout or a throttling <c>503</c>/<c>429</c> (the <c>SearchCircuitBreaker</c> refusing a
    /// retry throws one). SongIndex's queries don't pass a cancellation token, so a cancellation
    /// here can only be that timeout. On 2026-11-27 a Search stall let two <c>/song/details</c>
    /// requests time out at 100 s, have their retry refused by the open breaker, and end in a
    /// <c>500</c>, because nothing recognized the exception as "Search is unavailable". A lone
    /// <see cref="RequestFailedException"/> doesn't count: <see cref="FindSong"/> callers rely on
    /// it returning null.
    /// </summary>
    public static bool IsSearchTimeout(Exception ex) =>
        ex is OperationCanceledException ||
        (ex is AggregateException agg && agg.InnerExceptions.Count > 0 &&
         agg.InnerExceptions.All(e =>
             e is OperationCanceledException || e is RequestFailedException { Status: 503 or 429 }));

    private static InvalidOperationException SearchTimedOut(Exception ex) =>
        new("Azure Search service is unavailable: the request timed out", ex);

    /// <summary>
    /// The songs as last saved, leaving out any that don't exist. Callers merge, edit and delete
    /// these, so they never come from the fallback snapshot, whose histories have anonymized users,
    /// and a lookup that fails throws rather than looking like a song that isn't there.
    /// </summary>
    public async Task<IEnumerable<Song>> FindSongs(IEnumerable<Guid> ids)
    {
        // Apparently EF won't let me do these in parallel
        var songs = new List<Song>();
        foreach (var id in ids)
        {
            var song = DanceMusicService.DanceStats.FindUpdatedSong(id) ?? await LoadSavedSong(id);
            if (song != null)
            {
                songs.Add(song);
            }
        }
        return songs;
    }

    private async Task<Song> LoadSavedSong(Guid id)
    {
        try
        {
            return await LoadSong(id);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (RequestFailedException ex)
        {
            throw new InvalidOperationException($"Azure Search service is unavailable: {ex.Status}", ex);
        }
    }

    internal async Task<IEnumerable<Song>> SongsFromList(string list)
    {
        var dels = list.Split(';');
        var songs = new List<Song>(list.Length);

        foreach (var t in dels)
        {
            if (!Guid.TryParse(t, out var idx))
            {
                continue;
            }

            var s = await FindSong(idx);
            if (s != null)
            {
                songs.Add(s);
            }
        }

        return songs;
    }

    public async Task<IList<Song>> SongsFromTracks(ApplicationUser user,
        IEnumerable<ServiceTrack> tracks,
        string multiDance, string songTags, string playlist)
    {
        // A track with no usable title (Spotify returns an empty name for some unavailable or
        // local-file tracks) can't become a song: CreateFromRow returns null for it, and a null
        // in the list made MatchSongs throw
        var songs = await CreateSongs(
            tracks.Where(
                track => !string.IsNullOrEmpty(track.Artist)), user, multiDance,
            songTags, playlist);
        return [.. songs.Where(song => song != null)];
    }

    public virtual async Task<Song> GetSongFromService(MusicService service, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return (await FindSongsByServiceIds([$"{service.CID}:{id}"])).FirstOrDefault();
    }

    /// <summary>
    /// Every song holding any of <paramref name="serviceIds"/>, spelled as the ServiceIds field
    /// stores them ("S:{spotify}", "I:{itunes}", "R:{isrc}" - see
    /// AlbumDetails.GetExtendedPurchaseIds), in one exact-match query.
    /// </summary>
    public virtual async Task<IList<Song>> FindSongsByServiceIds(IEnumerable<string> serviceIds)
    {
        var ids = serviceIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList() ?? [];
        if (ids.Count == 0)
        {
            return [];
        }

        var list = string.Join(',', ids.Select(id => id.Replace("'", "''")));
        var response = await DoSearch(
            null,
            new SearchOptions { Filter = $"ServiceIds/any(id: search.in(id, '{list}', ','))" },
            CruftFilter.AllCruft);
        return await CreateSongs(response.GetResults());
    }

    /// <summary>
    /// The catalog song, other than <paramref name="song"/> itself, that shares the most
    /// Spotify, iTunes and ISRC ids with it, or null if none shares any.
    /// </summary>
    public async Task<Song> FindSongByServiceIds(Song song)
    {
        var ids = song.GetExtendedPurchaseIds().ToHashSet();
        var matches = await FindSongsByServiceIds(ids);
        return matches
            .Where(s => s.SongId != song.SongId)
            .OrderByDescending(s => s.GetExtendedPurchaseIds().Count(ids.Contains))
            .FirstOrDefault();
    }

    /// <summary>
    /// Folds <paramref name="edit"/>, a song record that was never saved, into
    /// <paramref name="target"/>, the catalog song it turned out to duplicate, so that adding a
    /// song a second time appends to the first one instead.
    /// </summary>
    public async Task<bool> MergeIntoSong(ApplicationUser user, Song target, Song edit)
    {
        target.AlignAlbumIndexes(edit);
        var modified = AdditiveMerge(user, target, edit, null);
        await ReloadSong(target);
        return modified;
    }

    #endregion

    #region Edit

    public static Song CreateSong(Guid? guid = null)
    {
        return new Song
        { SongId = guid == null || guid == Guid.Empty ? Guid.NewGuid() : guid.Value };
    }

    public async Task<Song> CreateSong(ApplicationUser user, Song sd = null,
        IEnumerable<UserTag> tags = null, string command = Song.CreateCommand,
        string value = null)
    {
        if (sd != null)
        {
            Trace.WriteLineIf(
                string.Equals(sd.Title, sd.Artist),
                $"Title and Artist are the same ({sd.Title})");
        }

        var song = CreateSong(sd?.SongId);
        if (sd == null)
        {
            song.Create(user, command, value, true);
        }
        else
        {
            song.Create(sd, tags, user, command, value, DanceMusicService.DanceStats);
        }

        return await Song.Create(song, DanceMusicService);
    }

    public async Task<bool> CreateOrMergeSong(ICollection<SongProperty> props, ApplicationUser user)
    {
        var properties = props.ToList();
        var song = await Song.Create(Guid.NewGuid(), properties, DanceMusicService);
        var mergeIdx = properties.FindLastIndex(p => p.BaseName == Song.MergeCommand);
        var actionIdx = properties.FindLastIndex(p => p.IsAction);
        var isMerge = mergeIdx != -1 && mergeIdx == actionIdx;

        // A merge carries the ids of the songs it replaces, so only a plain add is checked. The
        // add page looked the song up when the user picked it, but the song may have been added
        // since (a double submit, or another user), and enrichment may have added ids that the
        // lookup never saw.
        var existing = isMerge || user == null ? null : await FindSongByServiceIds(song);
        if (existing != null)
        {
            if (await MergeIntoSong(user, existing, song))
            {
                await SaveSong(existing);
            }

            return true;
        }

        await SaveSong(song);
        if (isMerge)
        {
            var merge = properties[mergeIdx];
            var ids = merge.Value.Split(';');
            foreach (var id in ids)
            {
                await DeleteSong(user, await FindSong(new Guid(id)));
            }
        }
        return true;
    }

    private async Task<List<Song>> CreateSongs<T>(IEnumerable<T> items,
        Func<T, Task<Song>> create)
    {
        if (items == null)
        {
            return null;
        }

        var songs = new List<Song>();
        foreach (var item in items)
        {
            songs.Add(await create(item));
        }

        return songs;
    }

    public async Task<List<Song>> CreateSongs(IEnumerable<string> strings)
    {
        return await CreateSongs(strings, s => Song.Create(s, DanceMusicService));
    }

    public async Task<List<Song>> CreateSongs(
        IEnumerable<SearchResult<SearchDocument>> documents)
    {
        return await CreateSongs(documents, d => CreateSong(d.Document));
    }

    public async Task<List<Song>> CreateSongs(
        IEnumerable<ServiceTrack> tracks,
        ApplicationUser user, string multiDance, string songTags, string playlist)
    {
        return await CreateSongs(
            tracks, t => Song.CreateFromTrack(user, t, multiDance, songTags, playlist, DanceMusicService));
    }

    public async Task<Song> EditSong(ApplicationUser user, Song edit,
        IEnumerable<UserTag> tags = null)
    {
        var song = await FindSong(edit.SongId);

        // TODO: Figure out if we need to rebuild the song after edit in all cases or if there is a cleaner way to do this
        return !song.Edit(user, edit, tags, DanceMusicService.DanceStats)
            ? null
            : await Song.Create(song.SongId, song.SongProperties, DanceMusicService);
    }

    // Returns true if changed
    public virtual async Task<bool> EditSong(ApplicationUser user, Song song, Song edit,
        IEnumerable<UserTag> tags = null)
    {
        var changed = song.Edit(user, edit, tags, DanceMusicService.DanceStats);
        if (!changed)
        {
            return false;
        }

        await song.Load(song.SongId, song.SongProperties, DanceMusicService);
        return true;
    }

    public async Task<bool> ReloadSong(Song song)
    {
        await song.Reload(DanceMusicService);
        return true;
    }

    public async Task<bool> CheckProperties(Song song)
    {
        return await song.CheckProperties(DanceMusicService);
    }

    public async Task DeleteSong(ApplicationUser user, Song song)
    {
        song.Delete(user);
        await SaveSong(song);
    }

    public async Task<bool> AdminEditSong(Song edit, string properties)
    {
        return await edit.AdminEdit(properties, DanceMusicService);
    }

    public async Task<bool> AdminEditSong(SongHistory history, IMapper mapper)
    {
        var edit = await FindSong(history.Id);
        if (await edit.AdminEdit(
                [.. history.Properties.Select(mapper.Map<SongProperty>)],
                DanceMusicService))
        {
            await SaveSong(edit);
            return true;
        }

        return false;
    }

    public async Task<bool> AdminAppendSong(Song edit, ApplicationUser user, string properties)
    {
        return await edit.AdminAppend(user, properties, DanceMusicService);
    }

    public async Task<bool> CorrectTempoSong(Song edit, ApplicationUser user,
        decimal multiplier)
    {
        var properties = new SongProperty(
            Song.TempoField, (edit.Tempo * multiplier)
            .ToString()).ToString();
        return await edit.AdminAppend(user, properties, DanceMusicService);
    }

    public async Task<bool> AdminEditSong(string properties)
    {
        if (Song.TryParseId(properties, out var id) == 0)
        {
            return false;
        }

        var song = await FindSong(id);
        return song != null && await AdminEditSong(song, properties);
    }

    public async Task<bool> AdminModifySong(Song edit, string songModifier)
    {
        return await edit.AdminModify(songModifier, DanceMusicService);
    }

    /// <summary>
    /// Reloads a song from its own serialized properties without changing them, then
    /// (via the caller) re-pushes it to the Azure index. Used to pick up changes in
    /// derived/computed fields (e.g. dance ratings, tags) when the parsing logic has
    /// changed but the underlying edit history has not.
    /// </summary>
    public Task RefreshSong(Song edit)
    {
        return edit.Reload(DanceMusicService);
    }

    public async Task<bool> AppendHistory(SongHistory history, IMapper mapper)
    {
        var song = await FindSong(history.Id);
        if (song == null)
        {
            return false;
        }

        _ = await song.AppendHistory(history, mapper, DanceMusicService);
        await SaveSong(song);
        return true;
    }

    public async Task<Song> UpdateSong(ApplicationUser user, Song song, Song edit)
    {
        if (!await song.Update(user.UserName, edit, DanceMusicService))
        {
            return null;
        }

        await SaveSong(song);
        return song;
    }
    #endregion

    #region Merge
    public virtual async Task<Song> FindMergedSong(Guid id)
    {
        var response = await DoSearch(
            null,
            new SearchOptions { Filter = $"(AlternateIds/any(t: t eq '{id}'))" },
            CruftFilter.AllCruft);
        var songs = await CreateSongs(response.GetResults());
        return songs.FirstOrDefault(s => !s.IsNull);
    }

    /// <summary>
    /// Each id's song as it is now: the song itself, or the song it was merged into (whose
    /// AlternateIds name it). Ids of songs that are gone are left out. At most two queries
    /// however many ids, for pages and queues that hold song ids for days.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<Guid, Song>> FindCurrentSongs(IEnumerable<Guid> ids)
    {
        var wanted = ids?.Where(id => id != Guid.Empty).Distinct().ToList() ?? [];
        var found = new Dictionary<Guid, Song>();
        if (wanted.Count == 0)
        {
            return found;
        }

        var current = await DoSearch(
            null,
            new SearchOptions { Filter = $"search.in({SongIdField}, '{string.Join(',', wanted)}')", Size = wanted.Count },
            CruftFilter.AllCruft);
        foreach (var song in (await CreateSongs(current.GetResults())).Where(s => !s.IsNull))
        {
            found[song.SongId] = song;
        }

        var missing = wanted.Where(id => !found.ContainsKey(id)).ToHashSet();
        if (missing.Count == 0)
        {
            return found;
        }

        var merged = await DoSearch(
            null,
            new SearchOptions
            {
                Filter = $"{AltIdField}/any(t: search.in(t, '{string.Join(',', missing)}'))",
                Size = missing.Count
            },
            CruftFilter.AllCruft);
        foreach (var song in (await CreateSongs(merged.GetResults())).Where(s => !s.IsNull))
        {
            foreach (var alt in song.GetAltids())
            {
                if (Guid.TryParse(alt, out var id) && missing.Contains(id))
                {
                    _ = found.TryAdd(id, song);
                }
            }
        }

        return found;
    }

    public async Task<Song> FindMatchingSong(Song song)
    {
        var merger = await MergeFromTitle(song);

        return merger.MatchType is MatchType.Exact or MatchType.Length
            ? merger.Right
            : null;
    }

    // This is an additive merge - only add new things if they don't conflict with the old
    //  TODO: I'm pretty sure I can clean up this and all the other editing stuff by pushing
    //  the diffing part down into Song (which will also let me unit test it more easily)
    public bool AdditiveMerge(ApplicationUser user, Song initial, Song edit,
        List<string> addDances)
    {
        return initial.AdditiveMerge(user, edit, addDances, DanceMusicService.DanceStats);
    }

    public async Task<int> CleanupAlbums(ApplicationUser user, Song song)
    {
        var albums = AlbumDetails.MergeAlbums(song.Albums, song.Artist, true);
        if (albums.Count == song.Albums.Count)
        {
            return 0;
        }

        var delta = song.Albums.Count - albums.Count;
        Trace.WriteLineIf(
            TraceLevels.General.TraceVerbose,
            $"{delta}: {song.Title} {song.Artist}");
        song.Albums = [.. albums];
        _ = await EditSong(user, song);
        return delta;
    }

    /// <summary>
    /// Simple merge: concatenates all song properties, annotates .Create/.Edit with original song GUID,
    /// and sorts by timestamp. Preserves all information for potential unmerging.
    /// </summary>
    /// <remarks>
    /// When <paramref name="names"/> is given, it's called with the merged song, and when the
    /// merged song doesn't already have the names it returns, an edit by
    /// <paramref name="namesUser"/> setting them is appended after the merge.
    /// </remarks>
    public async Task<Song> SimpleMergeSongs(ApplicationUser user, List<Song> songs,
        Func<Song, SongNames> names = null, ApplicationUser namesUser = null, bool reload = true)
    {
        // Reload by ID to ensure full song properties are available, unless the caller has just
        // loaded (or saved) them
        if (reload)
        {
            songs = [.. (await DanceMusicService.SongIndex.FindSongs(songs.Select(s => s.SongId).ToList()))];
        }

        var mergedSong = await BuildSimpleMerge(user, songs);
        if (names != null && mergedSong.AppendNameEdit(namesUser ?? user, names(mergedSong)))
        {
            mergedSong = await Song.Create(mergedSong.SongId, [.. mergedSong.SongProperties], DanceMusicService);
        }

        // Delete the source songs
        foreach (var song in songs)
        {
            await DeleteSong(user, song);
        }

        await SaveSong(mergedSong);

        return mergedSong;
    }

    /// <summary>
    /// The song SimpleMergeSongs would make from these (fully loaded) songs, with a new id;
    /// nothing is saved or deleted.
    /// </summary>
    public async Task<Song> BuildSimpleMerge(ApplicationUser user, IReadOnlyList<Song> songs)
    {
        var stringIds = string.Join(";", songs.Select(s => s.SongId.ToString()));

        // Parse all songs into blocks and annotate .Create/.Edit blocks with source song GUID.
        // All action types (including .Merge, .Delete, .NoMerge) are parsed and sorted so that
        // audit history is preserved in chronological order regardless of action type.
        var allBlocks = new List<SongPropertyBlock>();
        var properties = RenumberAlbums(songs);

        foreach (var song in songs)
        {
            var blocks = SongPropertyBlockParser.ParseBlocks(properties[song.SongId]);

            // A block with no time of its own (.FailedLookup is written inside an edit, after
            // that edit's User and Time) sorts with the block before it. Sorted as the earliest
            // block, it would start the merged log, and SongPropertyCompression only reads a log
            // as plain text when it starts with .Create, .Edit or .Merge.
            DateTime? previous = null;
            foreach (var block in blocks)
            {
                block.Timestamp ??= previous;
                previous = block.Timestamp;
            }

            foreach (var block in blocks)
            {
                // Stamp .Create and .Edit blocks with the source GUID. Other action types
                // (e.g. .Merge, .NoMerge, .FailedLookup) keep their value, which means something
                // else, and carry the source in a MergeSource property instead, so an unmerge can
                // give them back. Either way a later merge overwrites the earlier source.
                if (block.ActionCommand == Song.CreateCommand || block.ActionCommand == Song.EditCommand)
                {
                    block.ActionValue = song.SongId.ToString();
                }
                else
                {
                    var header = block.Properties.TakeWhile(IsHeader).ToList();
                    block.Properties =
                    [
                        .. header,
                        new SongProperty(Song.MergeSourceField, song.SongId.ToString()),
                        .. block.Properties.Skip(header.Count).Where(p => p.Name != Song.MergeSourceField)
                    ];
                }
                allBlocks.Add(block);
            }
        }

        // Sort all blocks chronologically
        var sortedBlocks = allBlocks.OrderBy(b => b.Timestamp ?? DateTime.MinValue).ToList();

        // Flatten blocks back to properties
        var sortedProperties = SongPropertyBlockParser.FlattenBlocks(sortedBlocks);

        // Add merge command at the end
        sortedProperties.Add(new SongProperty(Song.MergeCommand, stringIds));
        sortedProperties.Add(new SongProperty(Song.UserField, user.DecoratedName));
        sortedProperties.Add(new SongProperty(Song.TimeField, DateTime.Now.ToString("MM/dd/yyyy hh:mm:ss tt")));

        return await Song.Create(Guid.NewGuid(), sortedProperties, DanceMusicService);
    }

    private static readonly HashSet<string> AlbumIndexedFields =
    [
        Song.AlbumField, Song.TrackField, Song.PublisherField, Song.PurchaseField,
        Song.RemovedPurchaseField, Song.AlbumPromote
    ];

    /// <summary>
    /// Each song numbers its albums from 0, so before their histories are woven together every
    /// song's album indices move into one shared numbering: an album with the same name as one an
    /// earlier song holds takes that song's index, any other index gets a new one. OrderAlbums is
    /// dropped, since one song's order would hide the albums of the others.
    /// </summary>
    internal static Dictionary<Guid, List<SongProperty>> RenumberAlbums(IEnumerable<Song> songs)
    {
        var shared = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var next = 0;
        var result = new Dictionary<Guid, List<SongProperty>>();

        foreach (var song in songs)
        {
            var map = new Dictionary<int, int>();
            foreach (var album in song.Albums.Where(a => !string.IsNullOrWhiteSpace(a.Name)))
            {
                var key = Song.NormalizeAlbumString(album.Name);
                if (!string.IsNullOrEmpty(key) && shared.TryGetValue(key, out var index) &&
                    !map.ContainsValue(index))
                {
                    map[album.Index] = index;
                    continue;
                }

                map[album.Index] = next;
                if (!string.IsNullOrEmpty(key))
                {
                    _ = shared.TryAdd(key, next);
                }
                next += 1;
            }

            var renumbered = new List<SongProperty>();
            foreach (var prop in song.SongProperties)
            {
                var baseName = prop.BaseName;
                if (baseName == Song.AlbumOrder)
                {
                    continue;
                }

                var index = prop.Index;
                if (!index.HasValue || !AlbumIndexedFields.Contains(baseName))
                {
                    renumbered.Add(prop);
                    continue;
                }

                // An album the song later deleted isn't in song.Albums, but its properties still
                // need an index of their own.
                if (!map.TryGetValue(index.Value, out var target))
                {
                    target = next++;
                    map[index.Value] = target;
                }

                renumbered.Add(target == index.Value
                    ? prop
                    : new SongProperty(SongProperty.FormatName(baseName, target, prop.Qualifier), prop.Value));
            }

            result[song.SongId] = renumbered;
        }

        return result;
    }

    /// <summary>
    /// Splits <paramref name="extract"/> (some, not all, of
    /// <see cref="Song.GetUnmergeableSources"/>) back out of a simple merge, saves the restored
    /// songs and the remainder, and marks each pair of them that still shares a service id as
    /// not the same song in the shared-id queue. See architecture/songs/song-merge-algorithm.md
    /// § Unmerging.
    /// </summary>
    public async Task<UnmergeResult> UnmergeSong(ApplicationUser user, Guid songId,
        IReadOnlyCollection<Guid> extract, bool noMerge)
    {
        var merged = await FindSong(songId);
        if (merged == null || merged.IsNull)
        {
            throw new ArgumentException($"Song {songId} wasn't found");
        }

        var (remainder, restored) = await BuildUnmerge(user, merged, extract, noMerge);
        await SaveSongs([remainder, .. restored]);

        var shared = await DanceMusicService.SharedIds.RejectSharedIds(
            user, [remainder, .. restored], "unmerge");
        return new UnmergeResult(remainder, restored, shared);
    }

    /// <summary>
    /// The songs <see cref="UnmergeSong"/> would save: each extracted source rebuilt under its
    /// original id from the blocks stamped with it (stamps cleared, albums renumbered from 0,
    /// optionally marked .NoMerge), and the merged song keeping every other block plus an
    /// .Unmerge listing the extracted ids. A post-merge album property whose album only one
    /// extracted source held moves to that source. Nothing is saved.
    /// </summary>
    public async Task<(Song Remainder, IReadOnlyList<Song> Restored)> BuildUnmerge(
        ApplicationUser user, Song merged, IReadOnlyCollection<Guid> extract, bool noMerge)
    {
        var sources = merged.GetUnmergeableSources();
        var ids = sources.Where(extract.Contains).ToList();
        if (ids.Count == 0 || ids.Count != extract.Distinct().Count() || ids.Count >= sources.Count)
        {
            throw new ArgumentException(
                "Choose one or more of the merged songs, and leave at least one in place");
        }

        var blocks = SongPropertyBlockParser.ParseBlocks(merged.SongProperties);
        var mergeBlock = blocks.FindLastIndex(b => b.ActionCommand == Song.MergeCommand);
        var owners = blocks.Select((b, i) => i < mergeBlock ? BlockOwner(b) : null).ToList();

        // Which sources' blocks set each album index (Guid.Empty for blocks no source owns)
        var albumOwners = new Dictionary<int, HashSet<Guid>>();
        for (var i = 0; i < mergeBlock; i++)
        {
            foreach (var index in blocks[i].Properties.Where(IsAlbumProperty).Select(p => p.Index.Value))
            {
                if (!albumOwners.TryGetValue(index, out var set))
                {
                    albumOwners[index] = set = [];
                }
                _ = set.Add(owners[i] ?? Guid.Empty);
            }
        }

        Guid? ExclusiveOwner(SongProperty prop) =>
            IsAlbumProperty(prop) && albumOwners.TryGetValue(prop.Index.Value, out var set) &&
            set.Count == 1 && ids.Contains(set.First())
                ? set.First()
                : null;

        var kept = new List<SongPropertyBlock>();
        var restored = ids.ToDictionary(id => id, _ => new List<SongPropertyBlock>());
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (owners[i] is { } owner && restored.TryGetValue(owner, out var list))
            {
                list.Add(RestoreBlock(block));
                continue;
            }

            if (i <= mergeBlock)
            {
                kept.Add(block);
                continue;
            }

            // After the merge: album properties for an album only one extracted source held go
            // with that source, in a copy of the block under the same user and time
            var header = block.Properties.TakeWhile(IsHeader).ToList();
            var content = block.Properties.Skip(header.Count).ToList();
            var moved = content.Select(p => (Prop: p, Owner: ExclusiveOwner(p)))
                .Where(m => m.Owner.HasValue)
                .ToList();
            foreach (var group in moved.GroupBy(m => m.Owner.Value))
            {
                restored[group.Key].Add(new SongPropertyBlock
                {
                    ActionCommand = block.ActionCommand,
                    ActionValue = block.ActionValue,
                    User = block.User,
                    Timestamp = block.Timestamp,
                    Properties = [.. header, .. group.Select(m => m.Prop)]
                });
            }

            var left = content.Except(moved.Select(m => m.Prop)).ToList();
            if (moved.Count > 0 && left.Count == 0)
            {
                continue;
            }
            block.Properties = [.. header, .. left];
            kept.Add(block);
        }

        var time = DateTime.Now.ToString("MM/dd/yyyy hh:mm:ss tt");
        var remainderProps = SongPropertyBlockParser.FlattenBlocks(kept);
        remainderProps.AddRange(
        [
            new SongProperty(Song.UnmergeCommand, string.Join(";", ids)),
            new SongProperty(Song.UserField, user.DecoratedName),
            new SongProperty(Song.TimeField, time)
        ]);
        var remainder = await Song.Create(merged.SongId, remainderProps, DanceMusicService);

        var songs = new List<Song>();
        foreach (var id in ids)
        {
            var props = CompactAlbums(SongPropertyBlockParser.FlattenBlocks(restored[id]));
            if (noMerge)
            {
                props.AddRange(
                [
                    new SongProperty(Song.NoMergeCommand, string.Empty),
                    new SongProperty(Song.UserField, user.DecoratedName),
                    new SongProperty(Song.TimeField, time)
                ]);
            }
            songs.Add(await Song.Create(id, props, DanceMusicService));
        }

        return (remainder, songs);
    }

    private static bool IsAlbumProperty(SongProperty prop) =>
        prop.Index.HasValue && AlbumIndexedFields.Contains(prop.BaseName);

    private static bool IsHeader(SongProperty prop) =>
        prop.Name is Song.UserField or Song.TimeField;

    /// <summary>The source a block came from in a simple merge, or null if no source owns it.</summary>
    private static Guid? BlockOwner(SongPropertyBlock block)
    {
        var stamp = block.ActionCommand is Song.CreateCommand or Song.EditCommand
            ? block.ActionValue
            : block.Properties.FirstOrDefault(p => p.Name == Song.MergeSourceField)?.Value;
        return Guid.TryParse(stamp, out var id) ? id : null;
    }

    /// <summary>A copy of a block as it was before the merge stamped it.</summary>
    private static SongPropertyBlock RestoreBlock(SongPropertyBlock block) => new()
    {
        ActionCommand = block.ActionCommand,
        ActionValue = block.ActionCommand is Song.CreateCommand or Song.EditCommand
            ? string.Empty
            : block.ActionValue,
        User = block.User,
        Timestamp = block.Timestamp,
        Properties = [.. block.Properties.Where(p => p.Name != Song.MergeSourceField)]
    };

    /// <summary>
    /// Renumbers the album properties from 0, in the order the albums first appear, undoing the
    /// shared numbering a merge gave them.
    /// </summary>
    internal static List<SongProperty> CompactAlbums(IEnumerable<SongProperty> properties)
    {
        var map = new Dictionary<int, int>();
        return
        [
            .. properties.Select(prop =>
            {
                if (!IsAlbumProperty(prop))
                {
                    return prop;
                }

                var index = prop.Index.Value;
                if (!map.TryGetValue(index, out var target))
                {
                    map[index] = target = map.Count;
                }

                return target == index
                    ? prop
                    : new SongProperty(SongProperty.FormatName(prop.BaseName, target, prop.Qualifier), prop.Value);
            })
        ];
    }


    public IEnumerable<Song> MergeCatalog(ApplicationUser user, IList<LocalMerger> merges,
        IEnumerable<string> dances = null)
    {
        var songs = new List<Song>();

        var dancesL = dances?.ToList() ?? [];

        foreach (var m in merges)
        // Matchtype of none indicates a new (to us) song, so just add it
        {
            if (m.MatchType == MatchType.None)
            {
                if (dancesL.Any())
                {
                    m.Left.UpdateDanceRatingsAndTags(
                        user.UserName, dancesL,
                        Song.DanceRatingInitial, DanceMusicService.DanceStats);
                }

                songs.Add(m.Left);
            }
            // Any other matchtype should result in a merge, which for now is just adding the dance(s) from
            //  the new list to the existing song (or adding weight).
            // Now we're going to potentially add tempo - need a more general solution for this going forward
            else
            {
                if (AdditiveMerge(user, m.Right, m.Left, dancesL))
                {
                    songs.Add(m.Right);
                }
            }
        }

        return songs;
    }

    public async Task<IList<LocalMerger>> MatchSongs(IList<Song> newSongs, DanceMusicCoreService.MatchMethod method)
    {
        newSongs = RemoveDuplicateSongs(newSongs);
        var merge = new List<LocalMerger>();

        foreach (var song in newSongs)
        {
            var m = await MergeFromSongId(song)
                ?? await MergeFromPurchaseInfo(song)
                ?? await MergeFromTitle(song);

            switch (method)
            {
                case DanceMusicCoreService.MatchMethod.Tempo:
                    if (m.Right != null)
                    {
                        m.Conflict = song.TempoConflict(m.Right, 3);
                    }

                    break;
                case DanceMusicCoreService.MatchMethod.Merge:
                    // Do we need to do anything special here???
                    break;
            }

            merge.Add(m);
            Trace.WriteLineIf(merge.Count % 10 == 0, $"{merge.Count} songs merged");
            AdminMonitor.UpdateTask("Merge", merge.Count);
        }

        return merge;
    }

    public IList<Song> RemoveDuplicateSongs(IList<Song> songs)
    {
        var hash = new HashSet<string>();
        var ret = new List<Song>();
        foreach (var song in songs)
        {
            var key = song.TitleArtistString;
            if (hash.Contains(key))
            {
                continue;
            }

            _ = hash.Add(key);
            ret.Add(song);
        }

        return ret;
    }

    internal async Task<LocalMerger> MergeFromTitle(Song song)
    {
        // The title as given, and also without its remaster or single-version note, which can push
        // the plain title out of the search's top results
        var songs = (await SongsFromTitle(song.Title)).ToList();
        var cleaned = SharedIdMatcher.WithoutVersionNotes(song.Title);
        if (!string.IsNullOrWhiteSpace(cleaned) && cleaned != song.Title)
        {
            songs = [.. songs.Concat(await SongsFromTitle(cleaned)).DistinctBy(s => s.SongId)];
        }

        // Same title (version notes and a feat. clause aside), a length within
        // SharedIdMatcher.LengthTolerance, and the same artist credit
        var titleMatches = songs.Where(s =>
            SharedIdMatcher.AddTitlesMatch(song, s) && !SharedIdMatcher.LengthsApart(song, s)).ToList();

        // The incoming credit's evidence is the same for every candidate, so it's looked up once
        var songKnowledge = titleMatches.Count > 0 && !string.IsNullOrWhiteSpace(song.Artist)
            ? await ArtistKnowledgeOrNull(song)
            : null;
        var candidates = new List<Song>();
        foreach (var s in titleMatches)
        {
            if (await CreditsAgree(song, songKnowledge, s))
            {
                candidates.Add(s);
            }
        }

        if (candidates.Count <= 0)
        {
            return new LocalMerger
            { Left = song, Right = null, MatchType = MatchType.None, Conflict = false };
        }

        Song match = null;
        var type = MatchType.None;

        // Now we have a list of existing songs that are a title-artist match to our new song - so see
        //  if we have a title-artist-album match
        if (song.HasAlbums)
        {
            var songD = song;
            foreach (var s in candidates.Where(s => s.FindAlbum(songD.Albums[0].Name) != null))
            {
                match = s;
                type = MatchType.Exact;
                break;
            }
        }

        // If not, try for a length match (within the same tolerance the shared-id review uses, since
        // a service's lengths for one recording often differ by 5 to 10 seconds of fade or silence)
        if (match == null && song.Length.HasValue)
        {
            var songD = song;
            foreach (var s in candidates.Where(s => SharedIdMatcher.LengthsAgree(songD, s)))
            {
                match = s;
                type = MatchType.Length;
                break;
            }
        }

        // TODO: We may want to make this even weaker (especially for merge): If merge doesn't have album remove candidate.HasRealAlbums?

        // Otherwise, if there is only one candidate we will choose it
        // TODO: and it doesn't have any 'real' albums [&& (!song.HasAlbums || !candidates[0].HasRealAblums)] (I obviously wanted this extra filter at some point...)
        if (match == null && candidates.Count == 1)
        {
            type = MatchType.Weak;
            match = candidates[0];
        }

        return new LocalMerger
        { Left = song, Right = match, MatchType = type, Conflict = false };
    }

    // Whether two credits name the same artist for the add-time match (SharedIdMatcher.CreditKey):
    // a blank credit matches anything, as it does in the title-artist match, and so do two credits
    // that name the same individual artists ("X feat. Y", "X & Y"). The incoming song's
    // knowledge is passed in (see MergeFromTitle); the candidate's is looked up here.
    private async Task<bool> CreditsAgree(Song song, IArtistKnowledge songKnowledge, Song other)
    {
        if (string.IsNullOrWhiteSpace(song.Artist) || string.IsNullOrWhiteSpace(other.Artist))
        {
            return true;
        }

        var knowledge = CombineKnowledge(songKnowledge, await ArtistKnowledgeOrNull(other), song, other);
        return SharedIdMatcher.CreditKey(song.Artist, knowledge) == SharedIdMatcher.CreditKey(other.Artist, knowledge) ||
            SharedIdMatcher.SameIndividualArtists(song, other, knowledge);
    }

    /// <summary>
    /// The artist knowledge for comparing two songs' credits: the catalog's evidence for each
    /// credit's ambiguous separators, and the leaders the two songs' own credits name. The add-time
    /// match (MergeFromTitle) and the naming of a merge (MusicServiceManager.NameMergedSong) both use
    /// it, so they split a credit the same way.
    /// </summary>
    public async Task<IArtistKnowledge> CreditKnowledge(Song song, Song other) =>
        CombineKnowledge(await ArtistKnowledgeOrNull(song), await ArtistKnowledgeOrNull(other), song, other);

    private static IArtistKnowledge CombineKnowledge(
        IArtistKnowledge first, IArtistKnowledge second, Song song, Song other) =>
        FeaturedCleanup.WithGroupLeaders(FeaturedCleanup.Either(first, second), [song, other]);

    // The index's evidence for one credit, or none (strong rules only) when the lookup fails: a
    // search error or throttle must not fail the add or import that is only asking for a match
    private async Task<IArtistKnowledge> ArtistKnowledgeOrNull(Song song)
    {
        try
        {
            return await GetArtistKnowledge(song);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Artist knowledge skipped for {song.SongId}: {ex.Message}");
            return null;
        }
    }

    private async Task<LocalMerger> MergeFromSongId(Song song)
    {
        var overrideProp = song.FirstProperty(Song.SongIdOverride);
        if (overrideProp == null || !Guid.TryParse(overrideProp.Value, out var id))
        {
            return null;
        }

        var match = await FindSong(id);
        if (match == null)
        {
            return null;
        }

        return new LocalMerger { Left = song, Right = match, MatchType = MatchType.Exact, Conflict = false };
    }

    private async Task<LocalMerger> MergeFromPurchaseInfo(Song song)
    {
        var match = await FindSongByServiceIds(song);
        return match == null
            ? null
            : new LocalMerger
            {
                Left = song, Right = match, MatchType = MatchType.Exact, Conflict = false
            };
    }

    /// <summary>
    /// The last merge step of a catalog commit, run after service enrichment has added ids
    /// (iTunes matches, ISRCs) that MatchSongs couldn't see. Folds each new song
    /// (MatchType.None in <paramref name="merges"/>) whose Spotify, iTunes or ISRC ids are
    /// already held, by a song earlier in the batch or by one in the index, into that song,
    /// and points its merger at it. Returns the songs left to save.
    /// </summary>
    public async Task<List<Song>> MergeNewSongsByServiceIds(ApplicationUser user,
        IList<Song> songs, IList<LocalMerger> merges)
    {
        var newMergers = new Dictionary<Guid, LocalMerger>();
        foreach (var m in merges.Where(m => m.MatchType == MatchType.None))
        {
            _ = newMergers.TryAdd(m.Left.SongId, m);
        }

        var bySongId = new Dictionary<Guid, Song>();
        foreach (var s in songs)
        {
            _ = bySongId.TryAdd(s.SongId, s);
        }

        var holders = new Dictionary<string, Song>();
        void Register(Song s)
        {
            foreach (var id in s.GetExtendedPurchaseIds())
            {
                _ = holders.TryAdd(id, s);
            }
        }

        foreach (var s in songs.Where(s => !newMergers.ContainsKey(s.SongId)))
        {
            Register(s);
        }

        var mergedAway = new HashSet<Guid>();
        var added = new List<Song>();
        foreach (var song in songs)
        {
            if (!newMergers.TryGetValue(song.SongId, out var merger))
            {
                continue;
            }

            var target = song.GetExtendedPurchaseIds()
                    .Select(id => holders.GetValueOrDefault(id))
                    .FirstOrDefault(s => s != null)
                ?? await FindSongByServiceIds(song);
            if (target == null)
            {
                Register(song);
                continue;
            }

            // Edit the batch's own copy of a song so the save below doesn't overwrite it
            if (bySongId.TryGetValue(target.SongId, out var inBatch))
            {
                target = inBatch;
            }
            else
            {
                bySongId[target.SongId] = target;
                added.Add(target);
            }

            Trace.WriteLineIf(
                TraceLevels.General.TraceInfo,
                $"Merging new song {song.SongId} into {target.SongId}, which shares its service ids");
            _ = await MergeIntoSong(user, target, song);
            Register(target);
            _ = mergedAway.Add(song.SongId);
            merger.Right = target;
            merger.MatchType = MatchType.Exact;
        }

        return [.. songs.Where(s => !mergedAway.Contains(s.SongId)), .. added];
    }

    #endregion

    #region User
    internal async Task<IEnumerable<Song>> FindUserSongs(string user, bool includeHate = false)
    {
        const int max = 10000;

        var filter = Manager.GetSongFilter();
        filter.User = user;
        if (includeHate)
        {
            filter.User += "|a";
        }

        var afilter = AzureParmsFromFilter(filter);
        afilter.Size = max;
        afilter.IncludeTotalCount = false;

        var response = await DoSearch(
            null, afilter, CruftFilter.AllCruft);

        return await SongsFromAzureResult(response);
    }

    public virtual async Task<int> UserSongCount(string user, bool? like)
    {
        var filter = Manager.GetSongFilter();
        filter.User = new UserQuery(user, true, like).Query;

        var afilter = AzureParmsFromFilter(filter);
        afilter.Size = 0; // Don't return documents — TotalCount is all we need
        afilter.IncludeTotalCount = true;

        var response = await DoSearch(
            null, afilter, CruftFilter.AllCruft);

        return (int)(response.TotalCount ?? 0);
    }

    public async Task<IReadOnlyList<VotingRecord>> GetVotingRecords()
    {
        var results = await GetTagFacets("Users", 10000);

        var facets = results["Users"];

        var users = new Dictionary<string, VotingRecord>();

        foreach (var facet in facets)
        {
            var value = (string)facet.Value;
            if (value == null || !facet.Count.HasValue)
            {
                continue;
            }

            var fields = value.Split('|');

            var userId = fields[0];

            if (userId.StartsWith("batch-") || userId == "batch")
            {
                continue;
            }

            var user = users.GetValueOrDefault(userId);
            var count = (int)facet.Count.Value;

            if (user == null)
            {
                user = new VotingRecord { UserId = userId };
                users[userId] = user;
            }

            if (fields.Length == 1)
            {
                user.Votes = count;
            }
            else if (fields.Length == 2)
            {
                if (fields[1] == "l")
                {
                    user.Likes = count;
                }
                else if (fields[1] == "h")
                {
                    user.Hates = count;
                }
                else
                {
                    Trace.WriteLine($"User {userId} has invalid modifier '{fields[1]}'");
                }
            }
            else
            {
                Trace.WriteLine($"User {userId} has invalid number of fields 'value'");
            }
        }

        return [.. users.Values];
    }

    #endregion

    #region Index Update
    public virtual async Task SaveSong(Song song, string id = "default")
    {
        await SaveSongs([song], id);
    }

    public virtual async Task SaveSongs(IEnumerable<Song> songs, string id = "default")
    {
        if (songs == null || !songs.Any())
        {
            return;
        }

        await UpdateArtists(songs);

        var stats = DanceMusicService.DanceStats;
        foreach (var song in songs)
        {
            stats.UpdateSong(song);
        }

        _ = await DanceMusicService.GetSongIndex(id).UpdateAzureIndex(songs, DanceMusicService);
        ReportSongsSaved(songs);
    }

    /// <summary>
    /// Tells the host that <paramref name="songs"/> were saved (see
    /// <see cref="ISearchServiceManager.ReportSongsSaved"/>), so cached searches they change are
    /// dropped. A failing handler doesn't fail the save.
    /// </summary>
    protected void ReportSongsSaved(IEnumerable<Song> songs)
    {
        try
        {
            DanceMusicService?.SearchService?.ReportSongsSaved([.. songs]);
        }
        catch (Exception e)
        {
            Trace.WriteLine($"ReportSongsSaved failed: {e.Message}");
        }
    }

    public async Task<int> UpdateAzureIndex(IEnumerable<Song> songs, DanceMusicCoreService dms)
    {
        if (songs == null)
        {
            return 0;
        }

        // Copy: the loop consumes the list, and callers (CommitCatalog) still count theirs
        var list = new List<Song>(songs);
        var total = list.Count;
        var processed = 0;

        try
        {
            var capabilities = await GetCapabilitiesAsync();

            while (list.Count > 0)
            {
                var deleted = new List<object>();
                var added = new List<object>();

                // ReSharper disable once LoopCanBeConvertedToQuery
                foreach (var song in list)
                {
                    if (!song.IsNull)
                    {
                        added.Add(DocumentFromSong(song, capabilities));
                    }
                    else
                    {
                        deleted.Add(DocumentFromSong(song, capabilities));
                    }

                    if (added.Count > 990 || deleted.Count > 990)
                    {
                        break;
                    }
                }

                if (added.Count > 0)
                {
                    await IndexBatchAsync(IndexDocumentsBatch.Upload(added), "upload");
                    processed += added.Count;
                }

                if (deleted.Count > 0)
                {
                    await IndexBatchAsync(
                        IndexDocumentsBatch.Delete(
                            deleted.Select(d => new SearchDocument { [SongIdField] = GetSongId(d) })),
                        "delete");
                    processed += deleted.Count;
                }

                list.RemoveRange(0, added.Count + deleted.Count);
            }

            return processed;
        }
        catch (Exception e)
        {
            Trace.WriteLine(
                $"UpdateAzureIndex Failed after indexing {processed} of {total} songs: {e.Message}");
            throw;
        }
    }

    // Sends one batch and throws if any document in it fails: Azure reports per-document failures
    // in a normal 200/207 response rather than as an exception, so they have to be checked here.
    private async Task IndexBatchAsync<T>(IndexDocumentsBatch<T> batch, string action)
    {
        Response<IndexDocumentsResult> results;
        try
        {
            using var cts = new CancellationTokenSource(IndexDocumentTimeout);
            results = await Client.IndexDocumentsAsync(batch, cancellationToken: cts.Token);
        }
        catch (TaskCanceledException)
        {
            throw new TimeoutException(
                $"UpdateAzureIndex {action} timed out after {IndexDocumentTimeout.TotalSeconds} seconds");
        }
        catch (RequestFailedException ex)
        {
            throw new InvalidOperationException($"UpdateAzureIndex {action} failed: {ex.Message}", ex);
        }

        var failed = results.Value.Results.Where(r => !r.Succeeded).ToList();
        Trace.WriteLine($"UpdateAzureIndex {action}: {results.Value.Results.Count - failed.Count} succeeded");
        if (failed.Count > 0)
        {
            var detail = string.Join("; ", failed.Take(5).Select(r => $"{r.Key}: {r.ErrorMessage}"));
            throw new InvalidOperationException(
                $"UpdateAzureIndex {action} failed for {failed.Count} of {batch.Actions.Count} documents: {detail}");
        }
    }

    protected virtual string GetSongId(object doc)
    {
        return (doc as SearchDocument)?.GetString(SongIdField);
    }

    protected async Task<SearchIndex> GetSearchIndex()
    {
        try
        {
            return await Info.GetIndexAsync(IsNext);
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            // Only an index that doesn't exist yet gets created. Anything else (throttling, an
            // outage, auth) rethrows: resetting would delete and recreate a live index
            Debug.WriteLine(ex.Message);
            return await ResetIndex();
        }
    }

    public void SaveSongsImmediate(IEnumerable<Song> songs)
    {
        if (songs == null || !songs.Any())
        {
            return;
        }

        var stats = DanceMusicService.DanceStats;
        foreach (var song in songs)
        {
            stats.UpdateSong(song);
        }

        IndexUpdater.Enqueue(DanceMusicService.GetTransientService(), Info);
    }

    internal async Task UpdateFromFilter(string filter)
    {
        var parameters = new SearchOptions { Filter = filter };

        _ = await UpdateAzureIndex(
            await SongsFromAzureResult(await DoSearch(null, parameters)), DanceMusicService);

        _ = await DanceMusicService.SaveChanges();
    }
    #endregion

    #region Search
    /// <summary>
    /// One page of the songs matching <paramref name="filter"/>, whose user clauses OData has to
    /// decide (<see cref="AzureParmsFromFilter"/>): SongSearch sends a filter that needs a
    /// predicate to FilteredSearchService instead, unless this index doesn't apply OData.
    /// </summary>
    public virtual async Task<SearchResults> Search(
        SongFilter filter, int? pageSize = null, CruftFilter cruft = CruftFilter.NoCruft,
        IndexCapabilities read = null)
    {
        if (filter.CruftFilter != CruftFilter.NoCruft)
        {
            cruft = filter.CruftFilter;
        }

        return await Search(
            filter.AzureSearchText, AzureParmsFromFilter(filter, pageSize, read), cruft);
    }

    public virtual async Task<SearchResults> Search(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft)
    {
        // Strip off the Lucene syntax indicator (a filter's text is already escaped: AzureSearchText)
        search = new KeywordQuery(search).Keywords;

        try
        {
            var response = await DoSearch(search, parameters, cruft);
            var songs = await CreateSongs(response.GetResults());
            var pageSize = parameters.Size ?? 25;
            var page = (parameters.Skip ?? 0) / pageSize + 1;
            var facets = response.Facets;
            return new SearchResults(
                search, songs.Count, response.TotalCount ?? -1, page, pageSize,
                songs, facets);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Azure Search service is unavailable"))
        {
            // Re-throw to let upper layers handle service unavailability
            throw;
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Failed Search: ${e.Message}");
            return new SearchResults(
                search, 0, -1, 0, 0, [], null);
        }
    }

    /// <summary>
    /// Streams all songs matching <paramref name="search"/> and <paramref name="parameters"/>
    /// as an async sequence, paging through Azure Search in batches of 1000 (the API maximum).
    /// Peak memory is bounded to one Azure page at a time; only songs that pass the caller's
    /// predicate need to be retained, making this more efficient than <see cref="SearchAll"/>
    /// for selective in-memory post-filtering.
    /// </summary>
    public virtual async IAsyncEnumerable<Song> StreamAll(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft)
    {
        const int azurePageSize = 1000;
        search = new KeywordQuery(search).Keywords;

        var originalFilter = parameters.Filter;
        var originalSize = parameters.Size;
        var originalSkip = parameters.Skip;
        var originalIncludeTotalCount = parameters.IncludeTotalCount;

        parameters.Size = azurePageSize;
        parameters.IncludeTotalCount = false;

        var skip = 0;

        try
        {
            while (true)
            {
                parameters.Filter = originalFilter;
                parameters.Skip = skip;
                var response = await DoSearch(search, parameters, cruft);
                var page = await CreateSongs(response.GetResults());
                if (page == null || page.Count == 0)
                    yield break;
                foreach (var song in page)
                    yield return song;
                if (page.Count < azurePageSize)
                    yield break;
                skip += azurePageSize;
            }
        }
        finally
        {
            parameters.Filter = originalFilter;
            parameters.Size = originalSize;
            parameters.Skip = originalSkip;
            parameters.IncludeTotalCount = originalIncludeTotalCount;
        }
    }

    /// <summary>
    /// How many songs match <paramref name="search"/> and <paramref name="parameters"/>' filter,
    /// without loading any (one request with <c>Size = 0</c>). For guarding a
    /// <see cref="StreamAll"/> that would run past the 100,000 <c>$skip</c> limit.
    /// </summary>
    public virtual async Task<long> CountMatches(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft)
    {
        search = new KeywordQuery(search).Keywords;
        var options = new SearchOptions
        {
            Filter = parameters.Filter,
            QueryType = parameters.QueryType,
            SearchMode = parameters.SearchMode,
            IncludeTotalCount = true,
            Size = 0,
        };
        options.SearchFields.AddRange(parameters.SearchFields);
        options.Select.Add(SongIdField);
        var response = await DoSearch(search, options, cruft);
        return response.TotalCount ?? 0;
    }

    /// <summary>
    /// Streams every song matching <paramref name="search"/> and <paramref name="parameters"/>, in
    /// the order the parameters ask for, for batches that edit the songs they visit. Paging the
    /// songs with $skip goes wrong there: an edit that takes a song out of the result set, or moves
    /// it in the sort (as Modified does on every edit), shifts every later page, so pages skip or
    /// repeat songs. Instead this lists the matching SongIds first, an id-only pass that finishes
    /// before any edits, then loads the songs by id in that order. Each load re-applies the filter,
    /// so a song that has left it since the id pass is skipped. <paramref name="limit"/> caps the
    /// ids listed (-1 for all). The id pass pages with $skip, so it has the 100K $skip limit.
    /// </summary>
    public virtual async IAsyncEnumerable<Song> StreamAllFromSnapshot(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft,
        int limit = -1)
    {
        var ids = await SnapshotSongIds(search, parameters, cruft, limit);
        search = new KeywordQuery(search).Keywords;

        var saved = SavedSearchOptions.Save(parameters);
        try
        {
            foreach (var chunk in ids.Chunk(SnapshotLoadSize))
            {
                var byId = $"search.in({SongIdField}, '{string.Join(",", chunk)}', ',')";
                saved.Restore(parameters);
                parameters.Filter = saved.Filter == null ? byId : $"({saved.Filter}) and {byId}";
                parameters.Size = chunk.Length;
                parameters.Skip = null;
                parameters.IncludeTotalCount = false;
                parameters.OrderBy.Clear();
                // The songs are matched to the snapshot by SongId, so a Select must include it
                if (parameters.Select.Count > 0 && !parameters.Select.Contains(SongIdField))
                    parameters.Select.Add(SongIdField);

                var response = await DoSearch(search, parameters, cruft);
                var songs = (await CreateSongs(response.GetResults()))
                    .Where(s => s != null)
                    .ToDictionary(s => s.SongId);
                foreach (var id in chunk)
                {
                    if (Guid.TryParse(id, out var songId) && songs.TryGetValue(songId, out var song))
                        yield return song;
                }
            }
        }
        finally
        {
            saved.Restore(parameters);
        }
    }

    // Songs loaded per request by StreamAllFromSnapshot: about 10KB of ids in the filter
    private const int SnapshotLoadSize = 250;

    /// <summary>
    /// The SongIds matching <paramref name="search"/> and <paramref name="parameters"/>, in the
    /// order the parameters ask for (relevance when they give none), with SongId breaking ties so
    /// that $skip pages neither overlap nor leave gaps. See <see cref="StreamAllFromSnapshot"/>.
    /// </summary>
    public virtual async Task<List<string>> SnapshotSongIds(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft,
        int limit = -1)
    {
        const int azurePageSize = 1000;
        search = new KeywordQuery(search).Keywords;

        var saved = SavedSearchOptions.Save(parameters);
        List<string> order = saved.OrderBy.Count > 0 ? [.. saved.OrderBy] : ["search.score() desc"];
        if (!order.Any(o => o.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == SongIdField))
            order.Add($"{SongIdField} asc");

        var ids = new List<string>();
        try
        {
            while (true)
            {
                saved.Restore(parameters);
                parameters.Skip = ids.Count;
                parameters.Size = azurePageSize;
                parameters.IncludeTotalCount = false;
                parameters.OrderBy.Clear();
                parameters.OrderBy.AddRange(order);
                parameters.Select.Clear();
                parameters.Select.Add(SongIdField);

                var response = await DoSearch(search, parameters, cruft);
                var results = response.GetResults().ToList();
                foreach (var result in results)
                {
                    ids.Add(result.Document.GetString(SongIdField)
                        ?? throw new InvalidOperationException($"A search result has no {SongIdField}"));
                    if (limit > 0 && ids.Count >= limit)
                        return ids;
                }

                if (results.Count < azurePageSize)
                    return ids;
            }
        }
        finally
        {
            saved.Restore(parameters);
        }
    }

    // The SearchOptions fields the streaming methods change, so they can hand them back as they were
    private sealed record SavedSearchOptions(
        string Filter, int? Size, int? Skip, bool? IncludeTotalCount,
        List<string> OrderBy, List<string> Select)
    {
        public static SavedSearchOptions Save(SearchOptions options) =>
            new(options.Filter, options.Size, options.Skip, options.IncludeTotalCount,
                [.. options.OrderBy], [.. options.Select]);

        public void Restore(SearchOptions options)
        {
            options.Filter = Filter;
            options.Size = Size;
            options.Skip = Skip;
            options.IncludeTotalCount = IncludeTotalCount;
            options.OrderBy.Clear();
            options.OrderBy.AddRange(OrderBy);
            options.Select.Clear();
            options.Select.AddRange(Select);
        }
    }

    /// <summary>
    /// The songs with <paramref name="ids"/>, in that order, in one request. Ids with no song
    /// (deleted or merged away since the caller listed them) are left out. Nothing else is
    /// filtered: the caller already chose the ids. For loading one page of an in-memory ranking
    /// (RankedSearchService), so keep <paramref name="ids"/> to a page's worth.
    /// </summary>
    public virtual async Task<IReadOnlyList<Song>> LoadSongsInOrder(IReadOnlyList<Guid> ids)
    {
        if (ids == null || ids.Count == 0)
        {
            return [];
        }

        var options = new SearchOptions
        {
            Filter = $"search.in({SongIdField}, '{string.Join(",", ids)}', ',')",
            Size = ids.Count,
        };
        var response = await DoSearch(null, options, CruftFilter.AllCruft);
        var songs = (await CreateSongs(response.GetResults()))
            .Where(s => s != null && !s.IsNull)
            .GroupBy(s => s.SongId)
            .ToDictionary(g => g.Key, g => g.First());
        return [.. ids.Where(songs.ContainsKey).Select(id => songs[id])];
    }

    /// <summary>
    /// The value <see cref="DocumentFromSong"/> writes to <c>dance_{id}/Votes</c>, or to
    /// <c>dance_ALL/Votes</c> when <paramref name="danceId"/> is null: null when the song has no
    /// such rating, -1 for a dance whose votes all came from unconfirmed sources. For ranking in
    /// memory with the same tiebreak the index sorts by.
    /// </summary>
    public static int? IndexedVotes(Song song, string danceId)
    {
        if (danceId == null || danceId == "ALL")
        {
            // Excludes unconfirmed-only dances, so "does this song have any confirmed dance rating
            // at all" can be answered with "dance_ALL/Votes ne null" - see CruftFilter.UnconfirmedDances.
            var all = song.DanceRatings.Where(dr => !dr.IsUnconfirmedOnly).Sum(dr => dr.Weight);
            return all == 0 ? null : all;
        }

        var rating = song.DanceRatings.FirstOrDefault(dr => dr.DanceId == danceId);
        return rating == null ? null : rating.IsUnconfirmedOnly ? -1 : rating.Weight;
    }

    /// <summary>
    /// Fetches ALL songs matching <paramref name="search"/> and <paramref name="parameters"/>
    /// by paging through Azure Search in batches of 1000 (the API maximum per request).
    /// Suitable for admin/bulk operations where the full result set is needed for
    /// in-memory filtering. Prefer <see cref="StreamAll"/> when a predicate will discard
    /// most results, to reduce peak memory usage.
    /// </summary>
    public virtual async Task<List<Song>> SearchAll(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft)
    {
        var allSongs = new List<Song>();
        await foreach (var song in StreamAll(search, parameters, cruft))
            allSongs.Add(song);
        return allSongs;
    }

    public async Task<SearchResults> List(
        IEnumerable<string> ids)
    {
        // Strip off the Lucene syntax indicator
        try
        {
            var options = new SearchOptions { Filter = ListToOdata(ids), Size = 1000 };
            var response = await DoSearch("*", options);
            var songs = await CreateSongs(response.GetResults());
            var facets = response.Facets;
            return new SearchResults(
                "*", songs.Count, response.TotalCount ?? -1, 1, 1000,
                songs, facets);
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Failed Search: ${e.Message}");
            return new SearchResults(
                "", 0, -1, 0, 0, [], null);
        }
    }

    private string ListToOdata(IEnumerable<string> ids)
    {
        return $"search.in(SongId,'{string.Join(",", ids)}')";
    }


    /// <summary>
    /// The most songs an album or artist lookup pulls from the index. Without a Size, the SDK's
    /// GetResults() follows continuation pages until it has every match, each with its whole
    /// property log: a bingbot request for the album "÷ (Deluxe)" ran 50 seconds on 2026-10-29.
    /// </summary>
    public const int MaxFieldMatches = 1000;

    /// <summary>
    /// Songs for an album page. The phrase search finds spelling and case variants of the title,
    /// but the analyzer drops symbols and punctuation ("÷ (Deluxe)" searches for "deluxe"), so for
    /// a generic title it matches far more songs than the album has, and only the
    /// <see cref="MaxFieldMatches"/> most relevant come back. An exact-match filter on the title
    /// runs alongside it, so songs carrying exactly this title are always included.
    /// </summary>
    public virtual async Task<IEnumerable<Song>> FindAlbum(string name, CruftFilter cruft = CruftFilter.NoCruft)
    {
        var exactOptions = new SearchOptions
        {
            Size = MaxFieldMatches,
            Filter = $"{AlbumsField}/any(a: a eq '{name.Replace("'", "''")}')",
        };
        var exact = await SongsFromAzureResult(await DoSearch(null, exactOptions, cruft));
        var phrase = await FindByField(AlbumsField, name, null, cruft);

        return [.. exact.Concat(phrase).DistinctBy(s => s.SongId)];
    }

    /// <summary>
    /// Songs for an artist page. With <paramref name="individualArtists"/> (the ArtistIndex
    /// feature flag) and an Artists index field, matches songs where the name is one of the song's
    /// individual artists, case- and diacritic-insensitively; otherwise (or if that finds nothing)
    /// falls back to a phrase match on the Artist credit.
    /// </summary>
    public virtual async Task<IEnumerable<Song>> FindArtist(string name,
        CruftFilter cruft = CruftFilter.NoCruft, bool individualArtists = false)
    {
        if (individualArtists && await HasArtistsFieldAsync())
        {
            var songs = await FindIndividualArtist(name, cruft);
            if (songs.Count > 0)
            {
                return songs;
            }
        }

        return await FindByField(Song.ArtistField, name, "dance_ALL/Votes desc", cruft);
    }

    private async Task<List<Song>> FindIndividualArtist(string name, CruftFilter cruft)
    {
        // Individual artists are indexed under the name to use, so "Pink" finds P!nk
        name = ArtistAliases.PreferredName(ArtistSplitter.CleanName(name));
        var key = ArtistSplitter.ArtistKey(name);
        if (key.Length == 0)
        {
            return [];
        }

        // The analyzed phrase match is case-insensitive but also matches the name inside longer
        // names ("Tony Evans" in "Tony Evans and His Orchestra"), so confirm against each song's
        // own individual artists.
        var options = new SearchOptions { Size = 1000 };
        options.SearchFields.Add(Song.ArtistsField);
        options.OrderBy.Add("dance_ALL/Votes desc");
        var phrase = ArtistSplitter.CleanName(name).Replace('"', ' ');
        var songs = await SongsFromAzureResult(await DoSearch($"\"{phrase}\"", options, cruft));
        return [.. songs.Where(s => s.EffectiveArtists.Any(a => ArtistSplitter.ArtistKey(a) == key))];
    }

    public async Task<IEnumerable<Song>> FindByField(string field, string name,
        string sort = null, CruftFilter cruft = CruftFilter.NoCruft)
    {
        // Capped: see MaxFieldMatches. The artist page sorts by votes and keeps 500, so the cap
        // doesn't change what it shows.
        var options = new SearchOptions { Size = MaxFieldMatches };
        options.SearchFields.Add(field);
        options.OrderBy.Add(sort);
        return await SongsFromAzureResult(await DoSearch($"\"{name}\"", options, cruft));
    }

    // Overridden by the in-memory test index, which has no search service behind it
    protected internal virtual async Task<IEnumerable<Song>> SongsFromTitle(string title)
    {
        var options = new SearchOptions
        {
            SearchFields = { "Title" },
            Size = 50
        };
        var response = await DoSearch(
            title, options, CruftFilter.AllCruft);
        return await CreateSongs(response.GetResults());
    }

    // Overridden by the in-memory test index, which has no search service behind it
    public virtual async Task<IEnumerable<Song>> SongsFromTitleArtist(string title, string artist,
        SearchClient client = null)
    {
        var options = new SearchOptions
        {
            SearchFields = { "Title", "Artist" },
            Size = 50
        };
        var response = await DoSearch(
            $"{title} {artist}", options, CruftFilter.AllCruft);
        return await CreateSongs(response.GetResults());
    }

    public async Task<IEnumerable<Song>> SimpleSearch(string search, SearchClient client = null)
    {
        var options = new SearchOptions
        {
            Size = 6
        };

        var response = await DoSearch(search, options);

        return await CreateSongs(response.GetResults());
    }

    /// <summary>
    /// Streams lightweight song data using composite key-set pagination (Modified desc, SongId desc).
    /// This avoids the 100K limit on $skip by filtering on the last seen Modified/SongId pair.
    /// Loads only essential fields: SongId, Title, Artist, Length, Tempo for merge candidate analysis.
    /// Virtual to allow test implementations to provide in-memory light songs.
    /// </summary>
    public virtual async IAsyncEnumerable<Song> LoadLightSongsStreamingAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        DateTimeOffset? lastModified = null;
        string lastId = null;
        bool hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var parameters = new SearchOptions
            {
                QueryType = SearchQueryType.Simple,
                Size = 1000, // Batch size per request
                Skip = null, // Key-set pagination doesn't use skip
                IncludeTotalCount = false
            };

            // Composite ordering: Modified desc, then SongId desc for deterministic ordering
            parameters.OrderBy.Add($"{ModifiedField} desc");
            parameters.OrderBy.Add($"{SongIdField} desc");

            // Select only fields needed for merge candidates
            parameters.Select.AddRange([
                SongIdField, ModifiedField, Song.TitleField, Song.ArtistField,
                Song.LengthField, Song.TempoField
            ]);

            // Build composite filter for key-set pagination
            if (lastModified != null && lastId != null)
            {
                var modifiedStr = lastModified.Value.ToString("o");
                parameters.Filter = $"({ModifiedField} lt {modifiedStr}) or ({ModifiedField} eq {modifiedStr} and {SongIdField} lt '{lastId}')";
            }

            var response = await Client.SearchAsync<SearchDocument>("*", parameters, cancellationToken);

            var batchCount = 0;
            foreach (var res in response.Value.GetResults())
            {
                var doc = res.Document;
                var title = doc[Song.TitleField] as string;
                if (string.IsNullOrEmpty(title))
                {
                    continue;
                }

                yield return Song.CreateLightSong(doc);

                // Track last Modified and SongId for next iteration
                lastModified = res.Document.GetDateTimeOffset(ModifiedField);
                lastId = res.Document.GetString(SongIdField);
                batchCount++;
            }

            // If we got fewer than Size results, we're done
            if (batchCount < 1000)
            {
                hasMore = false;
            }
        }
    }

    [Obsolete("Use LoadLightSongsStreamingAsync for large datasets. This method tries to load all songs at once and will fail with >100K songs.")]
    public async Task<IEnumerable<Song>> LoadLightSongs()
    {
        var results = new List<Song>();
        await foreach (var song in LoadLightSongsStreamingAsync())
        {
            results.Add(song);
        }
        return results;
    }


    #endregion

    #region Facets
    public async Task<IDictionary<string, IList<FacetResult>>> GetTagFacets(string categories, int count)
    {
        var parameters = AzureParmsFromFilter(Manager.GetSongFilter(), 1);
        AddAzureCategories(parameters, categories, count);

        return (await DoSearch(null, parameters)).Facets;
    }

    public static void AddAzureCategories(SearchOptions parameters, string categories,
        int count)
    {
        parameters.Facets.AddRange(
            [.. categories.Split(',').Select(c => $"{c},count:{count}")]);
    }

    public virtual async Task<SuggestionList> AzureSuggestions(string query)
    {
        try
        {
            var sp = new SuggestOptions { Size = 50 };

            if (query.Length > 100)
            {
                query = query[..100];
            }

            var response = await Client.SuggestAsync<SearchDocument>(
                query, "songs", sp);

            var comp = new SuggestionComparer();
            var ret = response.Value.Results.Select(
                result => new Suggestion
                {
                    Value = result.Text,
                    Data = result.Document.GetString(SongIdField)
                }).Distinct(comp).Take(10).ToList();

            return new SuggestionList
            {
                Query = query,
                Suggestions = ret
            };
        }
        catch (Exception e)
        {
            Trace.WriteLineIf(
                TraceLevels.General.TraceWarning,
                $"Azure Search Suggestion Failed on '{query}' with '{e.Message}'");
            return null;
        }
    }
    #endregion

    #region Filters
    /// <summary>
    /// The filter as Azure search options. <paramref name="read"/> says which optional fields the
    /// user filter can read (null: none). When the filter has user clauses OData can't decide
    /// (<see cref="SongFilter.NeedsPredicate"/>), the options only narrow the search to a
    /// superset, and the caller has to apply <see cref="SongFilter.PostPredicate"/> itself and say
    /// so with <paramref name="appliesPredicate"/>; a debug build throws for one that doesn't,
    /// since it would silently return songs the filter should have dropped.
    /// </summary>
    public SearchOptions AzureParmsFromFilter(SongFilter filter, int? pageSize = null,
        IndexCapabilities read = null, bool appliesPredicate = false)
    {
        pageSize ??= 25;

        if (filter.IsRaw)
        {
            return new RawSearch(filter).GetAzureSearchParams(pageSize);
        }

        if (!appliesPredicate && filter.NeedsPredicate(read))
        {
            ReportUnappliedPredicate(filter);
        }

        var order = filter.ODataSort;
        var odataFilter = filter.GetOdataFilter(DanceMusicService, read);

        var useLucene = filter.KeywordQuery.IsLucene;
        var ret = new SearchOptions
        {
            QueryType = useLucene ? SearchQueryType.Full : SearchQueryType.Simple,
            SearchMode = useLucene ? SearchMode.All : SearchMode.Any,
            Filter = odataFilter,
            IncludeTotalCount = true,
            Size = pageSize,
            Skip = ((filter.Page ?? 1) - 1) * pageSize
        };
        ret.OrderBy.AddRange(order);
        return ret;
    }

    private static void ReportUnappliedPredicate(SongFilter filter)
    {
        var message = $"A filter whose user clauses need an in-memory test was flattened by a " +
            $"caller that doesn't apply it: {filter}";
#if DEBUG
        throw new InvalidOperationException(message);
#else
        Trace.WriteLine(message);
#endif
    }

    public static SearchOptions AddCruftInfo(SearchOptions parameters, CruftFilter cruft)
    {
        if (cruft == CruftFilter.AllCruft)
        {
            return parameters;
        }

        var extra = new StringBuilder();
        if ((cruft & CruftFilter.NoPublishers) != CruftFilter.NoPublishers)
        {
            _ = extra.Append("Purchase/any()");
        }

        if ((cruft & CruftFilter.NoDances) != CruftFilter.NoDances)
        {
            if (extra.Length > 0)
            {
                _ = extra.Append(" and ");
            }

            _ = extra.Append("DanceTags/any()");
        }

        if ((cruft & CruftFilter.UnconfirmedDances) != CruftFilter.UnconfirmedDances)
        {
            if (extra.Length > 0)
            {
                _ = extra.Append(" and ");
            }

            _ = extra.Append("(not DanceTags/any() or dance_ALL/Votes ne null)");
        }

        if (parameters.Filter == null)
        {
            parameters.Filter = extra.ToString();
        }
        else
        {
            _ = extra.AppendFormat(" and {0}", parameters.Filter);
            parameters.Filter = extra.ToString();
        }

        return parameters;
    }

    #endregion

    #region Search Helpers

    private async Task<SearchResults<SearchDocument>> DoSearch(
        string search, SearchOptions parameters, CruftFilter cruft = CruftFilter.NoCruft)
    {
        parameters = AddCruftInfo(parameters, cruft);
        if (string.IsNullOrWhiteSpace(search))
        {
            search = "*";
        }

        // If the caller hasn't explicitly requested specific fields, restrict to only
        // the two fields actually consumed by CreateSong(). This avoids returning all
        // dance_* complex sub-documents, which the SDK blindly probes as GeoPoint
        // (throwing and catching a JsonException per field per document).
        if (!parameters.Select.Any())
        {
            parameters.Select.Add(SongIdField);
            parameters.Select.Add(PropertiesField);
        }

        try
        {
            var result = await Client.SearchAsync<SearchDocument>(search, parameters);
            Manager.ReportSearchSuccess();
            return result;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Client registration requires a TokenCredential"))
        {
            // Re-throw with a message that will be caught by upper layers
            throw new InvalidOperationException("Azure Search service is unavailable", ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 503 || ex.Status == 429)
        {
            // The service is overloaded/throttled (e.g. throttle-reason: capacityOverloaded)
            // rather than something local to this query, so surface it as the same
            // "unavailable" condition the upper layers already know how to handle
            // (IsSearchServiceError / ServiceHealth.MarkUnavailable + graceful degradation)
            // instead of falling into the retry-without-select path below, which assumes a
            // field-selection mismatch and would just hammer an already-overloaded service
            // with an immediate, un-backed-off second attempt.
            throw new InvalidOperationException("Azure Search service is unavailable", ex);
        }
        catch (Exception ex) when (IsSearchTimeout(ex))
        {
            // Retrying without select would wait out another full network timeout against a
            // service that's already too slow to answer
            throw SearchTimedOut(ex);
        }
        catch (Exception ex)
        {
            DiagnosticCounters.Increment("SongIndex.DoSearch.RetryWithoutSelect");
            Trace.WriteLine($"DoSearch failed: {ex.Message} - retrying without select");
            parameters.Select.Clear();
            try
            {
                var result = await Client.SearchAsync<SearchDocument>(search, parameters);
                Manager.ReportSearchSuccess();
                return result;
            }
            catch (Exception retryEx)
            {
                throw new AggregateException(
                    $"DoSearch failed, then retry without select also failed: {retryEx.Message}",
                    ex, retryEx);
            }
        }
    }
    #endregion

    #region Individual Artists

    /// <summary>
    /// True when this index has the Artists field (added in place by AddMissingIndexFields).
    /// Cached per index by SearchServiceInfo; false if the schema can't be read.
    /// </summary>
    public virtual Task<bool> HasArtistsFieldAsync() => HasFieldAsync(Song.ArtistsField);

    /// <summary>
    /// True when this index has the UserVotes field (added in place by AddMissingIndexFields).
    /// Cached per index by SearchServiceInfo; false if the schema can't be read.
    /// </summary>
    public virtual Task<bool> HasUserVotesFieldAsync() => HasFieldAsync(UserVotesField);

    /// <summary>
    /// The optional fields this index has, for one batch of uploads. Read it once a batch, not once
    /// a song: each field is a schema lookup (cached, but not free).
    /// </summary>
    public virtual async Task<IndexCapabilities> GetCapabilitiesAsync() =>
        new(Artists: await HasArtistsFieldAsync(), UserVotes: await HasUserVotesFieldAsync());

    private async Task<bool> HasFieldAsync(string field)
    {
        try
        {
            return await Info.HasFieldAsync(field, IsNext);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"HasFieldAsync({field}) failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// How many documents actually carry an Artists value, against the whole index. This is the
    /// rollout's verification step (architecture/songs/individual-artists.md §6.3): after a
    /// backfill every song with a credit should have one, and a shortfall means documents were
    /// uploaded by an instance whose schema cache still said the field was absent (the §7.4 trap).
    /// Returns nulls when the field isn't there yet.
    /// </summary>
    public virtual async Task<(long Total, long? WithArtists)> ArtistsCoverageAsync()
    {
        var total = await CountWhere(null);
        return (total, await HasArtistsFieldAsync() ? await CountWhere($"{Song.ArtistsField}/any()") : null);
    }

    /// <summary>
    /// The UserVotes rollout's verification step (architecture/runbooks/user-votes-index-operations.md):
    /// how many documents carry a UserVotes value, and how many have a confirmed dance rating but
    /// no UserVotes. Every vote belongs to a user, so after a backfill the second count should be
    /// zero (or very close: a song whose only votes were never attributed to a user); a larger
    /// number means documents were uploaded by an instance whose schema cache still said the field
    /// was absent, and the backfill needs running again. Nulls when the field isn't there yet.
    /// </summary>
    public virtual async Task<(long? WithUserVotes, long? Missing)> UserVotesCoverageAsync()
    {
        if (!await HasUserVotesFieldAsync())
        {
            return (null, null);
        }

        return (await CountWhere($"{UserVotesField}/any()"),
            await CountWhere($"dance_ALL/{Votes} ne null and not {UserVotesField}/any()"));
    }

    private async Task<long> CountWhere(string filter)
    {
        var parameters = new SearchOptions { Size = 0, IncludeTotalCount = true, Filter = filter };
        var response = await DoSearch("*", parameters, CruftFilter.AllCruft);
        return response.TotalCount ?? 0;
    }

    /// <summary>
    /// What this instance believes about the Artists field, and when it will look at the live
    /// schema again. For the admin display only: the rollout adds the field to the index and then
    /// waits for every instance to notice (architecture/songs/individual-artists.md §5.3), and
    /// this makes that wait visible.
    /// </summary>
    public virtual async Task<(bool Present, DateTime? RefreshesAt)> ArtistsFieldStatusAsync() =>
        (await HasArtistsFieldAsync(), Info.SchemaCacheExpiry(IsNext));

    /// <summary>
    /// Save hook: runs the artist splitter over songs about to be saved and appends an artist-bot
    /// edit to any whose individual artists change. Human- and service-supplied lists are left
    /// alone (see Song.UpdateArtists). Ambiguous splits get their evidence from the index.
    /// Dormant until the artist-bot pseudo user exists (Admin BatchArtists creates it), so history
    /// never shows edits by an unknown user and deploying this code changes nothing on its own.
    /// </summary>
    public async Task UpdateArtists(IEnumerable<Song> songs)
    {
        try
        {
            if (await DanceMusicService.FindUser(Song.ArtistBotUser) == null)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"UpdateArtists skipped: {ex.Message}");
            return;
        }

        foreach (var song in songs.Where(s => !s.IsNull &&
                     s.ArtistsSource is ArtistsSource.None or ArtistsSource.Heuristic))
        {
            try
            {
                var knowledge = await GetArtistKnowledge(song);
                _ = song.UpdateArtists(knowledge);
            }
            catch (Exception ex)
            {
                // Never let the heuristic block a save; the batch job can catch up later
                Trace.WriteLine($"UpdateArtists failed for {song.SongId}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Evidence for the ambiguous separators in one song's credit: how many other songs list each
    /// candidate name as an individual artist. Null (strong rules only) when the credit has no
    /// ambiguous separators or the index doesn't have the Artists field yet.
    /// </summary>
    protected virtual async Task<IArtistKnowledge> GetArtistKnowledge(Song song)
    {
        var recorder = new RecordingArtistKnowledge();
        _ = ArtistSplitter.Split(song.Artist, song.Title, recorder);
        if (recorder.Names.Count == 0 || !await HasArtistsFieldAsync())
        {
            return null;
        }

        var names = recorder.Names.Select(n => n.Replace("'", "''")).ToList();
        var options = new SearchOptions
        {
            Size = 0,
            Filter = $"{Song.ArtistsField}/any(a: search.in(a, '{string.Join("|", names)}', '|')) " +
                $"and {SongIdField} ne '{song.SongId}'"
        };
        // Facet values include co-artists of the matching songs, so leave headroom
        options.Facets.Add($"{Song.ArtistsField},count:{Math.Max(100, names.Count * 20)}");

        var result = await DoSearch(null, options, CruftFilter.AllCruft);
        var knowledge = new ArtistKnowledge();
        if (result.Facets != null && result.Facets.TryGetValue(Song.ArtistsField, out var facets))
        {
            foreach (var facet in facets.Where(f => recorder.Names.Contains(f.Value?.ToString() ?? "")))
            {
                knowledge.Add(facet.Value.ToString(), (int)(facet.Count ?? 0));
            }
        }
        return knowledge;
    }

    /// <summary>
    /// Adds any top-level fields from <see cref="BuildIndex"/> that the live index doesn't have
    /// yet. Adding fields is non-breaking in Azure AI Search (existing documents read as null), so
    /// additive schema changes don't need a versioned index migration. Returns the added names.
    /// </summary>
    public async Task<IReadOnlyList<string>> AddMissingIndexFields()
    {
        // Deliberately not GetSearchIndex(), which resets the index when it can't be read
        var index = await Info.GetIndexAsync(IsNext);
        var missing = BuildIndexFields()
            .Where(f => index.Fields.All(existing => existing.Name != f.Name))
            .ToList();

        if (missing.Count > 0)
        {
            foreach (var field in missing)
            {
                index.Fields.Add(field);
            }

            _ = await Info.CreateOrUpdateIndexAsync(index, IsNext);
            Info.InvalidateSchemaCache();
        }

        return [.. missing.Select(f => f.Name)];
    }

    /// <summary>
    /// Streams each song's individual artists (the indexed Artists field when present and
    /// populated, otherwise the cleaned credit) using key-set pagination, for building the
    /// <see cref="ArtistIndex"/> snapshot.
    /// </summary>
    public virtual async IAsyncEnumerable<IReadOnlyList<string>> StreamSongArtistsAsync(
        CruftFilter cruft = CruftFilter.NoCruft,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const int pageSize = 1000;
        var hasArtists = await HasArtistsFieldAsync();

        DateTimeOffset? lastModified = null;
        string lastId = null;
        var hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var parameters = new SearchOptions { Size = pageSize, IncludeTotalCount = false };
            parameters.OrderBy.Add($"{ModifiedField} desc");
            parameters.OrderBy.Add($"{SongIdField} desc");
            parameters.Select.AddRange([SongIdField, ModifiedField, Song.ArtistField]);
            if (hasArtists)
            {
                parameters.Select.Add(Song.ArtistsField);
            }

            if (lastModified != null && lastId != null)
            {
                var modifiedStr = lastModified.Value.ToString("o");
                // Parenthesized: DoSearch prepends the cruft filter with "and"
                parameters.Filter =
                    $"(({ModifiedField} lt {modifiedStr}) or ({ModifiedField} eq {modifiedStr} and {SongIdField} lt '{lastId}'))";
            }

            var response = await DoSearch(null, parameters, cruft);

            var batchCount = 0;
            foreach (var result in response.GetResults())
            {
                var doc = result.Document;
                lastModified = doc.GetDateTimeOffset(ModifiedField);
                lastId = doc.GetString(SongIdField);
                batchCount++;

                if (hasArtists && doc.TryGetValue(Song.ArtistsField, out var value) &&
                    value is IEnumerable<object> indexed)
                {
                    var artists = indexed.Select(a => a?.ToString()).Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
                    if (artists.Count > 0)
                    {
                        yield return artists;
                        continue;
                    }
                }

                var credit = ArtistSplitter.CleanName(doc.GetString(Song.ArtistField));
                if (credit.Length > 0)
                {
                    yield return [credit];
                }
            }

            hasMore = batchCount == pageSize;
        }
    }

    /// <summary>
    /// Streams the ServiceIds field of every song that has one (SharedIdLog.Seed), with the same
    /// key-set pagination as StreamSongArtistsAsync.
    /// </summary>
    public virtual async IAsyncEnumerable<(Guid SongId, IReadOnlyList<string> ServiceIds)> StreamSongServiceIdsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const int pageSize = 1000;

        DateTimeOffset? lastModified = null;
        string lastId = null;
        var hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var parameters = new SearchOptions { Size = pageSize, IncludeTotalCount = false };
            parameters.OrderBy.Add($"{ModifiedField} desc");
            parameters.OrderBy.Add($"{SongIdField} desc");
            parameters.Select.AddRange([SongIdField, ModifiedField, ServiceIds]);
            parameters.Filter = $"{ServiceIds}/any()";
            if (lastModified != null && lastId != null)
            {
                var modifiedStr = lastModified.Value.ToString("o");
                parameters.Filter +=
                    $" and (({ModifiedField} lt {modifiedStr}) or ({ModifiedField} eq {modifiedStr} and {SongIdField} lt '{lastId}'))";
            }

            var response = await DoSearch(null, parameters, CruftFilter.AllCruft);

            var batchCount = 0;
            foreach (var result in response.GetResults())
            {
                var doc = result.Document;
                lastModified = doc.GetDateTimeOffset(ModifiedField);
                lastId = doc.GetString(SongIdField);
                batchCount++;

                if (Guid.TryParse(lastId, out var songId) &&
                    doc.TryGetValue(ServiceIds, out var value) && value is IEnumerable<object> ids)
                {
                    yield return (songId, [.. ids.Select(id => id?.ToString())
                        .Where(id => !string.IsNullOrWhiteSpace(id))]);
                }
            }

            hasMore = batchCount == pageSize;
        }
    }

    /// <summary>
    /// Builds catalog-wide artist evidence from a light streaming pass over every song's Title and
    /// Artist - the same knowledge the analysis harness uses.
    /// </summary>
    public async Task<ArtistKnowledge> BuildArtistKnowledge(CancellationToken cancellationToken = default)
    {
        var credits = new List<(string Title, string Artist)>();
        await foreach (var song in LoadLightSongsStreamingAsync(cancellationToken))
        {
            credits.Add((song.Title, song.Artist));
        }
        return ArtistKnowledge.FromCredits(credits);
    }

    #endregion

    #region Index Management

    public async Task<SearchIndex> ResetIndex()
    {
        var info = Info;
        try
        {
            var response = await info.DeleteIndexAsync(IsNext);
            Trace.WriteLine(response.Status);
        }
        catch (RequestFailedException ex)
        {
            // SearchTODO: If the index doesn't exist, do we end up here?
            Trace.WriteLine(ex.Message);
        }

        var index = BuildIndex();

        try
        {
            var response = await info.CreateIndexAsync(index, IsNext);
            return response.Value;
        }
        catch (RequestFailedException ex)
        {
            Trace.WriteLine(ex.Message);
            return null;
        }
    }

    public virtual SearchIndex BuildIndex()
    {
        return Info.BuildIndex(
            BuildIndexFields(),
            suggesters: searchSuggesters,
            scoringProfiles: searchScoringProfiles,
            defaultScoringProfile: "Default",
            isNext: IsNext
        );
    }

    public virtual List<SearchField> BuildIndexFields()
    {
        var fields = new List<SearchField>
            {
                new(SongIdField, SearchFieldDataType.String) { IsKey = true },
                new(
                    AltIdField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = false, IsSortable = false, IsFilterable = true,
                    IsFacetable = false
                },
                new(Song.TitleField, SearchFieldDataType.String)
                {
                    IsSearchable = true, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(Song.TitleHashField, SearchFieldDataType.Int32)
                {
                    IsSearchable = false, IsSortable = false, IsFilterable = true,
                    IsFacetable = false
                },
                new(Song.ArtistField, SearchFieldDataType.String)
                {
                    IsSearchable = true, IsSortable = true, IsFilterable = false,
                    IsFacetable = false
                },
                // Added in place to existing indexes (AddMissingIndexFields) - code must tolerate
                // its absence; see HasArtistsFieldAsync and
                // architecture/songs/individual-artists.md §5
                new(
                    Song.ArtistsField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    AlbumsField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    UsersField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                // Added in place, like Artists: code must tolerate its absence (IndexCapabilities).
                // Filterable only - an existing field can't join the suggester without a rebuild
                new(
                    UserVotesField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = false, IsSortable = false, IsFilterable = true, IsFacetable = false
                },
                new(CreatedField, SearchFieldDataType.DateTimeOffset)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(ModifiedField, SearchFieldDataType.DateTimeOffset)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(EditedField, SearchFieldDataType.DateTimeOffset)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(Song.TempoField, SearchFieldDataType.Double)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(Song.LengthField, SearchFieldDataType.Int32)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(BeatField, SearchFieldDataType.Double)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(Song.EnergyField, SearchFieldDataType.Double)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(MoodField, SearchFieldDataType.Double)
                {
                    IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                },
                new(
                    Song.PurchaseField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(LookupStatus, SearchFieldDataType.Boolean)
                {
                    IsSearchable = false, IsSortable = false, IsFilterable = true,
                    IsFacetable = false
                },
                new(
                    Song.DanceTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    DanceTagsInferred, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    GenreTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    StyleTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    TempoTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(
                    OtherTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                },
                new(Song.SampleField, SearchFieldDataType.String)
                {
                    IsSearchable = false, IsSortable = false, IsFilterable = true,
                    IsFacetable = false
                },
                new(
                    ServiceIds, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true,
                    IsFacetable = false
                },
                new(
                    CommentsField, SearchFieldDataType.Collection(SearchFieldDataType.String))
                {
                    IsSearchable = true, IsSortable = false, IsFilterable = true,
                    IsFacetable = false
                },
                new(PropertiesField, SearchFieldDataType.String)
                {
                    IsSearchable = false, IsSortable = false, IsFilterable = false,
                    IsFacetable = false
                },
                IndexFieldFromDanceId("ALL")
            };

        var ids = Dances.Instance.AllDanceTypes.Where(t => t.Id != "ALL").Select(t => IndexFieldFromDanceId(t.Id));
        fields.AddRange(ids);

        return fields;
    }

    protected virtual IList<SearchSuggester> searchSuggesters => [
        new SearchSuggester("songs",
                Song.TitleField, Song.ArtistField, AlbumsField, Song.DanceTags,
                Song.PurchaseField, GenreTags, TempoTags, StyleTags, OtherTags)
    ];

    protected virtual IList<ScoringProfile> searchScoringProfiles => [
        new ScoringProfile("Default")
            {
                TextWeights = new TextWeights(
                    new Dictionary<string, double>
                    {
                        {Song.TitleField, 10},
                        {Song.ArtistField, 10},
                        {CommentsField, 5},
                        {AlbumsField, 2},
                    })
            }
    ];

    private static SearchField IndexFieldFromDanceId(string id)
    {
        return new SearchField(BuildDanceFieldName(id), SearchFieldDataType.Complex)
        {
            Fields =
                {
                   new SearchField(Votes, SearchFieldDataType.Int32)
                    {
                        IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = false
                    },
                   new SearchField(DanceTempoSubField, SearchFieldDataType.Double)
                    {
                        IsSearchable = false, IsSortable = true, IsFilterable = true, IsFacetable = true
                    },
                   new(
                    TempoTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                    {
                        IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                    },
                   new(
                    StyleTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                    {
                        IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                    },
                   new(
                    OtherTags, SearchFieldDataType.Collection(SearchFieldDataType.String))
                    {
                        IsSearchable = true, IsSortable = false, IsFilterable = true, IsFacetable = true
                    },
                }
        };
    }

    protected static string BuildDanceFieldName(string id)
    {
        return $"dance_{id}";
    }

    public virtual async Task<bool> UpdateIndex(IEnumerable<string> dances)
    {
        var index = await GetSearchIndex();
        foreach (var dance in dances)
        {
            var field = IndexFieldFromDanceId(dance);
            if (index.Fields.All(f => f.Name != field.Name))
            {
                index.Fields.Add(field);
            }
        }

        var response = await Info.CreateOrUpdateIndexAsync(index, IsNext);
        return response.Value != null;
    }

    protected virtual object DocumentFromSong(Song song, IndexCapabilities capabilities = null)
    {
        capabilities ??= IndexCapabilities.None;
        var tagMap = DanceMusicService.DanceStats.TagManager.TagMap;

        // Set up the purchase flags
        var purchase = string.IsNullOrWhiteSpace(song.Purchase)
            ? []
            : song.Purchase.ToCharArray().Where(c => MusicService.GetService(c) != null)
                .Select(c => MusicService.GetService(c).Name).ToList();
        if (song.HasSample)
        {
            purchase.Add("Sample");
        }

        if (song.HasEchoNest)
        {
            purchase.Add("EchoNest");
        }

        if (song.BatchProcessed)
        {
            purchase.Add("---");
        }

        if (song.Purchase != null && song.Purchase.Contains('x', StringComparison.OrdinalIgnoreCase))
        {
            Trace.WriteLine($"SongId = {song.SongId}, Purchase = {song.Purchase}");
        }

        var purchaseIds = song.GetExtendedPurchaseIds();

        // And the tags
        var ts = new TagSummary(song.TagSummary, tagMap);
        var genre = ts.GetTagSet("Music");
        var other = ts.GetTagSet("Other");
        var tempo = ts.GetTagSet("Tempo");

        var dance = song.TagSummary.GetTagSet("Dance");

        var comments = new List<string>();
        AccumulateComments(song.Comments, comments);

        foreach (var dr in song.DanceRatings)
        {
            var dobj = Dances.Instance.DanceFromId(dr.DanceId);
            if (dobj is DanceGroup)
            {
                continue;
            }
            AccumulateComments(dr.Comments, comments);
        }

        var users = song.ModifiedBy.Select(
            m =>
                m.UserName.ToLower() +
                (m.Like.HasValue ? m.Like.Value ? "|l" : "|h" : string.Empty)).ToArray();

        var altIds = song.GetAltids().ToArray();

        var doc = new SearchDocument
        {
            [SongIdField] = song.SongId.ToString(),
            [AltIdField] = altIds,
            [Song.TitleField] = song.Title,
            [Song.ArtistField] = song.Artist,
            [Song.LengthField] = song.Length,
            [BeatField] = CleanNumber(song.Danceability),
            [Song.EnergyField] = CleanNumber(song.Energy),
            [MoodField] = CleanNumber(song.Valence),
            [Song.TempoField] = CleanNumber((float?)song.Tempo),
            [CreatedField] = song.Created,
            [ModifiedField] = song.Modified,
            [EditedField] = song.Edited,
            [Song.SampleField] = song.Sample,
            [Song.PurchaseField] = purchase.ToArray(),
            [ServiceIds] = purchaseIds.ToArray(),
            [AlbumsField] = song.Albums.Select(ad => ad.Name).ToArray(),
            [UsersField] = users,
            [Song.DanceTags] = dance.ToArray(),
            [GenreTags] = genre.ToArray(),
            [TempoTags] = tempo.ToArray(),
            [OtherTags] = other.ToArray(),
            [CommentsField] = comments.ToArray(),
            [PropertiesField] = SongPropertyCompression.Compress(SongProperty.Serialize(song.SongProperties, null))
        };

        // Only when the live index has the field: uploading an unknown field fails the whole batch
        if (capabilities.Artists)
        {
            doc[Song.ArtistsField] = song.EffectiveArtists.ToArray();
        }

        if (capabilities.UserVotes)
        {
            doc[UserVotesField] = BuildUserVotes(song);
        }

        var allOther = new HashSet<string>();
        var allTempo = new HashSet<string>();
        var allStyle = new HashSet<string>();
        var hasTempoOverride = false;

        // Set the dance ratings
        foreach (var dr in song.DanceRatings)
        {
            var dobj = Dances.Instance.DanceFromId(dr.DanceId);
            if (dobj is DanceGroup)
            {
                Trace.WriteLine($"Invalid use of group {dobj.Name} in song {song.SongId}");
                continue;
            }
            var oneTempo = dr.TagSummary.GetTagSet("Tempo");
            var oneStyle = dr.TagSummary.GetTagSet("Style");
            var oneOther = dr.TagSummary.GetTagSet("Other");
            doc[BuildDanceFieldName(dr.DanceId)] = new Dictionary<string, object>
                {
                    // -1 is a sentinel for "every vote on this dance came from an unconfirmed
                    // source" (see Song.IsUnconfirmedSource) - never a legitimate value, since a
                    // DanceRating is removed rather than allowed to go negative (see
                    // EditDanceRating/SoftUpdateDanceRating). Keeps unconfirmed-only dances out of
                    // dance_{id}/Votes threshold comparisons by default; see CruftFilter.UnconfirmedDances
                    // and DanceQuery.GetODataFilter for the opt-in path back in.
                    { Votes, dr.IsUnconfirmedOnly ? -1 : dr.Weight },
                    { DanceTempoSubField, CleanNumber((float?)(dr.Tempo ?? song.Tempo)) },
                    { TempoTags, oneTempo.ToArray() },
                    { StyleTags, oneStyle.ToArray() },
                    { OtherTags, oneOther.ToArray() }
                };

            if (song.Tempo != null && dr.Tempo != null && dr.Tempo != song.Tempo)
            {
                hasTempoOverride = true;
            }

            allOther.UnionWith(oneOther);
            allTempo.UnionWith(oneTempo);
            allStyle.UnionWith(oneStyle);
        }

        doc["dance_ALL"] = new Dictionary<string, object>
            {
                { Votes, IndexedVotes(song, null) },
                // Non-null only when at least one dance overrides the song-level tempo; lets
                // searches filter on "dance_ALL/Tempo ne null" to find songs with tempo overrides,
                // since Azure AI Search cannot compare two fields of the same document directly.
                { DanceTempoSubField, hasTempoOverride ? CleanNumber((float?)song.Tempo) : null },
                { TempoTags, allTempo.ToArray() },
                { StyleTags, allStyle.ToArray() },
                { OtherTags, allOther.ToArray() }
            };

        return doc;
    }

    /// <summary>
    /// The <see cref="UserVotesField"/> entries for a song: <c>{user}|{danceId}|+</c> or <c>|-</c>
    /// for each user's net vote (<see cref="Song.UserDanceVotes"/>, whose sign is
    /// <see cref="Song.NormalizedUserDanceRating"/>). Group votes are left out, as group dance
    /// fields are: a query on a group expands to its members.
    /// </summary>
    public static string[] BuildUserVotes(Song song) =>
    [
        .. song.UserDanceVotes()
            .Where(kv => Dances.Instance.DanceFromId(kv.Key.DanceId) is { } d && d is not DanceGroup)
            .Select(kv => $"{kv.Key.User}|{kv.Key.DanceId}|{(kv.Value > 0 ? '+' : '-')}")
            .Order(StringComparer.Ordinal)
    ];

    public async Task<int> UploadIndex(IAsyncEnumerable<string> lines, bool trackDeleted)
    {
        const int chunkSize = 500;
        var added = 0;
        var delete = new List<string>();
        var chunk = new List<Song>();
        var capabilities = await GetCapabilitiesAsync();

        async Task FlushChunk()
        {
            if (chunk.Count == 0) return;
            try
            {
                var docs = chunk.Where(s => !s.IsNull).Select(s => DocumentFromSong(s, capabilities));
                var batch = IndexDocumentsBatch.Upload(docs);
                var results = await Client.IndexDocumentsAsync(batch);
                added += results.Value.Results.Count;
            }
            catch (RequestFailedException ex)
            {
                Trace.WriteLine($"RequestFailedException: {ex.Message}");
            }
            Trace.WriteLine($"Upload Index: {added} songs added.");
            chunk.Clear();
        }

        await foreach (var line in lines)
        {
            AdminMonitor.UpdateTask("AddSongs", added);
            var song = await Song.Create(line, DanceMusicService);
            chunk.Add(song);
            if (trackDeleted)
            {
                delete.AddRange(song.GetAltids());
            }
            if (chunk.Count >= chunkSize)
            {
                await FlushChunk();
            }
        }
        await FlushChunk();

        if (delete.Count <= 0)
        {
            return added;
        }

        try
        {
            var batch = IndexDocumentsBatch.Delete(
                delete.Select(d => new SearchDocument { [SongIdField] = d }));
            var results = await Client.IndexDocumentsAsync(batch);
            Trace.WriteLine($"Deleted = {results.Value.Results.Count}");
        }
        catch (RequestFailedException ex)
        {
            Trace.WriteLine($"RequestFailedException: {ex.Message}");
        }

        return added;
    }

    /// <summary>

    /// Streams song backup data using composite key-set pagination (Modified desc, SongId desc).
    /// This avoids the 100K limit on $skip by filtering on the last seen Modified/SongId pair.
    /// Backs up ALL songs in the index by default, ordered by most recently modified first.
    /// </summary>
    /// <param name="filter">Optional filter to apply</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Async stream of serialized songs</returns>
    public async IAsyncEnumerable<string> BackupIndexStreamingAsync(
        SongFilter filter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        filter ??= Manager.GetSongFilter();

        // Get base filter (may be null or have user filters)
        var baseFilter = filter.GetOdataFilter(DanceMusicService);

        DateTimeOffset? lastModified = null;
        string lastId = null;
        bool hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Build search options for this batch
            var parameters = new SearchOptions
            {
                Size = 1000, // Batch size per request
                Skip = null, // Key-set pagination doesn't use skip
                IncludeTotalCount = false // Don't need count for streaming
            };

            // Composite ordering: Modified desc, then SongId desc for deterministic ordering
            parameters.OrderBy.Add($"{ModifiedField} desc");
            parameters.OrderBy.Add($"{SongIdField} desc");
            parameters.Select.AddRange([SongIdField, ModifiedField, PropertiesField]);

            // Build composite filter: base filter AND (Modified < lastModified OR (Modified = lastModified AND SongId < lastId))
            if (lastModified != null && lastId != null)
            {
                // Format: (Modified lt lastModified) or (Modified eq lastModified and SongId lt lastId)
                var modifiedStr = lastModified.Value.ToString("o"); // ISO 8601 format
                var compositeFilter = $"({ModifiedField} lt {modifiedStr}) or ({ModifiedField} eq {modifiedStr} and {SongIdField} lt '{lastId}')";

                parameters.Filter = string.IsNullOrEmpty(baseFilter)
                    ? compositeFilter
                    : $"({baseFilter}) and ({compositeFilter})";
            }
            else
            {
                parameters.Filter = baseFilter;
            }

            var searchString = string.IsNullOrWhiteSpace(filter.SearchString) ? "*" : filter.SearchString;

            // Fetch next batch. Routed through DoSearch (rather than calling the Search client
            // directly) so every page of a full-index backup exercises its retry-on-failure
            // fallback; CruftFilter.AllCruft keeps AddCruftInfo from adding an extra filter.
            var response = await DoSearch(searchString, parameters, CruftFilter.AllCruft);

            // Stream results from this batch
            var batchCount = 0;
            foreach (var result in response.GetResults())
            {
                yield return Song.Serialize(
                    result.Document.GetString(SongIdField),
                    SongPropertyCompression.Decompress(result.Document.GetString(PropertiesField)));

                // Track last Modified and SongId for next iteration
                lastModified = result.Document.GetDateTimeOffset(ModifiedField);
                lastId = result.Document.GetString(SongIdField);
                batchCount++;
            }

            // If we got fewer than Size results, we're done
            if (batchCount < 1000)
            {
                hasMore = false;
            }
        }
    }

    /// <summary>
    /// Streams every full <see cref="Song"/> in this index using the same composite key-set
    /// pagination (Modified desc, SongId desc) as <see cref="BackupIndexStreamingAsync"/>, so it
    /// has no 100K limit on $skip the way <see cref="StreamAll"/> does. Used for full-index reload
    /// passes (see the Admin area's SearchIndexController.ReloadAllSongs) that need to re-read and re-save every row in
    /// place — e.g. to pick up a new Properties-field compression format or dictionary version on
    /// rows that haven't been edited since. Safe to write back to the same index while streaming:
    /// a save advances a row's Modified time to "now", which only ever moves it *above* the
    /// newest-to-oldest cursor's current position, so it can't be revisited or cause a skip.
    /// </summary>
    public async IAsyncEnumerable<Song> StreamAllSongsAsync(
        SongFilter filter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        filter ??= Manager.GetSongFilter();
        var baseFilter = filter.GetOdataFilter(DanceMusicService);

        DateTimeOffset? lastModified = null;
        string lastId = null;
        bool hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var parameters = new SearchOptions
            {
                Size = 1000,
                Skip = null, // Key-set pagination doesn't use skip
                IncludeTotalCount = false
            };

            parameters.OrderBy.Add($"{ModifiedField} desc");
            parameters.OrderBy.Add($"{SongIdField} desc");
            parameters.Select.AddRange([SongIdField, ModifiedField, PropertiesField]);

            if (lastModified != null && lastId != null)
            {
                var modifiedStr = lastModified.Value.ToString("o");
                var compositeFilter = $"({ModifiedField} lt {modifiedStr}) or ({ModifiedField} eq {modifiedStr} and {SongIdField} lt '{lastId}')";

                parameters.Filter = string.IsNullOrEmpty(baseFilter)
                    ? compositeFilter
                    : $"({baseFilter}) and ({compositeFilter})";
            }
            else
            {
                parameters.Filter = baseFilter;
            }

            var searchString = string.IsNullOrWhiteSpace(filter.SearchString) ? "*" : filter.SearchString;

            // Routed through DoSearch (see BackupIndexStreamingAsync) so a full reindex pass also
            // exercises its retry-on-failure fallback across every row.
            var response = await DoSearch(searchString, parameters, CruftFilter.AllCruft);

            var batchCount = 0;
            foreach (var result in response.GetResults())
            {
                yield return await CreateSong(result.Document);

                lastModified = result.Document.GetDateTimeOffset(ModifiedField);
                lastId = result.Document.GetString(SongIdField);
                batchCount++;
            }

            if (batchCount < 1000)
            {
                hasMore = false;
            }
        }
    }
    #endregion


    #region Helpers
    protected virtual Task<Song> CreateSong(SearchDocument document)
    {
        if (document[PropertiesField] is not string properties || document[SongIdField] is not string sid)
        {
            throw new ArgumentOutOfRangeException(nameof(document));
        }

        if (!Guid.TryParse(sid, out var id))
        {
            throw new ArgumentOutOfRangeException(nameof(document));
        }

        return Song.Create(id, SongPropertyCompression.Decompress(properties), DanceMusicService);
    }

    protected async Task<IEnumerable<Song>> SongsFromAzureResult(
        SearchResults<SearchDocument> result)
    {
        return await CreateSongs(result.GetResults());
    }

    private SearchClient CreateSearchClient()
    {
        return Manager.GetInfo(SearchId).GetSearchClient(IsNext);
    }

    protected static void AccumulateComments(List<UserComment> comments, List<string> accumulator)
    {
        if (comments is { Count: > 0 })
        {
            accumulator.AddRange(comments.Select(c => c.Comment));
        }
    }

    protected static float? CleanNumber(float? f)
    {
        return f.HasValue && !float.IsFinite(f.Value) ? null : f;
    }
    #endregion
}

/// <summary>
/// What <see cref="SongIndex.UnmergeSong"/> saved: the merged song that stays, the songs split
/// back out of it, and the pairs of them that still share a service id.
/// </summary>
public record UnmergeResult(Song Remainder, IReadOnlyList<Song> Restored,
    IReadOnlyList<SharedIdPair> Shared);
