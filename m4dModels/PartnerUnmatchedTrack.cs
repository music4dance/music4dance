namespace m4dModels;

public enum PartnerUnmatchedStatus
{
    Pending = 0,

    // The partner's ids were attached to an existing song
    Attached = 1,

    // A new song was added from the partner's ids
    Added = 2,

    // Nothing to do (not a song we want, or nothing to attach)
    Dismissed = 3,

    // Set by the drain, not an admin: the latest lookup found the song by title and artist and
    // carried no Apple Music or Spotify id, so there's nothing to attach. Kept, and counted, as
    // demand; a later miss moves it back to Pending
    Found = 4,

    // A Found track whose match an admin confirmed. Unlike Dismissed, it isn't final: if a later
    // lookup finds nothing (the song was deleted, say), the drain moves it back to Pending
    Checked = 5
}

/// <summary>
/// A track a partner looked up through the partner API (m4d-api) that came back fuzzy or not
/// at all, drained from the API's unmatched queue for an admin to attach the partner's ids to a
/// song, add the song, or dismiss it. One row per track, keyed by its normalized ids (or its
/// title and artist when it has none), with a request count as the demand signal. A fuzzy track
/// with nothing to attach is <see cref="PartnerUnmatchedStatus.Found"/> rather than Pending.
/// Status is a concurrency token: the drain and the admin actions both write it, from different
/// contexts, so neither can overwrite the other's change unseen. Ambiguous results go to
/// SharedIdCandidates instead. See the Reviewing unmatched ids section of
/// architecture/infrastructure/partner-api.md.
/// </summary>
public class PartnerUnmatchedTrack
{
    public int Id { get; set; }

    // UnmatchedTracks.Key: "R:…,I:…,S:…", or "T:title|artist"
    public string TrackKey { get; set; }

    public string Isrc { get; set; }
    public string AppleMusicId { get; set; }
    public string SpotifyId { get; set; }
    public string Title { get; set; }
    public string Artist { get; set; }
    public int? DurationSeconds { get; set; }

    // The latest lookup's result (fuzzy or none) and its candidate song ids, comma-separated
    public string Match { get; set; }
    public string CandidateSongIds { get; set; }

    // The client of the latest lookup; Clients has each client's own lookups
    public string ClientId { get; set; }

    public List<PartnerUnmatchedClient> Clients { get; set; } = [];

    public int Requests { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }

    public PartnerUnmatchedStatus Status { get; set; }
    public string ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }

    // The song the ids were attached to or added as
    public Guid? SongId { get; set; }

    public bool HasIds =>
        !string.IsNullOrEmpty(Isrc) || !string.IsNullOrEmpty(AppleMusicId) || !string.IsNullOrEmpty(SpotifyId);

    // Attach and Add look up a service track, which needs an Apple Music or Spotify id
    public bool HasTrackId => !string.IsNullOrEmpty(AppleMusicId) || !string.IsNullOrEmpty(SpotifyId);

    // Not yet resolved by an admin, so the drain still sets its status and the actions still apply
    public bool IsOpen => Status is PartnerUnmatchedStatus.Pending or PartnerUnmatchedStatus.Found;

    public IReadOnlyList<Guid> Candidates =>
        [.. (CandidateSongIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)];
}

/// <summary>
/// One client's lookups of a <see cref="PartnerUnmatchedTrack"/>: the track's Requests and dates
/// add up every client's, so this is what a partner's read-only lookups page
/// (/PartnerKeys/Lookups) lists and counts. Written by the drain alongside the track.
/// </summary>
public class PartnerUnmatchedClient
{
    public int TrackId { get; set; }
    public PartnerUnmatchedTrack Track { get; set; }

    public string ClientId { get; set; }

    public int Requests { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
}
