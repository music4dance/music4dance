using Azure.Search.Documents;

using DanceLibrary;

using System.Diagnostics;

namespace m4d.Services;

/// <summary>One song's place in a ranked list: its id and the two sort keys.</summary>
public readonly record struct RankedSong(Guid SongId, int Rank, int Votes);

/// <summary>Every song a search matched, in rank order, without the songs themselves.</summary>
public sealed class RankedList(IReadOnlyList<RankedSong> songs, DateTime built, TimeSpan buildTime)
{
    public IReadOnlyList<RankedSong> Songs { get; } = songs;
    public DateTime Built { get; } = built;
    public TimeSpan BuildTime { get; } = buildTime;
}

/// <summary>
/// One cache entry as the admin ranked search page shows it. <see cref="Search"/> and
/// <see cref="Dance"/> say which custom search the list is for (Dance null for all dances).
/// </summary>
public sealed record RankedListStatus(
    string Key, CustomSearch Search, DanceObject Dance, RankedList List, DateTime LastUsed,
    bool Building, bool Expired, DateTime? FailedAt, string Failure);

/// <summary>
/// Thrown without trying again while a list that has never been built failed to build within
/// <see cref="RankedSearchService.RetryAfterFailure"/>; the failure is the inner exception.
/// </summary>
public class RankedSearchUnavailableException(string key, Exception inner)
    : Exception($"The ranked list {key} failed to build recently", inner);

/// <summary>
/// Orders search results by something Azure Search can't sort on, such as how many users
/// tagged a song, and pages through them. A cache miss streams the filter's matches once
/// (<see cref="SongIndex.StreamAll"/>, with only <c>SongId</c> and <c>Properties</c>), computes
/// each song's keys, lets the song go, and keeps a slim sorted list of ids. Each page then loads
/// just its songs by id. Lists are cached per search in a bounded LRU with a lifetime; one request
/// builds a list while others wait for it, or are served the expired one if there is one. See
/// architecture/search/custom-search-ranking.md.
/// </summary>
public class RankedSearchService(ILogger<RankedSearchService> logger)
{
    /// <summary>
    /// How long a list is served before the next request rebuilds it. Six hours matches the
    /// cadence of the related scheduled updates (UpdateSongStats). Songs are always loaded fresh,
    /// so a stale list only delays a song's position (and joining or leaving the list) after a
    /// retag; the tags and votes shown are current.
    /// </summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(6);

    /// <summary>
    /// How long after a failed build to leave the key alone: an expired list keeps being served,
    /// and a key with no list fails fast with <see cref="RankedSearchUnavailableException"/>.
    /// </summary>
    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The most lists kept; the least recently used go first. Sized for every custom search and
    /// dance (3 searches by about 110 dances, plus the all-dances lists), most of which are a few
    /// hundred songs, so a crawler walking every page doesn't evict the lists it just built.
    /// </summary>
    public int MaxLists { get; init; } = 512;

    /// <summary>The most songs kept across all lists (about 24 bytes each).</summary>
    public int MaxSongs { get; init; } = 250_000;

    /// <summary>
    /// The most builds that run at once, across all keys. A build streams every match through
    /// memory a thousand songs at a time, so parallel misses (a crawler fetching every dance)
    /// queue instead of multiplying that.
    /// </summary>
    public int MaxConcurrentBuilds { get; init; } = 2;

    // The most ids LoadSongsInOrder is asked for at once: about 10KB of filter
    private const int MaxLoad = 250;

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];
    private SemaphoreSlim _builds;

    private SemaphoreSlim Builds =>
        LazyInitializer.EnsureInitialized(ref _builds, () => new SemaphoreSlim(MaxConcurrentBuilds));

    private sealed class Entry
    {
        public RankedList List;
        public Task<RankedList> Building;
        public DateTime LastUsed;
        public DateTime FailedAt = DateTime.MinValue;
        public Exception Failure;
        public CustomSearch Search;
        public DanceObject Dance;
    }

    /// <summary>
    /// One page of a custom search, ranked by how many users added one of its tags, then by the
    /// dance's votes (all dances' votes when <paramref name="dance"/> is null).
    /// </summary>
    public async Task<SearchResults> CustomSearch(SongIndex index, CustomSearch search,
        DanceObject dance, int page, int pageSize = 25)
    {
        var list = await CustomSearchList(index, search, dance);
        return await Page(index, list, page, pageSize);
    }

    /// <summary>
    /// The first <paramref name="count"/> songs of a custom search that pass
    /// <paramref name="keep"/>, in the same order as its pages. For the seasonal Spotify
    /// playlists, which keep only the songs that are on Spotify.
    /// </summary>
    public async Task<IReadOnlyList<Song>> CustomSearchTop(SongIndex index, CustomSearch search,
        DanceObject dance, int count, Func<Song, bool> keep)
    {
        var list = await CustomSearchList(index, search, dance);
        var top = new List<Song>(count);
        foreach (var chunk in list.Songs.Chunk(Math.Clamp(count, 25, MaxLoad)))
        {
            var songs = await index.LoadSongsInOrder([.. chunk.Select(s => s.SongId)]);
            top.AddRange(songs.Where(keep).Take(count - top.Count));
            if (top.Count >= count)
            {
                break;
            }
        }
        return top;
    }

    /// <summary>
    /// The whole ranked list for a custom search, from the cache or built now. The admin ranked
    /// search page reads it; pages and playlists go through <see cref="CustomSearch"/> and
    /// <see cref="CustomSearchTop"/>.
    /// </summary>
    public Task<RankedList> CustomSearchList(SongIndex index, CustomSearch search, DanceObject dance)
    {
        var danceId = dance?.Id;
        var tagManager = index.DanceMusicService.DanceStats?.TagManager;
        // An index that ignores the OData filter (the sandbox) gets it applied here instead
        Func<Song, bool> keep = index.AppliesODataFilters
            ? null
            : song => search.Matches(song, dance, tagManager);
        return GetList(
            $"{index.SearchId ?? "default"}{(index.IsNext ? "+next" : "")}|custom|{search.Key}|{danceId ?? "ALL"}",
            () => Build(index, search.ODataFilterFor(dance),
                song => (search.CountTaggers(song, tagManager), SongIndex.IndexedVotes(song, danceId)),
                keep),
            search, dance);
    }

    /// <summary>
    /// Streams the songs matching <paramref name="filter"/> (and <paramref name="keep"/>, when
    /// there is one) and sorts them by <paramref name="rank"/>'s first key, then its second (null
    /// last), both descending, then by SongId so pages are stable.
    /// </summary>
    internal async Task<RankedList> Build(SongIndex index, string filter,
        Func<Song, (int Rank, int? Votes)> rank, Func<Song, bool> keep = null)
    {
        var timer = Stopwatch.StartNew();
        var options = new SearchOptions { Filter = filter };
        // StreamAll pages with $skip, which needs a stable order
        options.OrderBy.Add($"{SongIndex.SongIdField} asc");

        var songs = new List<RankedSong>();
        await foreach (var song in index.StreamAll(null, options, CruftFilter.NoCruft))
        {
            if (song == null || song.IsNull || (keep != null && !keep(song)))
            {
                continue;
            }

            var (key, votes) = rank(song);
            songs.Add(new RankedSong(song.SongId, key, votes ?? int.MinValue));
        }

        songs.Sort(static (a, b) =>
        {
            var c = b.Rank.CompareTo(a.Rank);
            if (c == 0) c = b.Votes.CompareTo(a.Votes);
            return c != 0 ? c : a.SongId.CompareTo(b.SongId);
        });
        return new RankedList(songs, DateTime.UtcNow, timer.Elapsed);
    }

    /// <summary>
    /// The songs on <paramref name="page"/> of <paramref name="list"/>. A page past the end (or an
    /// absurd one, which would overflow the offset) is served as the last page, numbered as such.
    /// </summary>
    internal static async Task<SearchResults> Page(SongIndex index, RankedList list, int page, int pageSize)
    {
        var lastPage = Math.Max(1, (list.Songs.Count + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, lastPage);
        var ids = list.Songs.Skip((page - 1) * pageSize).Take(pageSize).Select(s => s.SongId).ToList();
        var songs = await index.LoadSongsInOrder(ids);
        return new SearchResults(string.Empty, songs.Count, list.Songs.Count, page, pageSize, songs,
            new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
    }

    /// <summary>
    /// The cached list for <paramref name="key"/>, building it with <paramref name="build"/> when
    /// there's none or it has expired. Only one build per key runs at a time: other callers wait for
    /// it, or get the expired list meanwhile. A failed rebuild serves the expired list; a failed
    /// first build throws, and the key fails fast until <see cref="RetryAfterFailure"/> passes.
    /// </summary>
    internal async Task<RankedList> GetList(string key, Func<Task<RankedList>> build,
        CustomSearch search = null, DanceObject dance = null)
    {
        TaskCompletionSource<RankedList> mine = null;
        Task<RankedList> wait;
        Entry entry;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (!_entries.TryGetValue(key, out entry))
            {
                entry = new Entry { Search = search, Dance = dance };
                _entries[key] = entry;
            }

            entry.LastUsed = now;
            var recentlyFailed = now - entry.FailedAt < RetryAfterFailure;
            if (entry.List != null &&
                (now - entry.List.Built < Lifetime || entry.Building != null || recentlyFailed))
            {
                return entry.List;
            }

            if (entry.List == null && entry.Building == null && recentlyFailed)
            {
                throw new RankedSearchUnavailableException(key, entry.Failure);
            }

            if (entry.Building == null)
            {
                mine = new TaskCompletionSource<RankedList>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry.Building = mine.Task;
            }

            wait = entry.Building;
        }

        if (mine == null)
        {
            return await wait;
        }

        try
        {
            RankedList list;
            await Builds.WaitAsync();
            try
            {
                list = await build();
            }
            finally
            {
                _ = Builds.Release();
            }

            lock (_lock)
            {
                entry.List = list;
                entry.Building = null;
                entry.FailedAt = DateTime.MinValue;
                entry.Failure = null;
                // A build can take seconds; without this the list just built is often the least
                // recently used, and Trim would drop it straight away
                entry.LastUsed = DateTime.UtcNow;
                Trim();
            }

            logger.LogInformation("Ranked {Key}: {Count} songs in {Milliseconds} ms",
                key, list.Songs.Count, (long)list.BuildTime.TotalMilliseconds);
            mine.SetResult(list);
            return list;
        }
        catch (Exception ex)
        {
            RankedList stale;
            lock (_lock)
            {
                entry.Building = null;
                entry.FailedAt = DateTime.UtcNow;
                entry.Failure = ex;
                stale = entry.List;
            }

            if (stale != null)
            {
                logger.LogWarning(ex, "Ranked {Key}: rebuild failed; serving the list built at {Built}",
                    key, stale.Built);
                mine.SetResult(stale);
                return stale;
            }

            logger.LogWarning(ex, "Ranked {Key}: build failed", key);
            mine.SetException(ex);
            // Observed here, so a build no one else waited on doesn't report it as unobserved
            _ = mine.Task.Exception;
            throw;
        }
    }

    /// <summary>Every cache entry, most recently used first.</summary>
    public IReadOnlyList<RankedListStatus> Snapshot()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            return [.. _entries
                .OrderByDescending(e => e.Value.LastUsed)
                .Select(e => new RankedListStatus(
                    e.Key, e.Value.Search, e.Value.Dance, e.Value.List, e.Value.LastUsed,
                    e.Value.Building != null,
                    e.Value.List != null && now - e.Value.List.Built >= Lifetime,
                    e.Value.FailedAt == DateTime.MinValue ? null : e.Value.FailedAt,
                    e.Value.Failure?.Message))];
        }
    }

    /// <summary>
    /// Drops one list, so the next request rebuilds it (a build in progress still finishes and
    /// serves its waiters, but isn't kept). False when there's no such key.
    /// </summary>
    public bool Remove(string key)
    {
        lock (_lock)
        {
            return _entries.Remove(key);
        }
    }

    /// <summary>Drops every list, e.g. after a batch that retagged songs.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    /// <summary>The number of keys in the cache: built, building, or recently failed.</summary>
    internal int ListCount
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    // Drops the least recently used entries that aren't building until the cache is within its
    // bounds. Called holding _lock.
    private void Trim()
    {
        while (_entries.Count > MaxLists || _entries.Values.Sum(e => e.List?.Songs.Count ?? 0) > MaxSongs)
        {
            var oldest = _entries
                .Where(e => e.Value.Building == null)
                .OrderBy(e => e.Value.LastUsed)
                .Select(e => e.Key)
                .FirstOrDefault();
            if (oldest == null)
            {
                return;
            }

            _ = _entries.Remove(oldest);
        }
    }
}
