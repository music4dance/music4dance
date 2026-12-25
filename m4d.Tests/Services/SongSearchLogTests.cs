using m4d.Services;
using m4d.Tests.TestHelpers;
using m4dModels;
using m4dModels.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace m4d.Tests.Services;

/// <summary>
/// Integration tests for SongSearch.LogSearch using TestBackgroundTaskQueue.
///
/// Test infrastructure:
/// - DanceMusicTester creates the real in-memory database and UserManager.
/// - A lightweight DanceMusicService (same DB, mock SearchService) is provided to
///   the mocked SongIndex so that SongSearch can initialise its Filter property.
/// - BuildTaskServiceProvider registers the same in-memory database so
///   TestBackgroundTaskQueue.ExecuteAllAsync can resolve DanceMusicContext and
///   actually write/read Searches rows.
///
/// After Phase 1 (MostRecentPage column), add MostRecentPage assertions to the two
/// page-related tests that are marked with TODO comments.
/// </summary>
[TestClass]
public class SongSearchLogTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    // -------------------------------------------------------------------------
    // Infrastructure helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds a ServiceProvider containing a DanceMusicContext backed by the
    /// named in-memory database.  The task lambda inside LogSearch resolves
    /// DanceMusicContext from this scope factory when executed via ExecuteAllAsync.
    /// </summary>
    private static ServiceProvider BuildTaskServiceProvider(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContext<DanceMusicContext>(options =>
            options.UseInMemoryDatabase(dbName));
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Creates a SongSearch instance wired up for testing LogSearch:
    ///   - dms  : real DanceMusicService with real UserManager (same in-memory DB)
    ///   - mockSongIndex : returns a minimal DanceMusicService whose SearchService
    ///                     mock handles GetSongFilter so that the SongSearch
    ///                     constructor can initialise its Filter property.
    ///   - queue : TestBackgroundTaskQueue that captures the enqueued task.
    ///   - taskProvider : ServiceProvider sharing the same in-memory DB so that
    ///                    ExecuteAllAsync can actually persist Search rows.
    /// </summary>
    private static async Task<(SongSearch songSearch, TestBackgroundTaskQueue queue, ServiceProvider taskProvider)>
        CreateSongSearchAsync(string dbName, string userName, SongFilter filter, bool isCrawler = false)
    {
        // Real service: UserManager + in-memory database
        var dms = await DanceMusicTester.CreateServiceWithUsers(dbName);

        // Mock SearchService so SongSearch constructor can call GetSongFilter
        var mockSearchService = new Mock<ISearchServiceManager>();
        mockSearchService
            .Setup(m => m.GetSongFilter(It.IsAny<string>()))
            .Returns<string>(s => SongFilter.Create(false, s));

        // A second context instance pointing at the SAME in-memory database
        var sharedCtxOptions = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        // Minimal DanceMusicService for the SongIndex mock.
        // Only SearchService needs to work; DanceStatsManager methods are never
        // called during LogSearch so a default Moq mock is sufficient.
        var mockStats = new Mock<IDanceStatsManager>();
        var serviceForSongIndex = new DanceMusicService(
            new DanceMusicContext(sharedCtxOptions),
            dms.UserManager,
            mockSearchService.Object,
            mockStats.Object);

        // Mock SongIndex whose DanceMusicService property returns the above service
        var mockSongIndex = new Mock<SongIndex>();
        mockSongIndex.Setup(m => m.DanceMusicService).Returns(serviceForSongIndex);

        var queue = new TestBackgroundTaskQueue();
        var songSearch = new SongSearch(
            filter, userName, false, mockSongIndex.Object, dms.UserManager, queue, null,
            isCrawler: isCrawler);

        var taskProvider = BuildTaskServiceProvider(dbName);

        return (songSearch, queue, taskProvider);
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task LogSearch_FirstVisit_CreatesRow()
    {
        const string dbName = "SongSearchLogTests_FirstVisit";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");
        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter);

        await songSearch.LogSearch(filter);

        Assert.AreEqual(1, queue.Count, "One background task should be enqueued");

        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "One Search row should be created");
        Assert.AreEqual(1, searches[0].Count, "Count should be 1 on first visit");
    }

    [TestMethod]
    public async Task LogSearch_SecondVisit_IncrementsCount()
    {
        const string dbName = "SongSearchLogTests_SecondVisit";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");
        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter);

        // First visit
        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        // Second visit
        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "Still exactly one Search row");
        Assert.AreEqual(2, searches[0].Count, "Count should be 2 after second visit");
        Assert.IsNull(searches[0].MostRecentPage, "Page-1/no-page visit should leave MostRecentPage null");
    }

    [TestMethod]
    public async Task LogSearch_ActionCasedDifferently_IncrementsTheSameRow()
    {
        // URLs vary the action's case; it's one search, stored in the one spelling Normalize gives
        const string dbName = "SongSearchLogTests_ActionCase";
        var lower = SongFilter.Create(false, "v2-advanced-RMB-.-.-.-.-100-124");
        var upper = SongFilter.Create(false, "v2-Advanced-RMB-.-.-.-.-100-124");
        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "", lower);

        await songSearch.LogSearch(lower);
        await queue.ExecuteAllAsync(taskProvider);
        await songSearch.LogSearch(upper);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "One Search row for both spellings");
        Assert.AreEqual(2, searches[0].Count);
        Assert.AreEqual("v2-Advanced-RMB-.-.-.-.-100-124", searches[0].Query);
        CollectionAssert.AreEqual(m4dModels.Search.QueryKey(searches[0].Query), searches[0].QueryHash);
    }

    [TestMethod]
    public async Task LogSearch_TextCasedDifferently_IncrementsTheFirstSpellingsRow()
    {
        // The lookup ignores case (#504), as the collation it matched on before the hash did, so
        // the row keeps the spelling first logged
        const string dbName = "SongSearchLogTests_TextCase";
        var first = SongFilter.Create(false, "v2-Advanced-FXT-.-Marry You");
        var second = SongFilter.Create(false, "v2-Advanced-FXT-.-MARRY you");
        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "", first);

        await songSearch.LogSearch(first);
        await queue.ExecuteAllAsync(taskProvider);
        await songSearch.LogSearch(second);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "One Search row for both spellings");
        Assert.AreEqual(2, searches[0].Count);
        Assert.AreEqual("v2-Advanced-FXT-.-Marry You", searches[0].Query);
    }

    [TestMethod]
    public async Task LogSearch_PageOne_StoresSearchRow()
    {
        // Page 1 is logged and creates a row with MostRecentPage = null.
        const string dbName = "SongSearchLogTests_PageOne";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");
        filter.Page = 1;

        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter);

        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "Page-1 visit should create a Search row");
        Assert.AreEqual(1, searches[0].Count);
        Assert.IsNull(searches[0].MostRecentPage, "Page-1 visit should store null MostRecentPage");
    }

    [TestMethod]
    public async Task LogSearch_PageTwo_SetsMostRecentPage()
    {
        const string dbName = "SongSearchLogTests_PageTwo";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");

        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter);

        // First visit creates the row
        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        // Second visit on page 2 should store MostRecentPage = 2
        filter.Page = 2;
        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count);
        Assert.AreEqual(2, searches[0].Count);
        Assert.AreEqual(2, searches[0].MostRecentPage, "Page-2 visit should set MostRecentPage to 2");
    }

    [TestMethod]
    public async Task LogSearch_AnonymousUser_CreatesRowWithNullUserId()
    {
        // Documents current behaviour: anonymous searches are logged with
        // ApplicationUserId = null.  (Contrast with authenticated case above.)
        const string dbName = "SongSearchLogTests_Anonymous";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");
        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "", filter);

        await songSearch.LogSearch(filter);

        Assert.AreEqual(1, queue.Count, "Task should be enqueued for anonymous user");

        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "Anonymous search should create a row");
        Assert.IsNull(searches[0].ApplicationUserId, "Anonymous user should have null ApplicationUserId");
    }

    [TestMethod]
    public async Task LogSearch_CustomsearchAction_SkipsLogging()
    {
        const string dbName = "SongSearchLogTests_Customsearch";
        var filter = SongFilter.Create(false, null);
        filter.Action = "customsearch";

        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter);

        await songSearch.LogSearch(filter);

        Assert.AreEqual(0, queue.Count, "'customsearch' action must not enqueue any background task");
    }

    [TestMethod]
    public async Task LogSearch_Crawler_SkipsLogging()
    {
        // A search that would be logged for a visitor (see LogSearch_AnonymousUser_...) isn't
        // logged when the request came from a crawler (#504)
        const string dbName = "SongSearchLogTests_Crawler";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");

        var (songSearch, queue, _) =
            await CreateSongSearchAsync(dbName, "", filter, isCrawler: true);

        await songSearch.LogSearch(filter);

        Assert.AreEqual(0, queue.Count, "A crawler's search must not enqueue any background task");
    }

    [TestMethod]
    public async Task LogSearch_SignedInUserWithCrawlerAgent_StillLogs()
    {
        // The crawler lists can match a real browser (a Chrome build in CrawlerThrottle:AgentLimits,
        // say). Crawlers don't sign in, so a signed-in user's search is logged regardless
        const string dbName = "SongSearchLogTests_SignedInCrawlerAgent";
        var filter = SongFilter.Create(false, ".-CHA-.-.-.-.-120.0-124.0");

        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter, isCrawler: true);

        await songSearch.LogSearch(filter);

        Assert.AreEqual(1, queue.Count, "A signed-in user's search should be logged");

        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "The signed-in user's search should create a row");
        Assert.IsNotNull(searches[0].ApplicationUserId, "The row should belong to the user");
    }

    [TestMethod]
    public async Task LogSearch_FirstVisitPageTwo_SetsMostRecentPageOnInsert()
    {
        // Verifies that the very first visit to a search on page > 1 captures MostRecentPage
        // on insert, so Resume / Page N work without requiring a second visit.
        const string dbName = "SongSearchLogTests_FirstVisitPageTwo";
        var filter = SongFilter.Create(false, ".-WLZ-.-.-.-.-84.0-90.0");
        filter.Page = 3;

        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "dwgray", filter);

        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count, "First visit on page 3 should create a row");
        Assert.AreEqual(3, searches[0].MostRecentPage, "MostRecentPage should be set on insert for authenticated user");
    }

    [TestMethod]
    public async Task LogSearch_AnonymousFirstVisitPageTwo_LeavesMostRecentPageNull()
    {
        // Anonymous rows must never store MostRecentPage (it has no meaning without a user).
        const string dbName = "SongSearchLogTests_AnonFirstVisitPageTwo";
        var filter = SongFilter.Create(false, ".-WLZ-.-.-.-.-84.0-90.0");
        filter.Page = 3;

        var (songSearch, queue, taskProvider) =
            await CreateSongSearchAsync(dbName, "", filter);

        await songSearch.LogSearch(filter);
        await queue.ExecuteAllAsync(taskProvider);

        var verifyOpts = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase(dbName).Options;
        using var verifyCtx = new DanceMusicContext(verifyOpts);

        var searches = verifyCtx.Searches.ToList();
        Assert.AreEqual(1, searches.Count);
        Assert.IsNull(searches[0].MostRecentPage, "Anonymous rows should never store MostRecentPage");
    }
}
