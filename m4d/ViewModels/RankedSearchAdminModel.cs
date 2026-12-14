using DanceLibrary;

using m4d.Services;

namespace m4d.ViewModels;

/// <summary>
/// The admin cached search lists page (/Admin/RankedSearch): the RankedSearchService and
/// FilteredSearchService pools, and optionally one custom search's ranked list with who tagged
/// each song.
/// </summary>
public class RankedSearchAdminModel
{
    public IReadOnlyList<RankedListStatus> Entries { get; set; } = [];
    public TimeSpan Lifetime { get; set; }
    public int MaxLists { get; set; }
    public int MaxSongs { get; set; }
    public int MaxConcurrentBuilds { get; set; }

    public IReadOnlyList<SongListStatus<FilteredList, FilteredListInfo>> FilteredEntries { get; set; } = [];
    public TimeSpan FilteredLifetime { get; set; }
    public int FilteredMaxLists { get; set; }
    public int FilteredMaxSongs { get; set; }
    public int FilteredMaxConcurrentBuilds { get; set; }
    public int FilteredMaxMatches { get; set; }

    /// <summary>The list being viewed; null on the cache overview.</summary>
    public CustomSearch Search { get; set; }
    public DanceObject Dance { get; set; }
    public RankedList List { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; }
    public IReadOnlyList<RankedSongRow> Rows { get; set; } = [];

    /// <summary>How many songs in the list have each rank key, highest first.</summary>
    public IReadOnlyList<(int Rank, int Songs)> Histogram { get; set; } = [];

    public string Error { get; set; }

    public int PageCount => List == null ? 0 : Math.Max(1, (List.Songs.Count + PageSize - 1) / PageSize);
}

/// <summary>One song of a ranked list, with the users who hold one of the search's tags.</summary>
public sealed record RankedSongRow(
    int Position, Guid SongId, string Title, string Artist, int Rank, int? Votes,
    IReadOnlyList<(string User, IReadOnlyList<string> Tags)> Taggers);
