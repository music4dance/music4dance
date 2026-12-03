namespace m4dModels.Tests;

[TestClass]
public class PlaylistBatchPolicyTests
{
    [TestMethod]
    [DataRow(66, 0, 0, false)]
    [DataRow(66, 1, 0, true)] // one of our own playlists kept its old tracks
    [DataRow(66, 66, 0, true)]
    [DataRow(65, 0, 1, true)] // skipped: its owner has no email
    [DataRow(0, 0, 0, false)] // nothing selected (e.g. no seasonal rows)
    public void SpotifyFromSearchAlertsOnAnyFailure(int attempted, int failed, int skipped, bool expected)
    {
        Assert.AreEqual(expected,
            PlaylistBatchPolicy.ShouldAlert(PlayListType.SpotifyFromSearch, attempted, failed, skipped));
    }

    [TestMethod]
    [DataRow(800, 0, 0, false)]
    [DataRow(800, 12, 3, false)] // other people's playlists: a few fail on any day
    [DataRow(800, 799, 0, false)]
    [DataRow(800, 800, 0, true)] // nothing worked
    [DataRow(0, 0, 5, true)] // nothing could even be attempted
    [DataRow(0, 0, 0, false)]
    public void SongsFromSpotifyAlertsOnlyWhenNothingWorked(int attempted, int failed, int skipped, bool expected)
    {
        Assert.AreEqual(expected,
            PlaylistBatchPolicy.ShouldAlert(PlayListType.SongsFromSpotify, attempted, failed, skipped));
    }

    [TestMethod]
    public void ResultFactoriesSetFailed()
    {
        Assert.IsFalse(PlaylistUpdateResult.Success("ok").Failed);
        Assert.IsTrue(PlaylistUpdateResult.Failure("no").Failed);
        Assert.AreEqual("no", PlaylistUpdateResult.Failure("no").Message);
    }
}
