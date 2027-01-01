#nullable disable

using AutoMapper;

using m4d.Controllers;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Tests.TestHelpers;
using m4d.Utilities;
using m4d.ViewModels;

using m4dModels;
using m4dModels.Tests;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FeatureManagement;
using Microsoft.Net.Http.Headers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Principal;

namespace m4d.Tests.Controllers;

[TestClass]
public class SongControllerTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    [TestMethod]
    [DataRow("4PGMLc2lfy6hsdmyj2rm2x", true)]
    [DataRow("37i9dQZF1DXcBWIGoYBM5M", true)]
    [DataRow("4PGMLc2lfy6hsdmyj2rm2x' UNION ALL SELECT 'x'-- y", false)]
    [DataRow("4PGMLc2lfy6hsdmyj2rm2x UNION ALL SELECT NULL", false)]
    [DataRow("../me/playlists", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void IsSpotifyId_AcceptsOnlyBase62(string id, bool expected)
    {
        Assert.AreEqual(expected, SongController.IsSpotifyId(id));
    }

    #region RemoveDeadPurchaseId Tests

    [TestMethod]
    public void RemoveDeadPurchaseId_SingleId_RemovesTheWholeProperty()
    {
        var props = new List<SongProperty> { new("Purchase:00:SS", "deadTrack123") };
        var del = new List<SongProperty>();

        var changed = SongController.RemoveDeadPurchaseId(props, del, 'S', "deadTrack123");

        Assert.IsTrue(changed);
        Assert.AreEqual(1, del.Count);
        Assert.AreEqual("deadTrack123", del[0].Value);
    }

    [TestMethod]
    public void RemoveDeadPurchaseId_MultipleIds_StripsOnlyTheDeadOnePreservingSiblings()
    {
        // A property may hold more than one id for the same service/type (see
        // AlbumDetails.AddPurchaseId) - removing a dead one should not lose a sibling
        // that's still good.
        var prop = new SongProperty("Purchase:00:SS", "deadTrack123,liveTrack456");
        var props = new List<SongProperty> { prop };
        var del = new List<SongProperty>();

        var changed = SongController.RemoveDeadPurchaseId(props, del, 'S', "deadTrack123");

        Assert.IsTrue(changed);
        Assert.AreEqual(0, del.Count);
        Assert.AreEqual("liveTrack456", prop.Value);
    }

    [TestMethod]
    public void RemoveDeadPurchaseId_IdNotPresent_NoOp()
    {
        var props = new List<SongProperty> { new("Purchase:00:SS", "liveTrack456") };
        var del = new List<SongProperty>();

        var changed = SongController.RemoveDeadPurchaseId(props, del, 'S', "deadTrack123");

        Assert.IsFalse(changed);
        Assert.AreEqual(0, del.Count);
    }

    [TestMethod]
    public void RemoveDeadPurchaseId_EmptyDeadId_NoOp()
    {
        var props = new List<SongProperty> { new("Purchase:00:SS", "liveTrack456") };
        var del = new List<SongProperty>();

        var changed = SongController.RemoveDeadPurchaseId(props, del, 'S', "");

        Assert.IsFalse(changed);
        Assert.AreEqual(0, del.Count);
    }

    #endregion

    #region Song List Privacy Tests

    // Every page that sends a list of songs gets its histories from ForListViewer

    [TestMethod]
    [DoNotParallelize] // Uses UserMapper's process-wide user cache
    public async Task ForListViewer_AnonymizesUsersForAnonymousVisitors()
    {
        UserMapper.Clear();
        try
        {
            var controller = await CreateController(artistIndexEnabled: true);
            var histories = new List<SongHistory>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    Properties =
                    [
                        new SongPropertySparse { Name = Song.CreateCommand, Value = "" },
                        new SongPropertySparse { Name = Song.UserField, Value = "dwgray" },
                        new SongPropertySparse { Name = Song.UserProxy, Value = "nobody" }
                    ]
                }
            };

            var method = typeof(SongController).GetMethod("ForListViewer",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var result = await (Task<List<SongHistory>>)method.Invoke(controller, [histories]);

            var users = result.Single().Properties.Where(p => p.Name != Song.CreateCommand).ToList();
            Assert.HasCount(2, users);
            Assert.IsTrue(users.All(p => Guid.TryParse(p.Value, out _)),
                string.Join(", ", users.Select(p => p.Value)));
        }
        finally
        {
            UserMapper.Clear();
        }
    }

    #endregion

    #region Bare /song/artist Tests

    // Every artist link the site emits carries a name, so a bare /song/artist is a crawler that
    // truncated the query (issue #284). It redirects to the browsable index instead of erroring -
    // but only when that index is actually on.

    [TestMethod]
    public async Task Artist_NoName_ArtistIndexEnabled_RedirectsPermanentlyToIndex()
    {
        var controller = await CreateController(artistIndexEnabled: true);

        var result = await controller.Artist(null);

        var redirect = (RedirectResult)result;
        Assert.AreEqual("/song/artists", redirect.Url);
        Assert.IsTrue(redirect.Permanent, "A bare artist URL should 301 so crawlers stop asking.");
    }

    [TestMethod]
    public async Task Artist_BlankName_ArtistIndexEnabled_RedirectsPermanentlyToIndex()
    {
        var controller = await CreateController(artistIndexEnabled: true);

        var result = await controller.Artist("   ");

        var redirect = (RedirectResult)result;
        Assert.AreEqual("/song/artists", redirect.Url);
        Assert.IsTrue(redirect.Permanent);
    }

    [TestMethod]
    public async Task Artist_NoName_ArtistIndexDisabled_ReturnsNotFound()
    {
        // With the flag off, Artists() itself 404s - redirecting there would only add a hop.
        var controller = await CreateController(artistIndexEnabled: false);

        var result = await controller.Artist(null);

        Assert.IsInstanceOfType<ViewResult>(result);
        Assert.AreEqual("HttpError", ((ViewResult)result).ViewName);
        Assert.AreEqual(
            (int)HttpStatusCode.NotFound, controller.ControllerContext.HttpContext.Response.StatusCode);
    }

    #endregion

    #region Search unavailable Tests

    // During a Search outage album and artist pages must answer 503, not 404 (which tells
    // crawlers the page is gone) or 500, and must not call Search at all once it's marked down.

    [TestMethod]
    public async Task Album_SearchUnavailable_ReturnsServiceUnavailable()
    {
        var controller = await CreateController(artistIndexEnabled: true, CreateUnhealthySearch());

        var result = await controller.Album("Dean Martin At His Best");

        Assert.AreEqual("HttpError", ((ViewResult)result).ViewName);
        Assert.AreEqual(
            (int)HttpStatusCode.ServiceUnavailable,
            controller.ControllerContext.HttpContext.Response.StatusCode);
    }

    [TestMethod]
    public async Task Artist_SearchUnavailable_ReturnsServiceUnavailable()
    {
        var controller = await CreateController(artistIndexEnabled: true, CreateUnhealthySearch());

        var result = await controller.Artist("Dean Martin");

        Assert.AreEqual("HttpError", ((ViewResult)result).ViewName);
        Assert.AreEqual(
            (int)HttpStatusCode.ServiceUnavailable,
            controller.ControllerContext.HttpContext.Response.StatusCode);
    }

    [TestMethod]
    public async Task Album_NoTitle_SearchUnavailable_StillReturnsNotFound()
    {
        // An empty title is a bad request whatever Search's state, so it stays a 404.
        var controller = await CreateController(artistIndexEnabled: true, CreateUnhealthySearch());

        _ = await controller.Album("  ");

        Assert.AreEqual(
            (int)HttpStatusCode.NotFound, controller.ControllerContext.HttpContext.Response.StatusCode);
    }

    [TestMethod]
    [DataRow("'")]
    [DataRow("XYZ")]
    public async Task Search_InvalidDances_ReturnsBadRequest(string dances)
    {
        // Production 2026-11-21: `/song/search?dances=%27` threw "Invalid value format" while
        // AzureSearch counted the query's dances, before DoAzureSearch's own check.
        var controller = await CreateController(artistIndexEnabled: true);
        SetFilter(controller, SongFilter.Create(false, null));

        var result = await controller.Search(null, dances);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    [TestMethod]
    public async Task AdvancedSearchForm_UnknownDance_ReturnsBadRequest()
    {
        // Production 2026-12-09 to 12-11: crawlers sent `/Song/AdvancedSearchForm` a filter naming
        // dance `OOX`, and the page description threw "Couldn't find dance OOX"
        var controller = await CreateController(artistIndexEnabled: true);
        var filter = SongFilter.Create(false, null);
        filter.Dances = "OOX";
        SetFilter(controller, filter);

        var result = controller.AdvancedSearchForm();

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }

    // A search saved or shared by a later release, met after a rollback: every page that would run
    // it says so instead of searching for everything, and the Spotify one before it makes a playlist

    [TestMethod]
    [DataRow("FilterSearch")]
    [DataRow("AdvancedSearchForm")]
    [DataRow("CreateSpotify")]
    [DataRow("CreateSpotifyPost")]
    [DataRow("ExportPlaylist")]
    [DataRow("ExportPlaylistPost")]
    public async Task NewerFilterVersion_ShowsAMessage(string action)
    {
        const string newer = "v3-Index-.-.-.-dance:CHA";
        var controller = await CreateController(artistIndexEnabled: true);
        SetFilter(controller, SongFilter.Create(false, newer));

        IActionResult result = action switch
        {
            "FilterSearch" => await controller.FilterSearch(),
            "AdvancedSearchForm" => controller.AdvancedSearchForm(),
            "CreateSpotify" => await controller.CreateSpotify((SignInManager<ApplicationUser>)null!),
            "CreateSpotifyPost" => await controller.CreateSpotify(null!, new SpotifyCreateInfo { Filter = newer }),
            "ExportPlaylist" => await controller.ExportPlaylist(),
            "ExportPlaylistPost" => await controller.ExportPlaylist(new ExportInfo { Filter = newer }),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        Assert.AreEqual("Info", ((ViewResult)result).ViewName);
        Assert.AreEqual(
            (int)HttpStatusCode.BadRequest, controller.ControllerContext.HttpContext.Response.StatusCode);
        StringAssert.Contains((string)controller.ViewBag.Message, "newer version");
    }

    [TestMethod]
    [DataRow("Rock & Roll")]
    [DataRow("a+b")]
    [DataRow("caf\u00e9")]
    [DataRow("jay-z")]
    [DataRow("100% #1?")]
    public async Task LoginRedirect_KeepsTheWholeFilter(string text)
    {
        var controller = await CreateController(artistIndexEnabled: true);
        var filter = SongFilter.Create(false, "Advanced-CHA");
        filter.SearchString = text;
        filter.User = "+me|l";

        var result = HandleRedirect(controller, new RedirectException("Login", filter));

        // What the login page reads, and then what the search form reads from that
        var login = ((RedirectResult)result).Url;
        Assert.IsTrue(login.All(char.IsAscii), login);
        var returnUrl = QueryHelpers.ParseQuery(login[login.IndexOf('?')..])["ReturnUrl"].Single()!;
        Assert.IsTrue(returnUrl.All(char.IsAscii), returnUrl);
        Assert.StartsWith("/song/advancedsearchform?", returnUrl);
        var form = QueryHelpers.ParseQuery(returnUrl[returnUrl.IndexOf('?')..]);
        Assert.HasCount(1, form);
        Assert.AreEqual(filter.ToString(), form["filter"].Single());
    }

    [TestMethod]
    public async Task PremiumRedirect_ShowsTheReasonItWasGiven()
    {
        var controller = await CreateController(artistIndexEnabled: true);
        SetFilter(controller, SongFilter.Create(false, "Index-CHA"));

        var result = (ViewResult)HandleRedirect(
            controller, new RedirectException("RequiresPremium", PremiumRedirect.ExtraActivity()));

        Assert.AreEqual("RequiresPremium", result.ViewName);
        StringAssert.Contains(((PremiumRedirect)result.Model!).Reason, "more than one user activity");
    }

    // The form is hidden from someone without premium, but it can still be posted: from a page opened
    // before their trial ended, say

    [TestMethod]
    [DataRow(null)]
    [DataRow("beta")]
    [DataRow("premium")]
    [DataRow("trial")]
    public async Task CreateSpotifyPost_NeedsPremium(string role)
    {
        var controller = await CreateController(artistIndexEnabled: true);
        var spotify = SignInWithSpotify(controller, role);

        var result = (ViewResult)await controller.CreateSpotify(
            null!, new SpotifyCreateInfo { Title = "Test", Count = 25, Filter = "Index-CHA" });

        if (role is "premium" or "trial")
        {
            Assert.AreEqual(1, spotify.Requests);
            return;
        }

        Assert.AreEqual(0, spotify.Requests, "Nothing may be created on Spotify");
        Assert.IsNull(result.ViewName, "The form's own page says what's missing");
        var info = (SpotifyCreateInfo)result.Model;
        Assert.IsTrue(info.CanSpotify, "Premium must be the only thing missing");
        Assert.IsFalse(info.IsPremium);
    }

    [TestMethod]
    public async Task CreateSpotifyPost_Failure_KeepsTheDetailsForAdmins()
    {
        var controller = await CreateController(artistIndexEnabled: true);
        _ = SignInWithSpotify(controller, "premium");

        var result = (ViewResult)await controller.CreateSpotify(
            null!, new SpotifyCreateInfo { Title = "Test", Count = 25, Filter = "Index-CHA" });

        Assert.AreEqual("Error", result.ViewName);
        Assert.AreEqual(
            "Unable to create a Spotify playlist at this time. Please report the issue.",
            (string)controller.ViewBag.StatusMessage);
        // Error.cshtml shows this to admins only
        StringAssert.Contains(((Exception)controller.ViewBag.Exception).ToString(), FailingHandler.Detail);
    }

    // The same for the CSV export, except that a user's own votes and tags are free

    [TestMethod]
    [DoNotParallelize] // Uses UserMapper's process-wide user cache
    [DataRow("Index-CHA", null, null, false)]
    [DataRow("Index-CHA", "jane", null, false)]
    [DataRow("Index-CHA", "jane", "beta", false)]
    [DataRow("Index-CHA", "jane", "premium", true)]
    [DataRow("Index-CHA", "jane", "trial", true)]
    [DataRow("v2-Index-.-.-.-.-.-.-.-.-.-.-3", "jane", null, false)]
    [DataRow("v2-Index-.-.-.-.-.-.-.-.-.-.-3", "jane", "premium", true)]
    [DataRow("v2-Index", null, null, false)]
    [DataRow("v2-Index-.-.-.-.-+jane|a", null, null, false)]
    [DataRow("v2-Index-.-.-.-.-+jane|a", "jane", null, true)]
    [DataRow("v2-Index-CHA-.-.-.-+jane|a", "jane", null, false, DisplayName = "More than the user's own songs")]
    [DataRow("v2-Index-.-.-.-.-\\-jane|a", "jane", null, false, DisplayName = "Everyone else's songs")]
    [DataRow("v2-Index-.-.-.-.-+bob|a", "jane", null, false, DisplayName = "Another user's songs")]
    [DataRow("v2-Index-.-.-.-.-+bob|a", "jane", "siteAdmin", true, DisplayName = "An admin, another user's songs")]
    public async Task ExportPlaylist_NeedsPremiumOrOwnSongs(
        string filter, string userName, string role, bool allowed)
    {
        var controller = await CreateController(artistIndexEnabled: true);
        var claims = new List<Claim>();
        if (userName != null)
        {
            claims.Add(new Claim(ClaimTypes.Name, userName));
        }

        if (role != null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        controller.ControllerContext.HttpContext.User =
            new ClaimsPrincipal(new ClaimsIdentity(claims, userName == null ? null : "Test"));
        var songFilter = SongFilter.Create(false, filter);
        SetFilter(controller, songFilter);

        var index = new Mock<SongIndex>();
        index.Setup(m => m.DanceMusicService).Returns(controller.Database);
        index
            .Setup(m => m.Search(It.IsAny<SongFilter>(), It.IsAny<int?>(), It.IsAny<CruftFilter>(),
                It.IsAny<IndexCapabilities>()))
            .ReturnsAsync(new SearchResults("", 0, 0, 1, 25, [], null!));
        typeof(DanceMusicCoreService)
            .GetField("_songSearch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller.Database, index.Object);

        ExportInfo page;
        IActionResult result;
        UserMapper.Clear();
        try
        {
            page = (ExportInfo)((ViewResult)await controller.ExportPlaylist()).Model;
            result = await controller.ExportPlaylist(
                new ExportInfo { Title = "Test", Filter = songFilter.ToString() });
        }
        finally
        {
            UserMapper.Clear();
        }

        Assert.AreEqual(allowed, page.CanExport, "The page offers what the POST allows");
        Assert.AreEqual(
            allowed ? 1 : 0, index.Invocations.Count(i => i.Method.Name == nameof(SongIndex.Search)));
        if (allowed)
        {
            Assert.AreEqual("text/csv", ((FileResult)result).ContentType);
            return;
        }

        var view = (ViewResult)result;
        Assert.IsNull(view.ViewName, "The form's own page says what's missing");
        Assert.IsFalse(((ExportInfo)view.Model).CanExport);
    }

    // Signs the controller's user in with a Spotify token, and makes every call to Spotify fail
    private static FailingHandler SignInWithSpotify(SongController controller, string role)
    {
        // AdmAuthentication caches tokens by user name for the whole process
        var claims = new List<Claim> { new(ClaimTypes.Name, $"test-{Guid.NewGuid():N}") };
        if (role != null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var user = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        var properties = new AuthenticationProperties();
        properties.StoreTokens(
        [
            new AuthenticationToken { Name = "access_token", Value = "test-access" },
            new AuthenticationToken { Name = "refresh_token", Value = "test-refresh" },
            new AuthenticationToken { Name = "expires_at", Value = DateTime.Now.AddHours(1).ToString("O") }
        ]);
        var authentication = new Mock<IAuthenticationService>();
        authentication
            .Setup(m => m.AuthenticateAsync(It.IsAny<HttpContext>(), It.IsAny<string>()))
            .ReturnsAsync(AuthenticateResult.Success(new AuthenticationTicket(user, properties, "Test")));

        var context = controller.ControllerContext.HttpContext;
        context.User = user;
        context.RequestServices = new ServiceCollection()
            .AddSingleton(authentication.Object)
            .BuildServiceProvider();
        controller.TempData = new Mock<ITempDataDictionary>().Object;
        controller.ObjectValidator = new Mock<IObjectModelValidator>().Object;
        SetFilter(controller, SongFilter.Create(false, "Index-CHA"));
        var index = new Mock<SongIndex>();
        index.Setup(m => m.DanceMusicService).Returns(controller.Database);
        typeof(DanceMusicCoreService)
            .GetField("_songSearch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller.Database, index.Object);

        var handler = new FailingHandler();
        typeof(DanceMusicController)
            .GetField("_musicServiceManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller, new StubTokenManager(new ConfigurationBuilder().Build())
            {
                Http = new HttpClient(handler)
            });
        return handler;
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        public const string Detail = "an internal detail";

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests += 1;
            throw new InvalidOperationException(Detail);
        }
    }

    // ContentController.OnActionExecutionAsync sets Filter from the request; it doesn't run in a
    // unit test
    private static void SetFilter(SongController controller, SongFilter filter) =>
        typeof(ContentController)
            .GetProperty("Filter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller, filter);

    private static ActionResult HandleRedirect(SongController controller, RedirectException redirect) =>
        (ActionResult)typeof(ContentController)
            .GetMethod("HandleRedirect", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(controller, [redirect])!;

    [TestMethod]
    public async Task Playlist_SpotifyReturns404_ReturnsNotFound()
    {
        // Production 2026-12-01: a blog link to a Spotify editorial playlist the Web API no
        // longer serves; LookupPlaylist threw PlaylistNotFoundException, giving a 500.
        var controller = await CreateController(artistIndexEnabled: true);
        var handler = new NotFoundHandler();
        var manager = new StubTokenManager(new ConfigurationBuilder().Build())
        {
            Http = new HttpClient(handler),
        };
        typeof(DanceMusicController)
            .GetField("_musicServiceManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(controller, manager);

        var result = await controller.Playlist("37i9dQZF1DZ06evO3sPJls");

        Assert.AreEqual(1, handler.Requests, "The test must reach the Spotify lookup");
        Assert.AreEqual("HttpError", ((ViewResult)result).ViewName);
        Assert.AreEqual(
            (int)HttpStatusCode.NotFound, controller.ControllerContext.HttpContext.Response.StatusCode);
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests += 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\": {\"status\": 404, \"message\": \"Resource not found\" } }")
            });
        }
    }

    private sealed class StubTokenManager(IConfiguration configuration) : MusicServiceManager(configuration)
    {
        protected override Task<string> ServiceAuthorization(MusicService service, IPrincipal principal) =>
            Task.FromResult("Bearer stub-token");
    }

    private static ServiceHealthManager CreateUnhealthySearch()
    {
        var health = new ServiceHealthManager(NullLogger<ServiceHealthManager>.Instance);
        health.MarkUnavailable("SearchService", "test: search throttled");
        return health;
    }

    #endregion

    #region Test factory

    // A fresh ServiceHealthManager reports every service healthy, which is what the tests that
    // don't care about Search's state need.
    private static Task<SongController> CreateController(bool artistIndexEnabled) =>
        CreateController(
            artistIndexEnabled, new ServiceHealthManager(NullLogger<ServiceHealthManager>.Instance));

    private static async Task<SongController> CreateController(
        bool artistIndexEnabled, ServiceHealthManager serviceHealth)
    {
        // Tests run in parallel, so each needs its own in-memory database: a shared name has two
        // tests seed the same users and roles at once.
        var dms = await DanceMusicTester.CreateServiceWithUsers($"SongController_{Guid.NewGuid():N}");

        var featureManager = new Mock<IFeatureManagerSnapshot>();
        featureManager
            .Setup(m => m.IsEnabledAsync(FeatureFlags.ArtistIndex))
            .ReturnsAsync(artistIndexEnabled);

        var userStore = new Mock<IUserStore<ApplicationUser>>();
#pragma warning disable CS8625 // UserManager's optional dependencies are all nullable in practice
        var spotifyUserManager = new Mock<UserManager<ApplicationUser>>(
            userStore.Object, null, null, null, null, null, null, null, null);
#pragma warning restore CS8625
        var configuration = new ConfigurationBuilder().Build();
        var searchService = new Mock<ISearchServiceManager>();
        searchService
            .Setup(m => m.GetSongFilter(It.IsAny<string>()))
            .Returns<string>(s => SongFilter.Create(false, s));

        var controller = new SongController(
            dms.Context,
            dms.UserManager,
            searchService.Object,
            new Mock<IDanceStatsManager>().Object,
            configuration,
            new Mock<IFileProvider>().Object,
            new TestBackgroundTaskQueue(),
            featureManager.Object,
            NullLogger<SongController>.Instance,
            new Mock<LinkGenerator>().Object,
            new Mock<IMapper>().Object,
            new SpotifyAuthService(configuration, spotifyUserManager.Object),
            serviceHealth);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new GenericIdentity("", "TestAuthentication"))
        };

        // CheckSpiders() treats a missing user agent as a bad bot and short-circuits every action
        // in this controller, so the request needs one to reach the code under test.
        httpContext.Request.Headers[HeaderNames.UserAgent] = "Mozilla/5.0 (Test)";

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    #endregion
}
