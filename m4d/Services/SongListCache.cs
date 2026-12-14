namespace m4d.Services;

/// <summary>A list of songs a <see cref="SongListCache{TList, TInfo}"/> holds.</summary>
public interface ICachedSongList
{
    /// <summary>How many songs the list holds, which the cache's song bound counts.</summary>
    int Count { get; }
    DateTime Built { get; }
    TimeSpan BuildTime { get; }
}

/// <summary>
/// One cache entry as the admin page shows it. <see cref="Info"/> is what the caller said the
/// list is for.
/// </summary>
public sealed record SongListStatus<TList, TInfo>(
    string Key, TInfo Info, TList List, DateTime LastUsed,
    bool Building, bool Expired, DateTime? FailedAt, string Failure);

/// <summary>
/// Thrown without trying again while a list that has never been built failed to build within
/// <see cref="SongListCache{TList, TInfo}.RetryAfterFailure"/>; the failure is the inner exception.
/// </summary>
public class SongListUnavailableException(string key, Exception inner)
    : Exception($"The song list {key} failed to build recently", inner);

/// <summary>
/// Caches lists of songs that are expensive to build (a search streamed through memory once),
/// keyed by a string. One request builds a list while others wait for it, or are served the
/// expired one if there is one; at most <see cref="MaxConcurrentBuilds"/> builds run at once; the
/// least recently used lists go first once there are more than <see cref="MaxLists"/> lists or
/// <see cref="MaxSongs"/> songs. Each pool (ranked, filtered) is its own instance, with its own
/// bounds, so one can't evict the other. See architecture/search/custom-search-ranking.md.
/// </summary>
public class SongListCache<TList, TInfo>(string name, ILogger logger)
    where TList : class, ICachedSongList
{
    /// <summary>The name the admin page and the log give this pool.</summary>
    public string Name { get; } = name;

    /// <summary>How long a list is served before the next request rebuilds it.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(6);

    /// <summary>
    /// How long after a failed build to leave the key alone: an expired list keeps being served,
    /// and a key with no list fails fast with <see cref="SongListUnavailableException"/>.
    /// </summary>
    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most lists kept; the least recently used go first.</summary>
    public int MaxLists { get; init; } = 512;

    /// <summary>The most songs kept across all lists.</summary>
    public int MaxSongs { get; init; } = 250_000;

    /// <summary>
    /// The most builds that run at once, across all keys. A build streams every match through
    /// memory a thousand songs at a time, so parallel misses queue instead of multiplying that.
    /// </summary>
    public int MaxConcurrentBuilds { get; init; } = 2;

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];
    private SemaphoreSlim _builds;

    private SemaphoreSlim Builds =>
        LazyInitializer.EnsureInitialized(ref _builds, () => new SemaphoreSlim(MaxConcurrentBuilds));

    private sealed class Entry
    {
        public TList List;
        public Task<TList> Building;
        public DateTime LastUsed;
        public DateTime FailedAt = DateTime.MinValue;
        public Exception Failure;
        public TInfo Info;
    }

    /// <summary>
    /// The cached list for <paramref name="key"/>, building it with <paramref name="build"/> when
    /// there's none or it has expired. Only one build per key runs at a time: other callers wait for
    /// it, or get the expired list meanwhile. A failed rebuild serves the expired list; a failed
    /// first build throws, and the key fails fast until <see cref="RetryAfterFailure"/> passes.
    /// <paramref name="info"/> is kept with a new entry, for <see cref="Snapshot"/> and
    /// <see cref="RemoveWhere"/>.
    /// </summary>
    public async Task<TList> GetList(string key, Func<Task<TList>> build, TInfo info = default)
    {
        TaskCompletionSource<TList> mine = null;
        Task<TList> wait;
        Entry entry;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (!_entries.TryGetValue(key, out entry))
            {
                entry = new Entry { Info = info };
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
                throw new SongListUnavailableException(key, entry.Failure);
            }

            if (entry.Building == null)
            {
                mine = new TaskCompletionSource<TList>(TaskCreationOptions.RunContinuationsAsynchronously);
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
            TList list;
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

            logger.LogInformation("{Pool} {Key}: {Count} songs in {Milliseconds} ms",
                Name, key, list.Count, (long)list.BuildTime.TotalMilliseconds);
            mine.SetResult(list);
            return list;
        }
        catch (Exception ex)
        {
            TList stale;
            lock (_lock)
            {
                entry.Building = null;
                entry.FailedAt = DateTime.UtcNow;
                entry.Failure = ex;
                stale = entry.List;
            }

            if (stale != null)
            {
                logger.LogWarning(ex, "{Pool} {Key}: rebuild failed; serving the list built at {Built}",
                    Name, key, stale.Built);
                mine.SetResult(stale);
                return stale;
            }

            logger.LogWarning(ex, "{Pool} {Key}: build failed", Name, key);
            mine.SetException(ex);
            // Observed here, so a build no one else waited on doesn't report it as unobserved
            _ = mine.Task.Exception;
            throw;
        }
    }

    /// <summary>Every cache entry, most recently used first.</summary>
    public IReadOnlyList<SongListStatus<TList, TInfo>> Snapshot()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            return [.. _entries
                .OrderByDescending(e => e.Value.LastUsed)
                .Select(e => new SongListStatus<TList, TInfo>(
                    e.Key, e.Value.Info, e.Value.List, e.Value.LastUsed,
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

    /// <summary>
    /// Drops every entry whose info and list (null while the first build runs) pass
    /// <paramref name="match"/>, as <see cref="Remove"/> does, and returns how many there were.
    /// </summary>
    public int RemoveWhere(Func<TInfo, TList, bool> match)
    {
        lock (_lock)
        {
            var keys = _entries.Where(e => match(e.Value.Info, e.Value.List)).Select(e => e.Key).ToList();
            foreach (var key in keys)
            {
                _ = _entries.Remove(key);
            }

            return keys.Count;
        }
    }

    /// <summary>Drops every list.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    /// <summary>The number of keys in the cache: built, building, or recently failed.</summary>
    public int ListCount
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
        while (_entries.Count > MaxLists || _entries.Values.Sum(e => e.List?.Count ?? 0) > MaxSongs)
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

    /// <summary>
    /// One page of <paramref name="items"/>, the songs loaded by id (<paramref name="id"/>) in
    /// that order. A page past the end is served as the last page, numbered as such, when
    /// <paramref name="clamp"/> is set, and empty otherwise.
    /// </summary>
    internal static async Task<SearchResults> Page<T>(SongIndex index, IReadOnlyList<T> items,
        Func<T, Guid> id, int page, int pageSize, bool clamp, string search = "")
    {
        var lastPage = Math.Max(1, (items.Count + pageSize - 1) / pageSize);
        page = clamp ? Math.Clamp(page, 1, lastPage) : Math.Max(page, 1);
        // long, so an absurd page number doesn't overflow the offset
        var offset = (long)(page - 1) * pageSize;
        List<Guid> ids = offset >= items.Count
            ? []
            : [.. items.Skip((int)offset).Take(pageSize).Select(id)];
        var songs = await index.LoadSongsInOrder(ids);
        return new SearchResults(search, songs.Count, items.Count, page, pageSize, songs,
            new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
    }
}
