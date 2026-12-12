using System.Security.Principal;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using m4d.Utilities;
using m4dModels;

namespace m4d.Tests.Utilities;

/// <summary>
/// MusicServiceManager.LookupPlaylist against SpotifyFixtureHandler's one-track playlist. The
/// daily SongsFromSpotify batch passes the playlist's known track ids as oldTrackList; a playlist
/// with no new tracks must come back empty, not null, or the batch counts it as a failure.
/// </summary>
[TestClass]
public class LookupPlaylistTests
{
    private const string PlaylistUrl = "https://open.spotify.com/playlist/" + SpotifyFixtureHandler.PlaylistId;

    private static MusicService Spotify => MusicService.GetService(ServiceType.Spotify);

    private static MusicServiceManager Manager() =>
        new FixtureManager
        {
            Http = new HttpClient(new SpotifyFixtureHandler()),
            TrackCache = new(),
        };

    private sealed class FixtureManager : MusicServiceManager
    {
        public FixtureManager() : base(new Mock<IConfiguration>().Object)
        {
        }

        protected override Task<string> ServiceAuthorization(MusicService service, IPrincipal principal) =>
            Task.FromResult("Bearer fixture-token");
    }

    [TestMethod]
    public async Task LookupPlaylist_NoOldTracks_ReturnsAllTracks()
    {
        var playlist = await Manager().LookupPlaylist(Spotify, PlaylistUrl);

        Assert.IsNotNull(playlist);
        Assert.AreEqual("Fixture Playlist", playlist.Name);
        Assert.HasCount(1, playlist.Tracks);
        Assert.AreEqual(SpotifyFixtureHandler.TrackId, playlist.Tracks[0].TrackId);
    }

    [TestMethod]
    public async Task LookupPlaylist_EveryTrackAlreadyKnown_ReturnsPlaylistWithNoTracks()
    {
        var playlist = await Manager().LookupPlaylist(
            Spotify, PlaylistUrl, [SpotifyFixtureHandler.TrackId]);

        Assert.IsNotNull(playlist, "No new tracks is not a failure to load the playlist");
        Assert.AreEqual("Fixture Playlist", playlist.Name);
        Assert.IsEmpty(playlist.Tracks);
        Assert.AreEqual(1, playlist.TotalCount);
    }

    [TestMethod]
    public async Task LookupPlaylist_SomeTracksNew_ReturnsOnlyTheNewOnes()
    {
        var playlist = await Manager().LookupPlaylist(
            Spotify, PlaylistUrl, ["someOtherTrackId000000"]);

        Assert.IsNotNull(playlist);
        Assert.HasCount(1, playlist.Tracks);
    }

    [TestMethod]
    public async Task LookupPlaylist_TotalCountsRepeatsAndLocalFiles_ReturnsPlaylistWithNoTracks()
    {
        // Production 2026-12-11: the same 58 playlists "failed" every day. One reported 88 items
        // against 85 known ids; every item came back, but some never become tracks
        var playlist = await Manager().LookupPlaylist(
            Spotify, "https://open.spotify.com/playlist/" + SpotifyFixtureHandler.RepeatsAndLocalFilePlaylistId,
            [SpotifyFixtureHandler.TrackId]);

        Assert.IsNotNull(playlist, "Every item came back, so this is nothing new, not a failure");
        Assert.IsEmpty(playlist.Tracks);
        Assert.AreEqual(3, playlist.TotalCount);
    }

    [TestMethod]
    public async Task LookupPlaylist_OnlyLocalFiles_ForAViewer_ReturnsNull()
    {
        // A viewer (no oldTrackList) gets "doesn't exist or is empty" for a playlist with no
        // tracks they can use, as before
        var playlist = await Manager().LookupPlaylist(
            Spotify, "https://open.spotify.com/playlist/" + SpotifyFixtureHandler.LocalFileOnlyPlaylistId);

        Assert.IsNull(playlist);
    }

    [TestMethod]
    public async Task LookupPlaylist_OnlyLocalFiles_ForTheBatch_ReturnsPlaylistWithNoTracks()
    {
        var playlist = await Manager().LookupPlaylist(
            Spotify, "https://open.spotify.com/playlist/" + SpotifyFixtureHandler.LocalFileOnlyPlaylistId, []);

        Assert.IsNotNull(playlist);
        Assert.IsEmpty(playlist.Tracks);
    }

    [TestMethod]
    public async Task LookupPlaylist_NoItemsButMoreTracksThanKnown_ReturnsNull()
    {
        // The playlist says it has 3 tracks, the caller knows 1, and no items came back: that's a
        // failure to read the playlist, not "nothing new"
        var playlist = await Manager().LookupPlaylist(
            Spotify, "https://open.spotify.com/playlist/" + SpotifyFixtureHandler.ItemlessPlaylistId,
            [SpotifyFixtureHandler.TrackId]);

        Assert.IsNull(playlist);
    }
}
