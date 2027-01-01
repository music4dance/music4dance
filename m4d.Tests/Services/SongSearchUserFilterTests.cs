using Azure.Search.Documents;

using m4d.Services;
using m4d.Tests.TestHelpers;
using m4d.Utilities;
using m4dModels;
using m4dModels.Tests;

using Moq;

using System.Linq;

namespace m4d.Tests.Services;

/// <summary>
/// SongSearch.Search with user filters: who may run a predicate search, the premium limit on
/// activity clauses, and the dispatch between plain OData and FilteredSearchService.
/// See architecture/search/song-search-service.md.
/// </summary>
[TestClass]
public class SongSearchUserFilterTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    private static async IAsyncEnumerable<Song> AsAsyncEnumerable(IEnumerable<Song> songs)
    {
        foreach (var song in songs)
        {
            yield return song;
        }

        await Task.CompletedTask;
    }

    private static Mock<SongIndex> CreateIndex(DanceMusicService dms, IEnumerable<Song> songs)
    {
        var mockSearchService = new Mock<ISearchServiceManager>();
        mockSearchService
            .Setup(m => m.GetSongFilter(It.IsAny<string>()))
            .Returns<string>(s => SongFilter.Create(false, s));

        var serviceForSongIndex = new DanceMusicService(
            dms.Context, dms.UserManager, mockSearchService.Object, new Mock<IDanceStatsManager>().Object);

        var index = new Mock<SongIndex>();
        index.Setup(m => m.DanceMusicService).Returns(serviceForSongIndex);
        index.Setup(m => m.AppliesODataFilters).Returns(true);

        var songList = songs.ToList();
        index
            .Setup(m => m.StreamAll(It.IsAny<string>(), It.IsAny<SearchOptions>(), It.IsAny<CruftFilter>()))
            .Returns<string, SearchOptions, CruftFilter>((_, _, _) => AsAsyncEnumerable(songList));
        index
            .Setup(m => m.LoadSongsInOrder(It.IsAny<IReadOnlyList<Guid>>()))
            .Returns<IReadOnlyList<Guid>>(ids => Task.FromResult<IReadOnlyList<Song>>(
                [.. ids.Select(id => songList.First(s => s.SongId == id))]));
        index
            .Setup(m => m.Search(It.IsAny<SongFilter>(), It.IsAny<int?>(), It.IsAny<CruftFilter>(),
                It.IsAny<IndexCapabilities>()))
            .ReturnsAsync(new SearchResults("", 0, 0, 1, 25, [], null!));
        return index;
    }

    private static SongSearch CreateSearch(DanceMusicService dms, Mock<SongIndex> index, SongFilter filter,
        string userName, bool isPremium = true, IndexCapabilities read = null!) =>
        new(filter, userName, isPremium, index.Object, dms.UserManager, new TestBackgroundTaskQueue(), null!,
            read: read);

    private static SongFilter Filter(string user, string dances = null!)
    {
        var filter = SongFilter.Create(false, "");
        filter.Action = "Index";
        filter.Dances = dances;
        filter.User = user;
        return filter;
    }

    [TestMethod]
    public async Task LegacyVoteSearch_WithDances_FindsWhatItAlwaysFound()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_Legacy");
        var up = await Song.Create(
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Foxtrot Up\tArtist=Test\tTempo=120.0\tTag+=Slow Foxtrot:Dance\tDanceRating=SFT+1", dms);
        var other = await Song.Create(
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Cha Cha Up\tArtist=Test\tTempo=120.0\tTag+=Cha Cha:Dance\tDanceRating=CHA+1", dms);
        var index = CreateIndex(dms, [up, other]);

        var results = await CreateSearch(dms, index, Filter("+me|d", "FXT"), "dwgray").Search();

        Assert.AreEqual(1, results.TotalCount);
        Assert.AreEqual("Foxtrot Up", results.Songs.Single().Title);
    }

    [TestMethod]
    public async Task VoteClauseWithItsOwnDances_CombinesWithOtherDances()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_OwnDances");
        var salsa = await Song.Create(
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Salsa Up\tArtist=Test\tTempo=180.0\tTag+=Salsa:Dance\tDanceRating=SLS+1", dms);
        var rumba = await Song.Create(
            ".Create=\tUser=dwgray\tTime=00/00/0000 0:00:00 PM\tTitle=Rumba Up\tArtist=Test\tTempo=100.0\tTag+=Rumba:Dance\tDanceRating=RMB+1", dms);
        var index = CreateIndex(dms, [salsa, rumba]);

        var results = await CreateSearch(dms, index, Filter("+dwgray|d:SLS"), "dwgray").Search();

        Assert.AreEqual("Salsa Up", results.Songs.Single().Title);
    }

    [TestMethod]
    public async Task PredicateSearch_Anonymous_RedirectsToLogin()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_Anon");
        var index = CreateIndex(dms, []);

        var ex = await Assert.ThrowsExactlyAsync<RedirectException>(
            () => CreateSearch(dms, index, Filter("+dwgray|d", "SLS"), null!).Search());

        Assert.AreEqual("Login", ex.View);
    }

    [TestMethod]
    public async Task PlainODataSearch_Anonymous_IsAllowed()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_AnonOData");
        var index = CreateIndex(dms, []);

        _ = await CreateSearch(dms, index, Filter("+dwgray|a"), null!).Search();

        index.Verify(m => m.Search(It.IsAny<SongFilter>(), It.IsAny<int?>(), It.IsAny<CruftFilter>(),
            It.IsAny<IndexCapabilities>()), Times.Once);
    }

    [TestMethod]
    public async Task VoteSearch_WithUserVotes_IsPlainOData()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_UserVotes");
        var index = CreateIndex(dms, []);

        _ = await CreateSearch(dms, index, Filter("+dwgray|d:SLS"), null!,
            read: new IndexCapabilities(UserVotes: true)).Search();

        index.Verify(m => m.Search(It.IsAny<SongFilter>(), It.IsAny<int?>(), It.IsAny<CruftFilter>(),
            It.Is<IndexCapabilities>(r => r.UserVotes)), Times.Once);
        index.Verify(m => m.StreamAll(It.IsAny<string>(), It.IsAny<SearchOptions>(), It.IsAny<CruftFilter>()),
            Times.Never);
    }

    [TestMethod]
    public async Task SecondActivityClause_RequiresPremium()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_Premium");
        var index = CreateIndex(dms, []);

        var ex = await Assert.ThrowsExactlyAsync<RedirectException>(
            () => CreateSearch(dms, index, Filter("+alice|a;+bob|a"), "dwgray", isPremium: false).Search());
        Assert.AreEqual("RequiresPremium", ex.View);
        StringAssert.Contains(((PremiumRedirect)ex.Model).Reason, "more than one user activity");

        // List clauses aren't limited
        _ = await CreateSearch(dms, index, Filter("-me|h;-me|l;+bob|a"), "dwgray", isPremium: false).Search();
    }

    [TestMethod]
    public async Task BonusContent_RequiresPremium()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("SongSearchUserFilter_Bonus");
        var index = CreateIndex(dms, []);
        var filter = Filter(null!, "CHA");
        filter.Level = 1;

        var ex = await Assert.ThrowsExactlyAsync<RedirectException>(
            () => CreateSearch(dms, index, filter, "dwgray", isPremium: false).Search());

        Assert.AreEqual("RequiresPremium", ex.View);
        StringAssert.Contains(((PremiumRedirect)ex.Model).Reason, "Bonus content");

        _ = await CreateSearch(dms, index, filter, "dwgray").Search();
    }

    [TestMethod]
    public void FlatteningAPredicateFilter_WithoutApplyingIt_ThrowsInDebug()
    {
        var filter = Filter("+dwgray|d:SLS");
        var index = new Mock<SongIndex> { CallBase = true };

        // The check throws only in a Debug build; a Release build (as CI runs) just traces it.
#if DEBUG
        _ = Assert.ThrowsExactly<InvalidOperationException>(() => index.Object.AzureParmsFromFilter(filter));
#else
        Assert.IsNotNull(index.Object.AzureParmsFromFilter(filter));
#endif
        Assert.IsNotNull(index.Object.AzureParmsFromFilter(filter, appliesPredicate: true));
    }
}
