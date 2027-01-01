#nullable disable

using AutoMapper;

using m4d.Services;
using m4d.Services.ServiceHealth;

using m4dModels;
using m4dModels.Tests;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using System.Reflection;
using System.Security.Claims;

namespace m4d.Tests.APIControllers;

/// <summary>
/// GET api/song?filter= runs a visitor's filter without going through SongSearch.Search, so it has to
/// apply the same sign-in and premium rules itself (SongSearch.AccessProblem).
/// </summary>
[TestClass]
public class SongApiAccessTests
{
    private const string Bonus = "v2-Index-CHA-.-.-.-.-.-.-.-.-.-.-3";
    private const string TwoActivities = "v2-Index-.-.-.-.-+dwgray|a;+batch|a";
    private const string MyFavorites = "v2-Index-.-.-.-.-+me|l";
    private const string Votes = "v2-Index-.-.-.-.-+dwgray|d:CHA";
    private const string Plain = "v2-Index-CHA";

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    [TestMethod]
    [DataRow(Bonus, null, null, StatusCodes.Status403Forbidden)]
    [DataRow(Bonus, "tester", null, StatusCodes.Status403Forbidden)]
    [DataRow(TwoActivities, null, null, StatusCodes.Status403Forbidden)]
    [DataRow(TwoActivities, "tester", null, StatusCodes.Status403Forbidden)]
    [DataRow(MyFavorites, null, null, StatusCodes.Status401Unauthorized)]
    [DataRow(Votes, null, null, StatusCodes.Status401Unauthorized)]
    public async Task Get_WithoutAccess_IsRefusedBeforeSearching(
        string filter, string userName, string role, int expected)
    {
        var (controller, index) = await CreateController(userName, role);

        var result = await controller.Get(new Mock<IMapper>().Object, filter: filter);

        Assert.AreEqual(expected, ((ObjectResult)result).StatusCode);
        Assert.AreEqual(0, index.Invocations.Count(i => i.Method.Name == nameof(SongIndex.Search)));
    }

    [TestMethod]
    [DataRow(Plain, null, null)]
    [DataRow(MyFavorites, "tester", null)]
    [DataRow(Bonus, "tester", "premium")]
    [DataRow(Bonus, "tester", "trial")]
    [DataRow(Bonus, "tester", "siteAdmin")]
    [DataRow(TwoActivities, "tester", "premium")]
    public async Task Get_WithAccess_Searches(string filter, string userName, string role)
    {
        var (controller, index) = await CreateController(userName, role);

        var result = await controller.Get(new Mock<IMapper>().Object, filter: filter);

        // The stub index finds nothing
        Assert.AreEqual(StatusCodes.Status404NotFound, ((StatusCodeResult)result).StatusCode);
        Assert.AreEqual(1, index.Invocations.Count(i => i.Method.Name == nameof(SongIndex.Search)));
    }

    private static async Task<(m4d.APIControllers.SongController, Mock<SongIndex>)> CreateController(
        string userName, string role)
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers($"SongApi_{Guid.NewGuid():N}");
        var searchService = new Mock<ISearchServiceManager>();
        searchService
            .Setup(m => m.GetSongFilter(It.IsAny<string>()))
            .Returns<string>(s => SongFilter.Create(false, s));

        var controller = new m4d.APIControllers.SongController(
            dms.Context, dms.UserManager, searchService.Object, new Mock<IDanceStatsManager>().Object,
            new ConfigurationBuilder().Build(), NullLogger<m4d.APIControllers.SongController>.Instance,
            new ServiceHealthManager(NullLogger<ServiceHealthManager>.Instance));

        var index = new Mock<SongIndex>();
        index
            .Setup(m => m.Search(It.IsAny<SongFilter>(), It.IsAny<int?>(), It.IsAny<CruftFilter>(),
                It.IsAny<IndexCapabilities>()))
            .ReturnsAsync(new SearchResults("", 0, 0, 1, 25, [], null!));
        var database = typeof(m4d.APIControllers.DanceMusicApiController)
            .GetProperty("Database", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller);
        typeof(DanceMusicCoreService)
            .GetField("_songSearch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(database, index.Object);

        var claims = new List<Claim>();
        if (userName != null)
        {
            claims.Add(new Claim(ClaimTypes.Name, userName));
        }

        if (role != null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, userName == null ? null : "Test"))
            }
        };
        return (controller, index);
    }
}
