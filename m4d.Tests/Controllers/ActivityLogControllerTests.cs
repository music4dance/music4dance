using m4d.Controllers;
using m4d.Tests.TestHelpers;
using m4d.ViewModels;

using m4dModels;
using m4dModels.Tests;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FeatureManagement;

using Moq;

namespace m4d.Tests.Controllers;

/// <summary>
/// Tests for ActivityLogController.Index filtering (by Action type and user name) and paging.
/// </summary>
[TestClass]
public class ActivityLogControllerTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    private static ActivityLogController CreateController(DanceMusicService dms, IMemoryCache cache)
    {
        return new ActivityLogController(
            dms.Context,
            dms.UserManager,
            new Mock<ISearchServiceManager>().Object,
            new Mock<IDanceStatsManager>().Object,
            new ConfigurationBuilder().Build(),
            new Mock<IFileProvider>().Object,
            new TestBackgroundTaskQueue(),
            new Mock<IFeatureManagerSnapshot>().Object,
            NullLogger<ActivityLogController>.Instance,
            serviceHealth: null,
            cache)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static async Task<DanceMusicService> Seed(string name)
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers(name);
        var dwgray = await dms.FindUser("dwgray");
        var charlie = await dms.FindUser("Charlie");

        dms.Context.ActivityLog.AddRange(
            new ActivityLog("Profile", dwgray, "p1") { Date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            new ActivityLog("Purchase", dwgray, "b1") { Date = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero) },
            new ActivityLog("Purchase", charlie, "b2") { Date = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero) },
            // Written the way OfferService does it: only the user id, no navigation property.
            new ActivityLog { Action = "CsvExport", ApplicationUserId = charlie.Id, Details = "c1", Date = new DateTimeOffset(2026, 1, 4, 0, 0, 0, TimeSpan.Zero) },
            new ActivityLog("Purchase", null, "anon") { Date = new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.Zero) });
        await dms.Context.SaveChangesAsync();
        return dms;
    }

    private static ActivityLogPageModel GetModel(IActionResult result)
    {
        var view = result as ViewResult;
        Assert.IsNotNull(view, "Index should return a view");
        var vue = view.Model as VueModel;
        Assert.IsNotNull(vue, "Index should render through Vue3");
        var model = vue.Model as ActivityLogPageModel;
        Assert.IsNotNull(model, "Vue model should be an ActivityLogPageModel");
        return model;
    }

    [TestMethod]
    public async Task Index_NoFilters_ReturnsAllNewestFirstWithActionTypes()
    {
        var dms = await Seed("ActivityLog_NoFilters");
        var controller = CreateController(dms, new MemoryCache(new MemoryCacheOptions()));

        var model = GetModel(controller.Index());

        Assert.AreEqual(5, model.TotalCount);
        Assert.AreEqual(1, model.TotalPages);
        CollectionAssert.AreEqual(
            new[] { "anon", "c1", "b2", "b1", "p1" },
            model.Entries.Select(e => e.Details).ToArray());
        CollectionAssert.AreEqual(
            new[] { "CsvExport", "Profile", "Purchase" }, model.ActionTypes);
        Assert.IsNull(model.ActionType);
        Assert.IsNull(model.UserName);
    }

    [TestMethod]
    public async Task Index_TypeFilter_ReturnsOnlyThatAction()
    {
        var dms = await Seed("ActivityLog_Type");
        var controller = CreateController(dms, new MemoryCache(new MemoryCacheOptions()));

        var model = GetModel(controller.Index(type: " Purchase "));

        Assert.AreEqual(3, model.TotalCount);
        Assert.AreEqual("Purchase", model.ActionType);
        Assert.IsTrue(model.Entries.All(e => e.Action == "Purchase"));
        // The dropdown still lists every action type, not just the filtered one
        Assert.AreEqual(3, model.ActionTypes.Count);
    }

    [TestMethod]
    public async Task Index_UserFilter_MatchesEntriesWrittenWithOnlyTheUserId()
    {
        var dms = await Seed("ActivityLog_User");
        var controller = CreateController(dms, new MemoryCache(new MemoryCacheOptions()));

        var model = GetModel(controller.Index(user: "Charlie"));

        Assert.AreEqual("Charlie", model.UserName);
        CollectionAssert.AreEqual(
            new[] { "c1", "b2" }, model.Entries.Select(e => e.Details).ToArray());
        Assert.IsTrue(model.Entries.All(e => e.UserName == "Charlie"));
    }

    [TestMethod]
    public async Task Index_TypeAndUserFilters_Combine()
    {
        var dms = await Seed("ActivityLog_Both");
        var controller = CreateController(dms, new MemoryCache(new MemoryCacheOptions()));

        var model = GetModel(controller.Index(type: "Purchase", user: "dwgray"));

        Assert.AreEqual(1, model.TotalCount);
        Assert.AreEqual("b1", model.Entries.Single().Details);
    }

    [TestMethod]
    public async Task Index_PageOutOfRange_ClampsToLastPage()
    {
        var dms = await Seed("ActivityLog_Clamp");
        var controller = CreateController(dms, new MemoryCache(new MemoryCacheOptions()));

        var high = GetModel(controller.Index(page: 40, user: "dwgray"));
        Assert.AreEqual(1, high.Page);
        Assert.AreEqual(2, high.Entries.Count);

        var low = GetModel(controller.Index(page: -3));
        Assert.AreEqual(1, low.Page);
    }

    [TestMethod]
    public async Task Index_NoMatches_ReturnsEmptyPageOne()
    {
        var dms = await Seed("ActivityLog_Empty");
        var controller = CreateController(dms, new MemoryCache(new MemoryCacheOptions()));

        var model = GetModel(controller.Index(page: 3, type: "Nothing"));

        Assert.AreEqual(0, model.TotalCount);
        Assert.AreEqual(0, model.TotalPages);
        Assert.AreEqual(1, model.Page);
        Assert.AreEqual(0, model.Entries.Count);
    }

    [TestMethod]
    public async Task Index_ActionTypes_AreCached()
    {
        var dms = await Seed("ActivityLog_Cache");
        var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = CreateController(dms, cache);

        _ = controller.Index();
        dms.Context.ActivityLog.Add(new ActivityLog("Brand New", null, "x"));
        await dms.Context.SaveChangesAsync();

        var model = GetModel(controller.Index());
        Assert.IsFalse(model.ActionTypes.Contains("Brand New"), "Action types should come from the cache");
        Assert.AreEqual(6, model.TotalCount, "Entries themselves are not cached");
    }
}
