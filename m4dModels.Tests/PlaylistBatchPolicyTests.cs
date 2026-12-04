namespace m4dModels.Tests;

[TestClass]
public class PlaylistBatchPolicyTests
{
    [TestMethod]
    [DataRow(66, 0, 0, 0, false)]
    [DataRow(60, 6, 0, 0, false)] // seasonal playlists with no seasonal songs are left as is
    [DataRow(65, 0, 1, 0, true)] // one of our own playlists kept its old tracks
    [DataRow(0, 0, 66, 0, true)]
    [DataRow(0, 0, 0, 0, false)] // nothing selected (e.g. no seasonal rows)
    public void SpotifyFromSearchAlertsOnAnyFailure(
        int updated, int unchanged, int failed, int skipped, bool expected)
    {
        var counts = new PlaylistBatchCounts(updated, unchanged, 0, failed, skipped);
        Assert.AreEqual(expected, PlaylistBatchPolicy.ShouldAlert(PlayListType.SpotifyFromSearch, counts));
    }

    [TestMethod]
    [DataRow(800, 0, 0, 0, 0, false)]
    [DataRow(750, 35, 10, 12, 3, false)] // other people's playlists: a few fail on any day
    [DataRow(1, 0, 0, 799, 0, false)]
    [DataRow(0, 0, 0, 800, 0, true)] // nothing worked
    [DataRow(0, 0, 5, 795, 0, true)] // a Spotify outage with a few 404s mixed in still alerts
    [DataRow(0, 1, 5, 794, 0, false)] // one playlist read fine, so Spotify is up
    [DataRow(0, 0, 0, 0, 5, true)] // nothing could even be attempted
    [DataRow(0, 0, 0, 0, 0, false)]
    public void SongsFromSpotifyAlertsOnlyWhenNothingWorked(
        int updated, int unchanged, int notFound, int failed, int skipped, bool expected)
    {
        var counts = new PlaylistBatchCounts(updated, unchanged, notFound, failed, skipped);
        Assert.AreEqual(expected, PlaylistBatchPolicy.ShouldAlert(PlayListType.SongsFromSpotify, counts));
    }

    [TestMethod]
    public void CountsTallyEachOutcome()
    {
        var counts = PlaylistBatchCounts.From(
        [
            PlaylistUpdateResult.Updated("a"),
            PlaylistUpdateResult.Updated("b"),
            PlaylistUpdateResult.Unchanged("c"),
            PlaylistUpdateResult.NotFound("d"),
            PlaylistUpdateResult.Failure("e"),
            PlaylistUpdateResult.SearchUnavailable("f")
        ], skipped: 1);

        Assert.AreEqual(new PlaylistBatchCounts(2, 1, 1, 2, 1), counts);
        Assert.AreEqual(6, counts.Attempted);
        Assert.AreEqual(
            "2 of 6 updated, 1 unchanged, 1 not found, 2 failed, 1 skipped (owner not found)", counts.Summary);
    }

    [TestMethod]
    public void OnlyFailedAndSearchUnavailableAreFailures()
    {
        Assert.IsFalse(PlaylistUpdateResult.Updated("ok").Failed);
        Assert.IsFalse(PlaylistUpdateResult.Unchanged("ok").Failed);
        Assert.IsFalse(PlaylistUpdateResult.NotFound("gone").Failed);
        Assert.IsTrue(PlaylistUpdateResult.Failure("no").Failed);
        Assert.IsTrue(PlaylistUpdateResult.SearchUnavailable("down").Failed);
        Assert.AreEqual("no", PlaylistUpdateResult.Failure("no").Message);
    }
}
