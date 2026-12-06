using System.Text.Json.Serialization;

namespace m4dApi;

/// <summary>
/// A candidate in an unmatched message: the song, and for an ambiguous result the supplied ids
/// (as methods: isrc, appleMusicId, spotifyId) that point at it.
/// </summary>
public record UnmatchedCandidate(string SongId, string[] MatchedBy);

/// <summary>
/// One track the resolve endpoint couldn't match exactly, as the API writes it to the unmatched
/// queue and the web app reads it back. <see cref="Count"/> is how many lookups of the track an
/// instance saw since its last flush, so a popular miss is one message per flush, not one per
/// call. Linked into the web app, so both sides share one shape. See the Reviewing unmatched ids
/// section of architecture/plans/partner-api-standalone-host.md.
/// </summary>
public record UnmatchedMessage(
    string ClientId,
    string Match,
    string Isrc,
    string AppleMusicId,
    string SpotifyId,
    string Title,
    string Artist,
    int? DurationSeconds,
    UnmatchedCandidate[] Candidates,
    int Count,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen)
{
    /// <summary>
    /// The track's identity: its normalized ids when it has any, else its title and artist.
    /// Lookups with the same key are the same track to the queue and the review table.
    /// </summary>
    [JsonIgnore]
    public string Key => UnmatchedTracks.Key(Isrc, AppleMusicId, SpotifyId, Title, Artist);
}

public static class UnmatchedTracks
{
    public const string QueueName = "unmatched";

    // The review table's key column; ids alone are well under this, and a title-and-artist key
    // is cut to fit
    public const int MaxKeyLength = 200;

    /// <summary>
    /// Whether a lookup's result goes to the review queue. Exact matches never do. A fuzzy match
    /// does only when the lookup carried an Apple Music or Spotify id, the ids the review page can
    /// attach to the matched song: a title-and-artist (or ISRC-only) lookup that found the song
    /// leaves nothing to do. A miss always does, as demand for a song the catalog lacks.
    /// </summary>
    public static bool Queues(string match, string appleMusicId, string spotifyId) => match switch
    {
        "ambiguous" or "none" => true,
        "fuzzy" => !string.IsNullOrWhiteSpace(appleMusicId) || !string.IsNullOrWhiteSpace(spotifyId),
        _ => false,
    };

    public static string NormalizeIsrc(string isrc) =>
        string.IsNullOrWhiteSpace(isrc) ? null : isrc.Replace("-", string.Empty).Trim().ToUpperInvariant();

    public static string Key(string isrc, string appleMusicId, string spotifyId, string title, string artist)
    {
        var ids = new[]
            {
                Id("R", NormalizeIsrc(isrc)), Id("I", appleMusicId?.Trim()), Id("S", spotifyId?.Trim()),
            }
            .Where(id => id != null)
            .ToArray();
        var key = ids.Length > 0
            ? string.Join(",", ids)
            : $"T:{Fold(title)}|{Fold(artist)}";
        return key.Length > MaxKeyLength ? key[..MaxKeyLength] : key;
    }

    /// <summary>
    /// A supplied id spelled the way the index's ServiceIds field spells it (R:…, I:…, S:…), for
    /// the shared-id queue. Null for an unknown method or a missing id.
    /// </summary>
    public static string ServiceId(string method, UnmatchedMessage message) => method switch
    {
        "isrc" => Id("R", NormalizeIsrc(message.Isrc)),
        "appleMusicId" => Id("I", message.AppleMusicId?.Trim()),
        "spotifyId" => Id("S", message.SpotifyId?.Trim()),
        _ => null,
    };

    private static string Id(string prefix, string id) => string.IsNullOrEmpty(id) ? null : $"{prefix}:{id}";

    private static string Fold(string s) =>
        string.Join(" ", (s ?? string.Empty).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
