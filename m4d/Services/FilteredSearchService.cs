using Azure.Search.Documents;

using System.Diagnostics;

namespace m4d.Services;

/// <summary>
/// A search with an in-memory test that Azure Search can't do. <see cref="Key"/> names what
/// <see cref="Predicate"/> tests, since the cache can't key a lambda: with the cruft level and
/// the index it is the cache key, so it must also cover <see cref="SearchText"/> and
/// <see cref="Options"/> (a caller usually builds it from the normalized filter). <see cref="Users"/>
/// are the users whose own edits change the result: <see cref="FilteredSearchService.InvalidateUser"/>
/// drops the list when one of them saves a song.
/// </summary>
public sealed record FilteredSearchRequest(
    string Key,
    string SearchText,
    SearchOptions Options,
    CruftFilter Cruft,
    Func<Song, bool> Predicate,
    IReadOnlySet<string> Users)
{
    /// <summary>
    /// A request whose key is everything that decides which songs stream, and in what order (not
    /// the page), plus <paramref name="predicateKey"/>.
    /// </summary>
    public static FilteredSearchRequest Create(string searchText, SearchOptions options, CruftFilter cruft,
        string predicateKey, Func<Song, bool> predicate, IReadOnlySet<string> users)
    {
        var key = string.Join("|",
            searchText ?? "", options.Filter ?? "", string.Join(",", options.OrderBy),
            options.QueryType?.ToString() ?? "", options.SearchMode?.ToString() ?? "",
            string.Join(",", options.SearchFields), options.ScoringProfile ?? "",
            string.Join(",", options.ScoringParameters), predicateKey);
        return new FilteredSearchRequest(key, searchText, options, cruft, predicate,
            users ?? new HashSet<string>());
    }
}

/// <summary>The ids of every song a filtered search kept, in the search's own order.</summary>
public sealed class FilteredList(IReadOnlyList<Guid> songIds, DateTime built, TimeSpan buildTime)
    : ICachedSongList
{
    public IReadOnlyList<Guid> SongIds { get; } = songIds;
    public int Count => SongIds.Count;

    /// <summary>True when the list holds any of <paramref name="ids"/>.</summary>
    public bool ContainsAny(IReadOnlySet<Guid> ids) => SongIds.Any(ids.Contains);
    public DateTime Built { get; } = built;
    public TimeSpan BuildTime { get; } = buildTime;
}

/// <summary>
/// What a filtered list is for, as the admin page shows it: the request's key, and the users
/// (lowercased) whose edits drop it.
/// </summary>
public sealed record FilteredListInfo(string Key, IReadOnlySet<string> Users);

/// <summary>
/// A filtered search matched more songs than <see cref="SongIndex.StreamAll"/> can page through
/// with <c>$skip</c>, before the in-memory test.
/// </summary>
public class FilteredSearchTooLargeException(long count, int max)
    : Exception($"This search matches {count:N0} songs before it can be narrowed down, more than the " +
        $"{max:N0} it can look through. Add a dance, tag or other filter to narrow it.")
{
    public long Count { get; } = count;
}

/// <summary>
/// Runs searches that need an in-memory test (a vote search, edited-by) and pages through them.
/// A cache miss streams the search's matches once (<see cref="SongIndex.StreamAll"/>, with only
/// <c>SongId</c> and <c>Properties</c>), tests each song, lets it go, and keeps the ids that pass in
/// the search's own order. Each page then loads just its songs by id, so the tags and votes shown
/// are current; only joining or leaving the list waits for a rebuild. Lists live in their own pool
/// (<see cref="SongListCache{TList, TInfo}"/>), separate from the ranked custom search lists, so a
/// burst of these can't evict those. See architecture/search/custom-search-ranking.md.
/// </summary>
public class FilteredSearchService(ILogger<FilteredSearchService> logger)
{
    /// <summary>
    /// How long a list is served before the next request rebuilds it. Short, because the cache is
    /// per instance and <see cref="InvalidateUser"/> only reaches this one: this bounds how long
    /// another instance shows a list from before a user's edit.
    /// </summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after a failed build to leave the key alone.</summary>
    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The most lists kept; the least recently used go first.</summary>
    public int MaxLists { get; init; } = 256;

    /// <summary>The most songs kept across all lists (16 bytes each).</summary>
    public int MaxSongs { get; init; } = 500_000;

    /// <summary>The most builds that run at once, across all keys.</summary>
    public int MaxConcurrentBuilds { get; init; } = 2;

    /// <summary>
    /// The most songs a build streams before its test: Azure Search's limit on <c>$skip</c>, which
    /// <see cref="SongIndex.StreamAll"/> pages with.
    /// </summary>
    public int MaxMatches { get; init; } = 100_000;

    /// <summary>
    /// How long after a save to drop the lists it changes a second time. Azure Search makes an
    /// uploaded document searchable about a second after the upload, so a list rebuilt in between
    /// streams the old document; dropping it again bounds that to this delay instead of
    /// <see cref="Lifetime"/>. Zero turns the second pass off.
    /// </summary>
    public TimeSpan IndexDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The shared service hears about every save through <paramref name="searchService"/>
    /// (<see cref="ISearchServiceManager.ReportSongsSaved"/>). A service made without one (a
    /// SongSearch with none passed in, tests) only drops lists when told to.
    /// </summary>
    public FilteredSearchService(ILogger<FilteredSearchService> logger, ISearchServiceManager searchService)
        : this(logger)
    {
        searchService?.AddSongsSavedHandler(songs => _ = SongsSaved(songs));
    }

    // The most ids LoadSongsInOrder is asked for at once: about 10KB of filter
    private const int MaxLoad = 250;

    private SongListCache<FilteredList, FilteredListInfo> _cache;

    // Built on first use, so it picks up the bounds set by the initializer
    private SongListCache<FilteredList, FilteredListInfo> Cache =>
        LazyInitializer.EnsureInitialized(ref _cache, () => new SongListCache<FilteredList, FilteredListInfo>("Filtered", logger)
        {
            Lifetime = Lifetime,
            RetryAfterFailure = RetryAfterFailure,
            MaxLists = MaxLists,
            MaxSongs = MaxSongs,
            MaxConcurrentBuilds = MaxConcurrentBuilds,
        });

    /// <summary>
    /// One page of the songs that match <paramref name="request"/>. A page past the end is empty,
    /// so a caller that pages until it gets no songs stops. <paramref name="query"/> is what the
    /// results report as their query (the search text when null).
    /// </summary>
    public Task<SearchResults> Search(SongIndex index, FilteredSearchRequest request,
        int page, int pageSize, string query = null) =>
        SearchFrom(index, request, (long)(Math.Max(page, 1) - 1) * pageSize, pageSize, query);

    /// <summary>
    /// The <paramref name="size"/> songs that match <paramref name="request"/> starting at
    /// <paramref name="skip"/>, which needn't be a multiple of the size. Past the end is empty.
    /// </summary>
    public async Task<SearchResults> SearchFrom(SongIndex index, FilteredSearchRequest request,
        long skip, int size, string query = null)
    {
        size = Math.Max(size, 1);
        skip = Math.Max(skip, 0);
        var list = await GetList(index, request);
        List<Guid> ids = skip >= list.Count
            ? []
            : [.. list.SongIds.Skip((int)skip).Take(size)];
        var songs = await index.LoadSongsInOrder(ids);
        return new SearchResults(query ?? request.SearchText ?? "", songs.Count, list.Count,
            (int)Math.Min(skip / size + 1, int.MaxValue), size, songs,
            new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
    }

    /// <summary>Every song that matches <paramref name="request"/>, in order.</summary>
    public async IAsyncEnumerable<Song> StreamAll(SongIndex index, FilteredSearchRequest request)
    {
        var list = await GetList(index, request);
        foreach (var chunk in list.SongIds.Chunk(MaxLoad))
        {
            foreach (var song in await index.LoadSongsInOrder(chunk))
            {
                yield return song;
            }
        }
    }

    /// <summary>
    /// Drops every list whose result <paramref name="userName"/>'s edits can change, now and again
    /// after <see cref="IndexDelay"/>.
    /// </summary>
    public int InvalidateUser(string userName) => Invalidate([userName], new HashSet<Guid>());

    /// <summary>
    /// Drops the lists that saving <paramref name="songs"/> can change: those naming a user who
    /// edited one of them (a new vote or tag can add the song), and those holding one of them (an
    /// undo or a deletion can take it out), now and again after <see cref="IndexDelay"/>. Called
    /// for every save, through <see cref="ISearchServiceManager.ReportSongsSaved"/>.
    /// </summary>
    public int SongsSaved(IReadOnlyCollection<Song> songs)
    {
        if (songs == null || songs.Count == 0 || _cache == null)
        {
            return 0;
        }

        try
        {
            return Invalidate(
                songs.SelectMany(s => s.ModifiedBy).Select(m => m.UserName),
                songs.Select(s => s.SongId).ToHashSet());
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Filtered: couldn't drop the lists changed by a save");
            return 0;
        }
    }

    private int Invalidate(IEnumerable<string> users, IReadOnlySet<Guid> songIds)
    {
        if (_cache == null)
        {
            return 0;
        }

        var names = users
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.ToLowerInvariant())
            .ToHashSet();
        if (names.Count == 0 && songIds.Count == 0)
        {
            return 0;
        }

        // A list still being built (null) might hold one of the songs, so it goes too
        bool Match(FilteredListInfo info, FilteredList list) =>
            (info?.Users != null && info.Users.Overlaps(names)) ||
            (songIds.Count > 0 && (list == null || list.ContainsAny(songIds)));

        var removed = Cache.RemoveWhere(Match);
        if (IndexDelay > TimeSpan.Zero)
        {
            // A list rebuilt before the index caught up holds the old songs: drop it again
            _ = Task.Delay(IndexDelay).ContinueWith(_ => Cache.RemoveWhere(Match), TaskScheduler.Default);
        }

        return removed;
    }

    /// <summary>The whole list for <paramref name="request"/>, from the cache or built now.</summary>
    internal async Task<FilteredList> GetList(SongIndex index, FilteredSearchRequest request)
    {
        try
        {
            return await Cache.GetList(
                CacheKey(index, request),
                () => Build(index, request),
                new FilteredListInfo(request.Key,
                    (request.Users ?? new HashSet<string>())
                        .Where(u => !string.IsNullOrWhiteSpace(u))
                        .Select(u => u.ToLowerInvariant())
                        .ToHashSet()));
        }
        catch (SongListUnavailableException ex) when (ex.InnerException is FilteredSearchTooLargeException tooLarge)
        {
            // Within the retry window the cache doesn't try again: say why, as the build did
            throw new FilteredSearchTooLargeException(tooLarge.Count, MaxMatches);
        }
    }

    internal static string CacheKey(SongIndex index, FilteredSearchRequest request) =>
        $"{index.SearchId ?? "default"}{(index.IsNext ? "+next" : "")}|filtered|{request.Cruft}|{request.Key}";

    /// <summary>
    /// Streams the songs matching the request's search and keeps the ids of those that pass its
    /// predicate, in the search's order with SongId breaking ties (so <c>$skip</c> pages neither
    /// overlap nor leave gaps). Fails with <see cref="FilteredSearchTooLargeException"/> rather
    /// than stream past <see cref="MaxMatches"/>.
    /// </summary>
    internal async Task<FilteredList> Build(SongIndex index, FilteredSearchRequest request)
    {
        var timer = Stopwatch.StartNew();
        var options = StreamOptions(request.Options);

        var count = await index.CountMatches(request.SearchText, options, request.Cruft);
        if (count > MaxMatches)
        {
            throw new FilteredSearchTooLargeException(count, MaxMatches);
        }

        var ids = new List<Guid>();
        await foreach (var song in index.StreamAll(request.SearchText, options, request.Cruft))
        {
            if (song != null && !song.IsNull && request.Predicate(song))
            {
                ids.Add(song.SongId);
            }
        }

        return new FilteredList(ids, DateTime.UtcNow, timer.Elapsed);
    }

    // A copy of the search's options with an order $skip can page through: the search's own sort
    // (relevance when it has none), then SongId
    private static SearchOptions StreamOptions(SearchOptions source)
    {
        var options = new SearchOptions
        {
            Filter = source.Filter,
            QueryType = source.QueryType,
            SearchMode = source.SearchMode,
            ScoringProfile = source.ScoringProfile,
        };
        options.SearchFields.AddRange(source.SearchFields);
        options.ScoringParameters.AddRange(source.ScoringParameters);

        List<string> order = source.OrderBy.Count > 0 ? [.. source.OrderBy] : ["search.score() desc"];
        order.RemoveAll(string.IsNullOrWhiteSpace);
        if (order.Count == 0)
        {
            order.Add("search.score() desc");
        }

        if (!order.Any(o => o.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == SongIndex.SongIdField))
        {
            order.Add($"{SongIndex.SongIdField} asc");
        }

        options.OrderBy.AddRange(order);
        return options;
    }

    /// <summary>Every cache entry, most recently used first.</summary>
    public IReadOnlyList<SongListStatus<FilteredList, FilteredListInfo>> Snapshot() => Cache.Snapshot();

    /// <summary>Drops one list. False when there's no such key.</summary>
    public bool Remove(string key) => Cache.Remove(key);

    /// <summary>Drops every list.</summary>
    public void Clear() => Cache.Clear();

    /// <summary>The number of keys in the cache: built, building, or recently failed.</summary>
    internal int ListCount => Cache.ListCount;
}
