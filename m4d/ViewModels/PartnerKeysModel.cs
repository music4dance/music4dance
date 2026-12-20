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
