#nullable disable

using m4d.Controllers;
using m4d.PublicApi;
using m4d.Services.ServiceHealth;
using m4d.Tests.TestHelpers;

using m4dApi;

using m4dModels;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement;

using Moq;

namespace m4d.Tests.Controllers;

// Only Development seeds roles, so test and production had no partnerDeveloper role and the first
// Add developer threw from AddToRoleAsync. These start from a database with no roles, like those.
[TestClass]
public class PartnerKeysControllerTests
{
    private sealed record Setup(
        PartnerKeysController Controller, UserManager<ApplicationUser> Users,
        RoleManager<IdentityRole> Roles, ApplicationUser Developer, DanceMusicContext Context);

    private static async Task<Setup> Create()
    {
        var context = new DanceMusicContext(new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"partner-keys-controller-{Guid.NewGuid()}")
            .Options);
        var normalizer = new UpperInvariantLookupNormalizer();
        var users = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser>(context), Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(), [], [], normalizer, new IdentityErrorDescriber(),
            null, NullLogger<UserManager<ApplicationUser>>.Instance);
        var roles = new RoleManager<IdentityRole>(
            new RoleStore<IdentityRole>(context), [], normalizer, new IdentityErrorDescriber(),
            NullLogger<RoleManager<IdentityRole>>.Instance);

        var developer = new ApplicationUser { UserName = "partnerdev", Email = "partnerdev@example.com" };
        _ = await users.CreateAsync(developer);

        var configuration = new ConfigurationBuilder().Build();
        var keys = new PartnerKeyService(context, new Mock<IPartnerKeyVault>().Object, configuration);
        _ = await keys.SaveClient("danzq", "DanzQ", null, null, null, disabled: false, create: true);

        var controller = new PartnerKeysController(
            context, users, new Mock<ISearchServiceManager>().Object,
            new Mock<IDanceStatsManager>().Object, configuration, new Mock<IFileProvider>().Object,
            new TestBackgroundTaskQueue(), new Mock<IFeatureManagerSnapshot>().Object,
            NullLogger<PartnerKeysController>.Instance,
            new ServiceHealthManager(NullLogger<ServiceHealthManager>.Instance), keys)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        return new Setup(controller, users, roles, developer, context);
    }

    private static string RouteValue(ActionResult result, string key) =>
        ((RedirectToActionResult)result).RouteValues?[key] as string;

    [TestMethod]
    public async Task AddDeveloper_RoleMissing_CreatesItAndGrantsIt()
    {
        var setup = await Create();
        Assert.IsFalse(await setup.Roles.RoleExistsAsync(DanceMusicCoreService.PartnerDeveloperRole));

        var result = await setup.Controller.AddDeveloper("danzq", "partnerdev", setup.Roles);

        Assert.IsNull(RouteValue(result, "error"));
        Assert.IsTrue(await setup.Roles.RoleExistsAsync(DanceMusicCoreService.PartnerDeveloperRole));
        Assert.IsTrue(await setup.Users.IsInRoleAsync(setup.Developer, DanceMusicCoreService.PartnerDeveloperRole));
    }

    [TestMethod]
    public async Task AddDeveloper_Twice_StillOneRoleAndNoError()
    {
        // Retrying after the old failure: the developer link already exists.
        var setup = await Create();

        _ = await setup.Controller.AddDeveloper("danzq", "partnerdev", setup.Roles);
        var result = await setup.Controller.AddDeveloper("danzq", "partnerdev@example.com", setup.Roles);

        Assert.IsNull(RouteValue(result, "error"));
        Assert.AreEqual(1, setup.Roles.Roles.Count(r => r.Name == DanceMusicCoreService.PartnerDeveloperRole));
        Assert.IsTrue(await setup.Users.IsInRoleAsync(setup.Developer, DanceMusicCoreService.PartnerDeveloperRole));
    }

    private sealed class FakeUsage(params PartnerUsageDay[] days) : IPartnerUsageReader
    {
        public bool IsConnected => true;

        public Task<IReadOnlyList<PartnerUsageDay>> Days(string clientId, DateOnly from, DateOnly to) =>
            Task.FromResult<IReadOnlyList<PartnerUsageDay>>(
                [.. days.Where(d => clientId == "danzq" && d.Day >= from && d.Day <= to)]);
    }

    private static void SignIn(PartnerKeysController controller, params string[] roles) =>
        controller.ControllerContext.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "someone"),
                 .. roles.Select(r => new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, r))],
                "test"));

    [TestMethod]
    public async Task Usage_ShowsAnAdminTheClientsLast30Days()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var result = await setup.Controller.Usage("danzq", new FakeUsage(new PartnerUsageDay(today, Exact: 3, Total: 3)));

        var model = (m4d.ViewModels.PartnerUsageModel)((ViewResult)result).Model;
        Assert.AreEqual("danzq", model.Client.Id);
        Assert.AreEqual(3, model.Report.Total);
        Assert.AreEqual(m4dApi.PartnerDefaults.BuiltInSoftCap, model.Report.SoftCap);
        Assert.IsTrue(model.IsAdmin);
    }

    [TestMethod]
    public async Task Usage_RefusesAnAccountNotLinkedToTheClient()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.PartnerDeveloperRole);

        var result = await setup.Controller.Usage("danzq", new FakeUsage());

        Assert.IsInstanceOfType<ForbidResult>(result);
    }

    [TestMethod]
    public async Task Usage_IsNotFoundForAnUnknownClient()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);

        var result = await setup.Controller.Usage("nosuch", new FakeUsage());

        Assert.IsInstanceOfType<NotFoundResult>(result);
    }

    private static async Task<PartnerUnmatchedTrack> AddTrack(DanceMusicContext context,
        PartnerUnmatchedStatus status = PartnerUnmatchedStatus.Pending)
    {
        var track = new PartnerUnmatchedTrack
        {
            TrackKey = "I:123", AppleMusicId = "123", Title = "Blue Bayou", Requests = 1, Status = status,
            ResolvedBy = status is PartnerUnmatchedStatus.Pending or PartnerUnmatchedStatus.Found ? null : "other-admin",
        };
        _ = context.PartnerUnmatchedTracks.Add(track);
        _ = await context.SaveChangesAsync();
        return track;
    }

    [TestMethod]
    [DataRow(PartnerUnmatchedStatus.Pending)]
    [DataRow(PartnerUnmatchedStatus.Found)]
    public async Task DismissUnmatched_ResolvesAnOpenTrack(PartnerUnmatchedStatus status)
    {
        // A Found track is dismissed once its match has been checked
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context, status);

        var result = await setup.Controller.DismissUnmatched(track.Id);

        Assert.IsNull(RouteValue(result, "error"));
        Assert.AreEqual(PartnerUnmatchedStatus.Dismissed, track.Status);
        Assert.AreEqual("someone", track.ResolvedBy);
    }

    [TestMethod]
    [DataRow(PartnerUnmatchedStatus.Attached)]
    [DataRow(PartnerUnmatchedStatus.Dismissed)]
    public async Task UnmatchedActions_LeaveAResolvedTrackAlone(PartnerUnmatchedStatus status)
    {
        // A double submit, or a stale tab after another admin acted
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context, status);

        foreach (var result in new[]
                 {
                     await setup.Controller.DismissUnmatched(track.Id),
                     await setup.Controller.MarkUnmatchedAdded(track.Id),
                     await setup.Controller.AttachUnmatched(track.Id, Guid.NewGuid().ToString()),
                 })
        {
            StringAssert.Contains(RouteValue(result, "error"), "already marked");
        }

        Assert.AreEqual(status, track.Status);
        Assert.AreEqual("other-admin", track.ResolvedBy);
    }

    [TestMethod]
    public async Task UnmatchedActions_UnknownTrackIsNotFound()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);

        Assert.IsInstanceOfType<NotFoundResult>(await setup.Controller.DismissUnmatched(999));
    }
}
