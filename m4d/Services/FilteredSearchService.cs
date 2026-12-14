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
    IReadOnlySet<string> Users);

/// <summary>The ids of every song a filtered search kept, in the search's own order.</summary>
public sealed class FilteredList(IReadOnlyList<Guid> songIds, DateTime built, TimeSpan buildTime)
    : ICachedSongList
{
    public IReadOnlyList<Guid> SongIds { get; } = songIds;
    public int Count => SongIds.Count;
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
    /// so a caller that pages until it gets no songs stops.
    /// </summary>
    public async Task<SearchResults> Search(SongIndex index, FilteredSearchRequest request,
        int page, int pageSize)
    {
        var list = await GetList(index, request);
        return await SongListCache<FilteredList, FilteredListInfo>.Page(
            index, list.SongIds, id => id, page, pageSize, clamp: false, request.SearchText ?? "");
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
    /// Drops every list whose result <paramref name="userName"/>'s edits can change, so their
    /// next search sees the vote or tag they just saved. Called from the song save paths.
    /// </summary>
    public int InvalidateUser(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName) || _cache == null)
        {
            return 0;
        }

        var user = userName.ToLowerInvariant();
        return Cache.RemoveWhere(info => info?.Users != null && info.Users.Contains(user));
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
        if (!order.Any(o => o.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] == SongIndex.SongIdField))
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
