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
    /// <summary>How long a list is served before the next request rebuilds it.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How long an expired list is served after a rebuild fails, before trying again.</summary>
    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most lists kept; the least recently used go first.</summary>
    public int MaxLists { get; init; } = 64;

    /// <summary>The most songs kept across all lists (about 24 bytes each).</summary>
    public int MaxSongs { get; init; } = 250_000;

    // The most ids LoadSongsInOrder is asked for at once: about 10KB of filter
    private const int MaxLoad = 250;

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];

    private sealed class Entry
    {
        public RankedList List;
        public Task<RankedList> Building;
        public DateTime LastUsed;
        public DateTime FailedAt = DateTime.MinValue;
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

    private Task<RankedList> CustomSearchList(SongIndex index, CustomSearch search, DanceObject dance)
    {
        var danceId = dance?.Id;
        var tagManager = index.DanceMusicService.DanceStats?.TagManager;
        return GetList(
            $"{index.SearchId ?? "default"}{(index.IsNext ? "+next" : "")}|custom|{search.Key}|{danceId ?? "ALL"}",
            () => Build(index, search.ODataFilterFor(dance),
                song => (search.CountTaggers(song, tagManager), SongIndex.IndexedVotes(song, danceId))));
    }

    /// <summary>
    /// Streams the songs matching <paramref name="filter"/> and sorts them by
    /// <paramref name="rank"/>'s first key, then its second (null last), both descending, then by
    /// SongId so pages are stable.
    /// </summary>
    internal async Task<RankedList> Build(SongIndex index, string filter,
        Func<Song, (int Rank, int? Votes)> rank)
    {
        var timer = Stopwatch.StartNew();
        var options = new SearchOptions { Filter = filter };
        // StreamAll pages with $skip, which needs a stable order
        options.OrderBy.Add($"{SongIndex.SongIdField} asc");

        var songs = new List<RankedSong>();
        await foreach (var song in index.StreamAll(null, options, CruftFilter.NoCruft))
        {
            if (song == null || song.IsNull)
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

    internal static async Task<SearchResults> Page(SongIndex index, RankedList list, int page, int pageSize)
    {
        page = Math.Max(page, 1);
        var ids = list.Songs.Skip((page - 1) * pageSize).Take(pageSize).Select(s => s.SongId).ToList();
        var songs = await index.LoadSongsInOrder(ids);
        return new SearchResults(string.Empty, songs.Count, list.Songs.Count, page, pageSize, songs,
            new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
    }

    /// <summary>
    /// The cached list for <paramref name="key"/>, building it with <paramref name="build"/> when
    /// there's none or it has expired. Only one build per key runs at a time: other callers wait for
    /// it, or get the expired list meanwhile.
    /// </summary>
    internal async Task<RankedList> GetList(string key, Func<Task<RankedList>> build)
    {
        TaskCompletionSource<RankedList> mine = null;
        Task<RankedList> wait;
        Entry entry;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (!_entries.TryGetValue(key, out entry))
            {
                entry = new Entry();
                _entries[key] = entry;
            }

            entry.LastUsed = now;
            if (entry.List != null &&
                (now - entry.List.Built < Lifetime || entry.Building != null ||
                 now - entry.FailedAt < RetryAfterFailure))
            {
                return entry.List;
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
            var list = await build();
            lock (_lock)
            {
                entry.List = list;
                entry.Building = null;
                Trim();
            }

            logger.LogInformation("Ranked {Key}: {Count} songs in {Milliseconds} ms",
                key, list.Songs.Count, (long)list.BuildTime.TotalMilliseconds);
            mine.SetResult(list);
            return list;
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                entry.Building = null;
                entry.FailedAt = DateTime.UtcNow;
                if (entry.List == null && _entries.TryGetValue(key, out var current) && current == entry)
                {
                    _ = _entries.Remove(key);
                }
            }

            mine.SetException(ex);
            // Observed here, so a build no one else waited on doesn't report it as unobserved
            _ = mine.Task.Exception;
            throw;
        }
    }

    /// <summary>The number of lists in the cache, built or building.</summary>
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

    // Drops the least recently used built lists until the cache is within its bounds. Called
    // holding _lock. Lists being built aren't dropped.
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
