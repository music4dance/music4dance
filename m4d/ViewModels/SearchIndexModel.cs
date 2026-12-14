namespace m4d.ViewModels;

/// <summary>The Search Index admin page (/Admin/SearchIndex): one row per configured index</summary>
public class SearchIndexModel
{
    public IReadOnlyList<SearchIndexRow> Rows { get; init; } = [];

    /// <summary>Whether the ArtistIndex feature flag is on (artist pages read the Artists field)</summary>
    public bool ArtistIndexEnabled { get; init; }

    /// <summary>Where the in-memory dance stats were last loaded from, and when</summary>
    public string StatsSource { get; init; }

    public DateTime StatsUpdated { get; init; }
}

public class SearchIndexRow
{
    /// <summary>The configuration id: SongIndexProd, SongIndexTest, SongIndexExperimental</summary>
    public string Id { get; init; }

    /// <summary>The Azure index name for this build's schema version, e.g. songs-prod-3; null when there is none</summary>
    public string IndexName { get; set; }

    /// <summary>Whether this is the index the site is serving from</summary>
    public bool Active { get; init; }

    public bool ArtistsField { get; set; }

    /// <summary>When this instance next re-reads the index schema</summary>
    public DateTime? SchemaRefreshesAt { get; set; }

    public long? Total { get; set; }

    /// <summary>How many songs have the Artists field filled in; null when the field is absent</summary>
    public long? WithArtists { get; set; }

    public bool UserVotesField { get; set; }

    /// <summary>How many songs have the UserVotes field filled in; null when the field is absent</summary>
    public long? WithUserVotes { get; set; }

    /// <summary>
    /// Songs with a confirmed dance rating but no UserVotes: zero once the backfill is done;
    /// null when the field is absent
    /// </summary>
    public long? MissingUserVotes { get; set; }

    /// <summary>Why the status couldn't be read, when it couldn't</summary>
    public string Error { get; set; }
}
