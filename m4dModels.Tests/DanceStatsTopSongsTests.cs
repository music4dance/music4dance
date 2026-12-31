namespace m4dModels.Tests;

// The top songs a dance page lists (DanceStats.SongIds) are resolved from the stats song cache,
// which can lose a song before the stats are rebuilt
[TestClass]
public class DanceStatsTopSongsTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        // DanceStats looks its dance up in the library
        _ = await DanceMusicTester.LoadDances();
    }

    private static async Task<(DanceMusicService Dms, List<Song> Songs)> CreateSongs(string name)
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers(name);
        var songs = new List<Song>();
        foreach (var title in new[] { "First", "Second", "Third" })
        {
            songs.Add(await Song.Create(
                $".Create=\tUser=dwgray\tTitle={title}\tTempo=180.0\tDanceRating=SLS+1", dms));
        }
        return (dms, songs);
    }

    private static string[] Titles(DanceStats dance) => [.. dance.TopSongs.Select(s => s.Title)];

    [TestMethod]
    public async Task RefreshTopSongs_SkipsADeletedSong()
    {
        var (dms, songs) = await CreateSongs("TopSongsDeleted");
        var dance = new DanceStats { DanceId = "SLS" };
        dance.SetTopSongs(songs);
        var stats = new DanceStatsInstance([dance], [], null, songs);

        // What SongIndex.DeleteSong does: the emptied song goes to the cache, which drops it
        var deleted = songs[1];
        deleted.Delete(await dms.FindUser("dwgray"));
        Assert.IsTrue(deleted.IsNull);
        stats.UpdateSong(deleted);

        dance.RefreshTopSongs(stats);

        CollectionAssert.AreEqual(new[] { "First", "Third" }, Titles(dance));
    }

    [TestMethod]
    public async Task RefreshTopSongs_IsEmptyWhenTheCacheHasNoneOfTheSongs()
    {
        var (_, songs) = await CreateSongs("TopSongsEmptyCache");
        var dance = new DanceStats { DanceId = "SLS" };
        dance.SetTopSongs(songs);

        dance.RefreshTopSongs(new DanceStatsInstance([dance], [], null));

        Assert.IsEmpty(Titles(dance));
    }

    [TestMethod]
    public async Task RestoreTopSongs_SkipsASongMissingFromTheCache()
    {
        var (_, songs) = await CreateSongs("TopSongsRestore");
        var dance = new DanceStats { DanceId = "SLS" };
        dance.SetTopSongs(songs);
        var cache = new SongCache();
        cache.AddSongs([songs[0], songs[2]]);

        dance.RestoreTopSongs(cache);

        CollectionAssert.AreEqual(new[] { "First", "Third" }, Titles(dance));
    }
}
