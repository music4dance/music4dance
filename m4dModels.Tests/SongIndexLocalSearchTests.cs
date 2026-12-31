namespace m4dModels.Tests;

// Exercises SongIndexLocal.Search(SongFilter, ...) - the Option A structured-query evaluation
// added for the sandbox's song-list/browse UI
// (architecture/dev-testing/contributor-test-environments.md, L1f). Calls the override directly
// rather than going through SongSearch, since SongSearch needs a working ISearchServiceManager that
// DanceMusicTester.CreateService doesn't wire up.
[TestClass]
public class SongIndexLocalSearchTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    private static async Task<TestSongIndex> CreateEnv(string name)
    {
        var dms = await DanceMusicTester.CreateService(name, useTestSongIndex: true);
        return (TestSongIndex)dms.SongIndex;
    }

    private static async Task<Song> CreateSong(TestSongIndex index, string raw)
    {
        var song = await Song.Create(raw, index.DanceMusicService);
        await index.SaveSong(song);
        return song;
    }

    [TestMethod]
    public async Task Search_NewerFilterVersion_ThrowsAsTheRealIndexDoes()
    {
        var index = await CreateEnv("SILSearch_NewerVersion");

        await Assert.ThrowsExactlyAsync<NewerFilterVersionException>(
            () => index.Search(SongFilter.Create(false, "v3-Index-.-.-.-dance:CHA"), 25, CruftFilter.AllCruft));
    }

    [TestMethod]
    public async Task Search_DanceFilter_ExcludesSongsWithoutThatDance()
    {
        var index = await CreateEnv("SILSearch_DanceFilter");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Cha Song\tArtist=A\tTempo=120.0\tTag+=Cha Cha:Dance\tDanceRating=CHA+1");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Rumba Song\tArtist=A\tTempo=100.0\tTag+=Rumba:Dance\tDanceRating=RMB+1");

        var filter = SongFilter.Create(false, "");
        filter.Dances = "CHA";

        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual(1, results.Songs.Count());
        Assert.AreEqual("Cha Song", results.Songs.First().Title);
    }

    [TestMethod]
    public async Task Search_TempoRange_ExcludesSongsOutsideRange()
    {
        var index = await CreateEnv("SILSearch_TempoRange");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Slow Song\tArtist=A\tTempo=80.0\tTag+=Rumba:Dance\tDanceRating=RMB+1");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Fast Song\tArtist=A\tTempo=200.0\tTag+=Rumba:Dance\tDanceRating=RMB+1");

        var filter = SongFilter.Create(false, "");
        filter.TempoMin = 150;

        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual(1, results.Songs.Count());
        Assert.AreEqual("Fast Song", results.Songs.First().Title);
    }

    [TestMethod]
    public async Task Search_Keyword_MatchesTitleSubstringCaseInsensitively()
    {
        var index = await CreateEnv("SILSearch_Keyword");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Blue Moon\tArtist=A\tTempo=100.0");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Red Sun\tArtist=A\tTempo=100.0");

        var filter = SongFilter.Create(false, "");
        filter.SearchString = "blue";

        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual(1, results.Songs.Count());
        Assert.AreEqual("Blue Moon", results.Songs.First().Title);
    }

    [TestMethod]
    public async Task Search_TagFilter_MatchesSongLevelGenreTag()
    {
        var index = await CreateEnv("SILSearch_TagFilter");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Rock Song\tArtist=A\tTempo=100.0\tTag+=Rock:Music");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Jazz Song\tArtist=A\tTempo=100.0\tTag+=Jazz:Music");

        var filter = SongFilter.Create(false, "");
        filter.Tags = "Rock:Music";

        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual(1, results.Songs.Count());
        Assert.AreEqual("Rock Song", results.Songs.First().Title);
    }

    [TestMethod]
    public async Task Search_SortByTitleDescending_OrdersZToA()
    {
        var index = await CreateEnv("SILSearch_SortTitle");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Alpha\tArtist=A\tTempo=100.0");
        await CreateSong(index,
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Beta\tArtist=A\tTempo=100.0");

        var filter = SongFilter.Create(false, "");
        filter.SortOrder = "Title_desc";

        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        var titles = results.Songs.Select(s => s.Title).ToList();
        CollectionAssert.AreEqual(new[] { "Beta", "Alpha" }, titles);
    }

    [TestMethod]
    public async Task Search_Paging_ReturnsRequestedPageAndTotalCount()
    {
        var index = await CreateEnv("SILSearch_Paging");
        for (var i = 0; i < 5; i++)
        {
            await CreateSong(index,
                $".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Song {i:00}\tArtist=A\tTempo=100.0");
        }

        var filter = SongFilter.Create(false, "");
        filter.SortOrder = "Title";
        filter.Page = 2;

        var results = await index.Search(filter, 2, CruftFilter.AllCruft);

        Assert.AreEqual(5, results.TotalCount, "Total count should reflect all matches, not just the page");
        Assert.AreEqual(2, results.Songs.Count());
        Assert.AreEqual("Song 02", results.Songs.First().Title, "Page 2 with size 2 should start at the 3rd song");
    }

    private const string Head = ".Create=\tUser=dwgray\tTime=01/01/2020 10:00:00 AM";

    [TestMethod]
    public async Task Search_DanceTag_MatchesOnlyThatDancesOwnTags()
    {
        var index = await CreateEnv("SILSearch_DanceTag");
        await CreateSong(index,
            $"{Head}\tTitle=Cha Tagged\tArtist=A\tTag+=Cha Cha:Dance|Rumba:Dance\tDanceRating=CHA+1\tDanceRating=RMB+1\tTag+:CHA=International:Style");
        await CreateSong(index,
            $"{Head}\tTitle=Rumba Tagged\tArtist=A\tTag+=Cha Cha:Dance|Rumba:Dance\tDanceRating=CHA+1\tDanceRating=RMB+1\tTag+:RMB=International:Style");

        var filter = SongFilter.Create(false, "");
        filter.Dances = "CHA|+International:Style";
        var included = await index.Search(filter, 25, CruftFilter.AllCruft);

        filter = SongFilter.Create(false, "");
        filter.Dances = "CHA|-International:Style";
        var excluded = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual("Cha Tagged", included.Songs.Single().Title);
        Assert.AreEqual("Rumba Tagged", excluded.Songs.Single().Title);
    }

    [TestMethod]
    [DataRow("S", "Both,Spotify")]
    [DataRow("IS", "Both,ITunes,Spotify")]
    [DataRow("NI", "Neither,Spotify")]
    [DataRow("SNI", "Spotify")]
    public async Task Search_Purchase_IncludesAndExcludesServices(string purchase, string expected)
    {
        var index = await CreateEnv($"SILSearch_Purchase_{purchase}");
        await CreateSong(index, $"{Head}\tTitle=Spotify\tArtist=A\tAlbum:00=X\tPurchase:00:SS=s1");
        await CreateSong(index, $"{Head}\tTitle=ITunes\tArtist=A\tAlbum:00=X\tPurchase:00:IS=i1");
        await CreateSong(index, $"{Head}\tTitle=Both\tArtist=A\tAlbum:00=X\tPurchase:00:SS=s2\tPurchase:00:IS=i2");
        await CreateSong(index, $"{Head}\tTitle=Neither\tArtist=A");

        var filter = SongFilter.Create(false, "");
        filter.Purchase = purchase;
        filter.SortOrder = "Title";
        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual(expected, string.Join(",", results.Songs.Select(s => s.Title)));
    }

    [TestMethod]
    public async Task Search_TempoSort_DropsSongsWithNoTempo()
    {
        var index = await CreateEnv("SILSearch_TempoSort");
        await CreateSong(index, $"{Head}\tTitle=Fast\tArtist=A\tTempo=200.0");
        await CreateSong(index, $"{Head}\tTitle=Unknown\tArtist=A");
        await CreateSong(index, $"{Head}\tTitle=Slow\tArtist=A\tTempo=80.0");

        var filter = SongFilter.Create(false, "");
        filter.SortOrder = "Tempo";
        var results = await index.Search(filter, 25, CruftFilter.AllCruft);

        Assert.AreEqual("Slow,Fast", string.Join(",", results.Songs.Select(s => s.Title)));
    }

    // The album page trims each song it's given down to the one album
    [TestMethod]
    public async Task FindAlbum_ReturnsCopiesOfTheSongsOnTheAlbum()
    {
        var index = await CreateEnv("SILSearch_FindAlbum");
        var song = await CreateSong(index,
            $"{Head}\tTitle=Track\tArtist=A\tAlbum:00=Greatest Hits\tAlbum:01=Live");
        await CreateSong(index, $"{Head}\tTitle=Other\tArtist=A\tAlbum:00=Studio");

        var found = (await index.FindAlbum("greatest hits", CruftFilter.AllCruft)).Single();
        Assert.AreEqual(song.SongId, found.SongId);

        found.Albums = [found.Albums[0]];
        Assert.AreEqual(2, (await index.FindSong(song.SongId)).Albums.Count);
    }

    [TestMethod]
    public async Task SongsFromTitleArtist_PutsTheSongMatchingMostWordsFirst()
    {
        var index = await CreateEnv("SILSearch_TitleArtist");
        await CreateSong(index, $"{Head}\tTitle=Blue Sky\tArtist=Someone");
        await CreateSong(index, $"{Head}\tTitle=Blue Moon\tArtist=Billie Holiday");
        await CreateSong(index, $"{Head}\tTitle=Unrelated\tArtist=Nobody");

        var songs = await index.SongsFromTitleArtist("Blue Moon", "Billie Holiday");

        Assert.AreEqual("Blue Moon,Blue Sky", string.Join(",", songs.Select(s => s.Title)));
    }

    [TestMethod]
    public async Task AzureSuggestions_CoversTitlesArtistsAndAlbumsOnce()
    {
        var index = await CreateEnv("SILSearch_Suggestions");
        const string visible = "\tPurchase:00:SS=s1\tTag+=Rumba:Dance\tDanceRating=RMB+1";
        await CreateSong(index, $"{Head}\tTitle=Blue Moon\tArtist=Blue Band\tAlbum:00=Kind of Blue{visible}");
        await CreateSong(index, $"{Head}\tTitle=Red Sun\tArtist=Blue Band\tAlbum:00=Red{visible}");

        var list = await index.AzureSuggestions("blue");

        CollectionAssert.AreEquivalent(
            new[] { "Blue Moon", "Blue Band", "Kind of Blue" },
            list.Suggestions.Select(s => s.Value).ToArray());
    }
}
