namespace m4dModels;

/// <summary>
/// What updating one playlist came to: the line for the batch status, and whether the playlist
/// failed to update. A SongsFromSpotify playlist with no new tracks isn't a failure; a
/// SpotifyFromSearch playlist that wasn't rewritten is, since it keeps its old tracks.
/// </summary>
public record PlaylistUpdateResult(string Message, bool Failed)
{
    public static PlaylistUpdateResult Success(string message) => new(message, false);
    public static PlaylistUpdateResult Failure(string message) => new(message, true);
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
    /// failure (or a playlist skipped because its owner has no account) alerts. SongsFromSpotify
    /// imports about 800 other people's playlists, a few of which fail on any day, so only a run
    /// in which none of them worked alerts. Playlists Spotify answered 404 for aren't counted:
    /// MissingPlaylistPolicy handles those.
    /// </summary>
    public static bool ShouldAlert(PlayListType type, int attempted, int failed, int skipped) =>
        type == PlayListType.SpotifyFromSearch
            ? failed > 0 || skipped > 0
            : (attempted > 0 && failed == attempted) || (attempted == 0 && skipped > 0);
}
