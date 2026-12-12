using m4d.Controllers;

using m4dModels;
using m4dModels.Tests;

namespace m4d.Tests.Controllers;

/// <summary>
/// The daily SongsFromSpotify batch records the tracks that make no song (no title or no
/// artist) as seen; otherwise every run finds them "new" again and counts the playlist as
/// updated.
/// </summary>
[TestClass]
public class PlayListUnusableTracksTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    [TestMethod]
    public async Task UnusableTrackIds_ReturnsTheTracksThatMadeNoSong()
    {
        var dms = await DanceMusicTester.CreateService("PlayList_UnusableTracks");
        await DanceMusicTester.AddUser(dms, "dwgray", false);
        var good = new ServiceTrack
        {
            Service = ServiceType.Spotify, TrackId = "sp1", CollectionId = "al1",
            Name = "Good Song", Artist = "The Artist", Album = "The Album",
        };
        // As SongsFromTracks makes it
        var song = await Song.CreateFromTrack(await dms.FindUser("dwgray"), good, null, null, "pl1", dms);
        List<ServiceTrack> tracks =
        [
            good,
            new() { Service = ServiceType.Spotify, TrackId = "sp2", Name = "", Artist = "The Artist" },
            new() { Service = ServiceType.Spotify, TrackId = "sp3", Name = "No Artist", Artist = "" },
            new() { Service = ServiceType.Spotify, TrackId = "sp2", Name = "", Artist = "The Artist" },
            new() { Service = ServiceType.Spotify, TrackId = null, Name = "Local File" },
        ];

        var unusable = PlayListController.UnusableTrackIds(tracks, [song]);

        CollectionAssert.AreEqual(new[] { "sp2", "sp3" }, unusable);
    }

    [TestMethod]
    public void UnusableTrackIds_NoSongs_ReturnsEveryTrackId()
    {
        List<ServiceTrack> tracks =
        [
            new() { Service = ServiceType.Spotify, TrackId = "sp4", Name = "" },
        ];

        CollectionAssert.AreEqual(new[] { "sp4" }, PlayListController.UnusableTrackIds(tracks, []));
    }
}
