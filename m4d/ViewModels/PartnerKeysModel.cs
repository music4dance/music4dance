using m4d.PublicApi;

using m4dApi;

namespace m4d.ViewModels;

public class PartnerKeysModel
{
    public IReadOnlyList<PartnerClient> Clients { get; init; } = [];
    public bool IsLive { get; init; }
    public string Message { get; init; }
    public string Error { get; init; }
}

/// <summary>The partner unmatched-track review page.</summary>
public class PartnerUnmatchedModel
{
    // The page's views (?show=): pending tracks, tracks found with nothing to attach, or every one
    public const string Pending = "pending";
    public const string Found = "found";
    public const string All = "all";

    public IReadOnlyList<PartnerUnmatchedTrack> Tracks { get; init; } = [];

    // Candidate songs by id, for the tracks above; a song that's gone isn't here
    public IReadOnlyDictionary<Guid, Song> Songs { get; init; } = new Dictionary<Guid, Song>();

    public int PendingCount { get; init; }

    // Found by title and artist with nothing to attach (PartnerUnmatchedStatus.Found)
    public int FoundCount { get; init; }

    // Shared-id pairs that came from ambiguous partner lookups and are still pending
    public int PendingPairs { get; init; }

    // Which tracks the page lists: Pending, Found or All above
    public string Show { get; init; } = PartnerUnmatchedModel.Pending;

    /// <summary>False when PartnerApi:UnmatchedQueueUri isn't set, so nothing arrives.</summary>
    public bool Connected { get; init; }

    public PartnerDrainResult Drained { get; init; }
    public string Message { get; init; }
    public string Error { get; init; }

    /// <summary>
    /// How a candidate compares with the track the partner looked up, graded by the API's own
    /// rules (m4d-api/MatchEvidence.cs). It's the evidence the partner got back with a fuzzy
    /// result, unless the song has been edited since.
    /// </summary>
    public static Evidence EvidenceFor(PartnerUnmatchedTrack track, Song song) =>
        MatchEvidence.Build(track.Title, track.Artist, track.DurationSeconds, song.Title, song.Artist, song.Length);

    // The resolver no longer returns these (MatchEvidence.Unrelated); older rows still list them
    public static bool IsUnrelated(Evidence evidence) => MatchEvidence.Unrelated(evidence);

    public static bool IsSameSong(Evidence evidence) => MatchEvidence.SameSong(evidence);

    /// <summary>
    /// The one song among the track's candidates whose title and artist both match
    /// and whose length is within the tolerance (MatchEvidence.SameSong); null when there's none, or more than one
    /// (a duplicate on our side, which needs a person). The candidates are looked up in
    /// <paramref name="songs"/>, which follows merges, so two ids of one song count once.
    /// </summary>
    public static Song SameSongCandidate(PartnerUnmatchedTrack track, IReadOnlyDictionary<Guid, Song> songs)
    {
        var same = track.Candidates
            .Select(c => songs.TryGetValue(c, out var song) ? song : null)
            .Where(song => song != null && MatchEvidence.SameSong(EvidenceFor(track, song)))
            .GroupBy(song => song.SongId).Select(g => g.First())
            .Take(2)
            .ToList();
        return same.Count == 1 ? same[0] : null;
    }

    /// <summary>Pending rows with an id to attach and one same-song candidate.</summary>
    public int SameSongCount => Tracks.Count(t =>
        t.Status == PartnerUnmatchedStatus.Pending && t.HasTrackId && SameSongCandidate(t, Songs) != null);
}

/// <summary>
/// A partner's read-only view of its own unmatched lookups (/PartnerKeys/Lookups), with what
/// music4dance did about each. Counts and dates are the client's own, from
/// PartnerUnmatchedClients; the result, candidates and ids are the track's, from its latest
/// lookup by any client.
/// </summary>
public class PartnerLookupsModel
{
    // The page's views (?show=): still open (pending or found by title), resolved, or every one
    public const string Open = "open";
    public const string Resolved = "resolved";
    public const string All = "all";

    public PartnerClient Client { get; init; }
    public IReadOnlyList<PartnerUnmatchedClient> Lookups { get; init; } = [];

    // The lookups' candidates and the song each now finds (see SongFor); one that's gone isn't here
    public IReadOnlyDictionary<Guid, Song> Songs { get; init; } = new Dictionary<Guid, Song>();

    public int OpenCount { get; init; }
    public int TotalCount { get; init; }
    public string Show { get; init; } = Open;
    public bool IsAdmin { get; init; }
    public string Error { get; init; }

    /// <summary>
    /// The song a lookup of the track finds now: the one its ids were attached to or added as, or
    /// the title-and-artist match the latest lookup got back. None for an open miss or a dismissal.
    /// </summary>
    public static Guid? SongFor(PartnerUnmatchedTrack track) => track.Status switch
    {
        PartnerUnmatchedStatus.Attached or PartnerUnmatchedStatus.Added or PartnerUnmatchedStatus.Checked
            => track.SongId,
        PartnerUnmatchedStatus.Found when track.Candidates.Count > 0 => track.Candidates[0],
        _ => null,
    };

    /// <summary>What music4dance did about the track, in the partner's terms, and a badge class.</summary>
    public static (string Label, string Detail, string Badge) Outcome(PartnerUnmatchedTrack track) => track.Status switch
    {
        PartnerUnmatchedStatus.Attached => ("Fixed",
            "Your ids were added to the song, so lookups with them now match exactly.", "bg-success"),
        PartnerUnmatchedStatus.Added => ("Added",
            "The song was added to the catalog, so lookups with your ids now match exactly.", "bg-success"),
        PartnerUnmatchedStatus.Checked => ("Match confirmed",
            "We checked that the title-and-artist match is the right song.", "bg-success"),
        PartnerUnmatchedStatus.Found => ("Found by title",
            "Found by title and artist. Send an Apple Music or Spotify id to get an exact match.", "bg-info text-dark"),
        PartnerUnmatchedStatus.Dismissed => ("Not added",
            "Not a song we'll add to the catalog.", "bg-secondary"),
        _ => track.Match == "fuzzy"
            ? ("In review", "We're checking whether a candidate is the right song.", "bg-warning text-dark")
            : ("In review", track.HasIds
                ? "We're looking at adding the song."
                : "Counted as demand. Without ids there's nothing to attach.", "bg-warning text-dark"),
    };
}

public class IssuedKeyModel
{
    public IssuedKey Key { get; init; }
    public string ReturnAction { get; init; }
}

public class PartnerUsageModel
{
    public PartnerClient Client { get; init; }
    public PartnerUsageReport Report { get; init; }

    /// <summary>False when PartnerApi:UsageTableUri isn't set, so there's nothing to read.</summary>
    public bool Connected { get; init; }

    public bool IsAdmin { get; init; }
    public string Error { get; init; }
}

public class PartnerClientsModel
{
    public IReadOnlyList<PartnerClient> Clients { get; init; } = [];
    public bool VaultConnected { get; init; }
    public bool IsLive { get; init; }
    public string Message { get; init; }
    public string Error { get; init; }
    public string ManualCommand { get; init; }
}
