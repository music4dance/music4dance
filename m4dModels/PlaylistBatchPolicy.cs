namespace m4dModels;

public enum PlaylistUpdateOutcome
{
    // SpotifyFromSearch: the tracks were rewritten. SongsFromSpotify: new tracks were merged.
    Updated,
    // Nothing to do: a SongsFromSpotify playlist with no new tracks, or a seasonal playlist whose
    // search finds no songs (BulkCreateHoliday can create those by design)
    Unchanged,
    // Spotify answered 404 for a SongsFromSpotify playlist; MissingPlaylistPolicy handles it
    NotFound,
    Failed,
    // The search service is down. Every SpotifyFromSearch playlist would fail the same way, so
    // the batch stops at the first one
    SearchUnavailable
}

/// <summary>
/// What updating one playlist came to: the line for the batch status, and its outcome.
/// </summary>
public record PlaylistUpdateResult(string Message, PlaylistUpdateOutcome Outcome)
{
    public bool Failed => Outcome is PlaylistUpdateOutcome.Failed or PlaylistUpdateOutcome.SearchUnavailable;

    public static PlaylistUpdateResult Updated(string message) => new(message, PlaylistUpdateOutcome.Updated);
    public static PlaylistUpdateResult Unchanged(string message) => new(message, PlaylistUpdateOutcome.Unchanged);
    public static PlaylistUpdateResult NotFound(string message) => new(message, PlaylistUpdateOutcome.NotFound);
    public static PlaylistUpdateResult Failure(string message) => new(message, PlaylistUpdateOutcome.Failed);

    public static PlaylistUpdateResult SearchUnavailable(string message) =>
        new(message, PlaylistUpdateOutcome.SearchUnavailable);
}

/// <summary>
/// The tally of one playlist batch. Skipped rows weren't attempted: a SongsFromSpotify playlist
/// whose owner isn't a site user (its import needs the owner).
/// </summary>
public record PlaylistBatchCounts(int Updated, int Unchanged, int NotFound, int Failed, int Skipped)
{
    public int Attempted => Updated + Unchanged + NotFound + Failed;

    public static PlaylistBatchCounts From(IEnumerable<PlaylistUpdateResult> results, int skipped)
    {
        var list = results.ToList();
        int Count(Func<PlaylistUpdateResult, bool> match) => list.Count(match);
        return new PlaylistBatchCounts(
            Count(r => r.Outcome == PlaylistUpdateOutcome.Updated),
            Count(r => r.Outcome == PlaylistUpdateOutcome.Unchanged),
            Count(r => r.Outcome == PlaylistUpdateOutcome.NotFound),
            Count(r => r.Failed),
            skipped);
    }

    public string Summary =>
        $"{Updated} of {Attempted} updated, {Unchanged} unchanged, {NotFound} not found, {Failed} failed, " +
        $"{Skipped} skipped (owner not found)";
}

/// <summary>
/// Decides when a scheduled playlist batch has gone wrong enough to email the admins. Nobody
/// watches the scheduled runs, and their per-playlist results only reach the AdminMonitor status,
/// which the next admin task replaces: the Holiday and Halloween playlists missed the 2026-11-01
/// and 2026-12-01 refreshes with nothing in the logs.
/// </summary>
public static class PlaylistBatchPolicy
{
    /// <summary>
    /// SpotifyFromSearch playlists are music4dance's own, and every one should refresh, so any
    /// failure alerts. SongsFromSpotify imports about 800 other people's playlists, a few of which
    /// fail on any day, so only a run in which none of them worked alerts; a playlist Spotify
    /// answered 404 for didn't work either, though MissingPlaylistPolicy deals with it.
    /// </summary>
    public static bool ShouldAlert(PlayListType type, PlaylistBatchCounts counts) =>
        type == PlayListType.SpotifyFromSearch
            ? counts.Failed > 0 || counts.Skipped > 0
            : counts.Attempted > 0
                ? counts.Failed + counts.NotFound == counts.Attempted
                : counts.Skipped > 0;
}
