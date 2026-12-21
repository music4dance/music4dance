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
        RoleManager<IdentityRole> Roles, ApplicationUser Developer, DanceMusicContext Context,
        DbContextOptions<DanceMusicContext> Options);

    private static async Task<Setup> Create()
    {
        var options = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"partner-keys-controller-{Guid.NewGuid()}")
            .Options;
        var context = new DanceMusicContext(options);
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

        return new Setup(controller, users, roles, developer, context, options);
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

    // A track with lookups by each of the given clients, one more for each client listed
    private static async Task<PartnerUnmatchedTrack> AddLookups(DanceMusicContext context, string key,
        PartnerUnmatchedStatus status, params (string Client, int Requests)[] lookups)
    {
        var track = new PartnerUnmatchedTrack
        {
            TrackKey = key, Title = key, Match = "none", Status = status,
            Requests = lookups.Sum(l => l.Requests), ClientId = lookups[^1].Client,
            Clients = [.. lookups.Select(l => new PartnerUnmatchedClient { ClientId = l.Client, Requests = l.Requests })],
        };
        _ = context.PartnerUnmatchedTracks.Add(track);
        _ = await context.SaveChangesAsync();
        return track;
    }

    private static void SignInAs(PartnerKeysController controller, ApplicationUser user, params string[] roles) =>
        controller.ControllerContext.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, user.UserName),
                 new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, user.Id),
                 .. roles.Select(r => new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, r))],
                "test"));

    [TestMethod]
    public async Task Lookups_ShowsADeveloperTheirClientsOpenLookupsWithTheirOwnCounts()
    {
        var setup = await Create();
        var keys = new PartnerKeyService(setup.Context, new Mock<IPartnerKeyVault>().Object, new ConfigurationBuilder().Build());
        await keys.AddDeveloper("danzq", setup.Developer);
        SignInAs(setup.Controller, setup.Developer, DanceMusicCoreService.PartnerDeveloperRole);
        _ = await AddLookups(setup.Context, "shared", PartnerUnmatchedStatus.Pending, ("danzq", 2), ("acme", 50));
        _ = await AddLookups(setup.Context, "popular", PartnerUnmatchedStatus.Found, ("danzq", 9));
        _ = await AddLookups(setup.Context, "fixed", PartnerUnmatchedStatus.Attached, ("danzq", 20));
        _ = await AddLookups(setup.Context, "theirs", PartnerUnmatchedStatus.Pending, ("acme", 5));

        var result = await setup.Controller.Lookups("danzq");

        var model = (m4d.ViewModels.PartnerLookupsModel)((ViewResult)result).Model;
        CollectionAssert.AreEqual(new[] { "popular", "shared" }, model.Lookups.Select(l => l.Track.TrackKey).ToList());
        CollectionAssert.AreEqual(new[] { 9, 2 }, model.Lookups.Select(l => l.Requests).ToList());
        Assert.AreEqual(2, model.OpenCount);
        Assert.AreEqual(3, model.TotalCount);
        Assert.IsFalse(model.IsAdmin);

        var resolved = (m4d.ViewModels.PartnerLookupsModel)((ViewResult)await setup.Controller.Lookups("danzq", "resolved")).Model;
        CollectionAssert.AreEqual(new[] { "fixed" }, resolved.Lookups.Select(l => l.Track.TrackKey).ToList());
    }

    [TestMethod]
    public async Task Lookups_RefusesAnAccountNotLinkedToTheClient()
    {
        var setup = await Create();
        SignInAs(setup.Controller, setup.Developer, DanceMusicCoreService.PartnerDeveloperRole);

        Assert.IsInstanceOfType<ForbidResult>(await setup.Controller.Lookups("danzq"));
    }

    [TestMethod]
    public async Task Lookups_IsNotFoundForAnUnknownClient()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);

        Assert.IsInstanceOfType<NotFoundResult>(await setup.Controller.Lookups("nosuch"));
    }

    [TestMethod]
    [DataRow(PartnerUnmatchedStatus.Attached, true)]
    [DataRow(PartnerUnmatchedStatus.Added, true)]
    [DataRow(PartnerUnmatchedStatus.Checked, true)]
    [DataRow(PartnerUnmatchedStatus.Found, false)]
    [DataRow(PartnerUnmatchedStatus.Pending, null)]
    [DataRow(PartnerUnmatchedStatus.Dismissed, null)]
    public void Lookups_SongIsTheResolvedSongOrTheTitleMatch(PartnerUnmatchedStatus status, bool? resolved)
    {
        var song = Guid.NewGuid();
        var candidate = Guid.NewGuid();
        var track = new PartnerUnmatchedTrack { Status = status, SongId = song, CandidateSongIds = candidate.ToString() };

        var expected = resolved switch { true => song, false => candidate, _ => (Guid?)null };
        Assert.AreEqual(expected, m4d.ViewModels.PartnerLookupsModel.SongFor(track));
    }

    private static async Task<PartnerUnmatchedTrack> AddTrack(DanceMusicContext context,
        PartnerUnmatchedStatus status = PartnerUnmatchedStatus.Pending)
    {
        var track = new PartnerUnmatchedTrack
        {
            TrackKey = "I:123", AppleMusicId = "123", Title = "Blue Bayou", Requests = 1, Status = status,
            ResolvedBy = status is PartnerUnmatchedStatus.Pending or PartnerUnmatchedStatus.Found ? null : "other-admin",
            CandidateSongIds = "00000000-0000-0000-0000-00000000000a",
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
    public async Task UnmatchedActions_ReturnToTheViewActedFrom()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context, PartnerUnmatchedStatus.Found);

        var result = await setup.Controller.DismissUnmatched(track.Id, "found");

        Assert.AreEqual("found", RouteValue(result, "show"));
        // An unknown view is the default one, which needs no parameter
        Assert.IsNull(RouteValue(await setup.Controller.DismissUnmatched(track.Id, "bogus"), "show"));
    }

    [TestMethod]
    public async Task CheckUnmatched_ConfirmsAFoundMatch()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context, PartnerUnmatchedStatus.Found);

        var result = await setup.Controller.CheckUnmatched(track.Id, "found");

        Assert.IsNull(RouteValue(result, "error"));
        Assert.AreEqual(PartnerUnmatchedStatus.Checked, track.Status);
        Assert.AreEqual(Guid.Parse("00000000-0000-0000-0000-00000000000a"), track.SongId);
        Assert.AreEqual("someone", track.ResolvedBy);
    }

    [TestMethod]
    public async Task CheckUnmatched_RefusesAPendingTrack()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context);

        StringAssert.Contains(RouteValue(await setup.Controller.CheckUnmatched(track.Id), "error"), "nothing changed");
        Assert.AreEqual(PartnerUnmatchedStatus.Pending, track.Status);
    }

    // The drain changes the track's status in its own context after the action read it
    private static async Task ChangeStatusElsewhere(Setup setup, int id, PartnerUnmatchedStatus status)
    {
        await using var other = new DanceMusicContext(setup.Options);
        var row = await other.PartnerUnmatchedTracks.FindAsync(id);
        row.Status = status;
        row.ResolvedBy = status == PartnerUnmatchedStatus.Dismissed ? "other-admin" : null;
        _ = await other.SaveChangesAsync();
    }

    [TestMethod]
    public async Task DismissUnmatched_StillAppliesAfterTheDrainMovedTheTrack()
    {
        // Read as Pending; the drain makes it Found before the save. The admin's decision stands
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context);
        await ChangeStatusElsewhere(setup, track.Id, PartnerUnmatchedStatus.Found);

        var result = await setup.Controller.DismissUnmatched(track.Id);

        Assert.IsNull(RouteValue(result, "error"));
        await using var check = new DanceMusicContext(setup.Options);
        Assert.AreEqual(PartnerUnmatchedStatus.Dismissed, (await check.PartnerUnmatchedTracks.FindAsync(track.Id)).Status);
    }

    [TestMethod]
    public async Task CheckUnmatched_LeavesAnotherAdminsResolutionAlone()
    {
        // Read as Found; another admin dismisses it before the save
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context, PartnerUnmatchedStatus.Found);
        await ChangeStatusElsewhere(setup, track.Id, PartnerUnmatchedStatus.Dismissed);

        var result = await setup.Controller.CheckUnmatched(track.Id);

        StringAssert.Contains(RouteValue(result, "error"), "already marked Dismissed");
        await using var check = new DanceMusicContext(setup.Options);
        Assert.AreEqual(PartnerUnmatchedStatus.Dismissed, (await check.PartnerUnmatchedTracks.FindAsync(track.Id)).Status);
    }

    [TestMethod]
    [DataRow(PartnerUnmatchedStatus.Attached)]
    [DataRow(PartnerUnmatchedStatus.Dismissed)]
    [DataRow(PartnerUnmatchedStatus.Checked)]
    public async Task UnmatchedActions_LeaveAResolvedTrackAlone(PartnerUnmatchedStatus status)
    {
        // A double submit, or a stale tab after another admin acted
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        var track = await AddTrack(setup.Context, status);

        foreach (var result in new[]
                 {
                     await setup.Controller.DismissUnmatched(track.Id),
                     await setup.Controller.CheckUnmatched(track.Id),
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

    // The review page grades candidates with the API's own rules, against the lookup's text
    [TestMethod]
    [DataRow("Ice Ice Baby", "Vanilla Ice", 271, "high", false)]
    [DataRow("Ice Ice Baby", "Vanilla Ice", 285, "high", false)]
    [DataRow("Ice Ice Baby", "Vanilla Ice", 400, "medium", false)]
    [DataRow("Ice Ice Baby (Live)", "Vanilla Ice", null, "low", false)]
    [DataRow("Spanish Rice", "Mariachi Band", null, "low", true)]
    public void EvidenceFor_GradesACandidateAgainstTheLookup(
        string title, string artist, int? length, string confidence, bool unrelated)
    {
        var track = new PartnerUnmatchedTrack { Title = "Ice Ice Baby", Artist = "Vanilla Ice", DurationSeconds = 270 };
        var song = new Song { Title = title, Artist = artist, Length = length };

        var evidence = m4d.ViewModels.PartnerUnmatchedModel.EvidenceFor(track, song);

        Assert.AreEqual(confidence, evidence.Confidence);
        Assert.AreEqual(unrelated, m4d.ViewModels.PartnerUnmatchedModel.IsUnrelated(evidence));
    }

    // Attach all same-song matches: exactly one candidate with the same title and artist, within
    // the length tolerance
    [TestMethod]
    public void SameSongCandidate_TakesTheOneSongWithTheSameTitleArtistAndLength()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var songs = new Dictionary<Guid, Song>
        {
            [a] = new() { SongId = a, Title = "Ice Ice Baby (Live)", Artist = "Vanilla Ice", Length = 270 },
            [b] = new() { SongId = b, Title = "Ice Ice Baby", Artist = "Vanilla Ice", Length = 284 },
            [c] = new() { SongId = c, Title = "Ice Ice Baby", Artist = "Glee Cast", Length = 270 },
            [d] = new() { SongId = d, Title = "Ice Ice Baby", Artist = "Vanilla Ice", Length = 400 },
        };
        var track = new PartnerUnmatchedTrack
        {
            Title = "Ice Ice Baby", Artist = "Vanilla Ice", DurationSeconds = 270, CandidateSongIds = $"{a},{b},{c},{d}",
        };

        Assert.AreEqual(b, m4d.ViewModels.PartnerUnmatchedModel.SameSongCandidate(track, songs)?.SongId);
    }

    [TestMethod]
    public void SameSongCandidate_LeavesTwoSameSongsForAPerson()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var songs = new Dictionary<Guid, Song>
        {
            [a] = new() { SongId = a, Title = "Ice Ice Baby", Artist = "Vanilla Ice" },
            [b] = new() { SongId = b, Title = "ice ice baby", Artist = "Vanilla Ice" },
        };
        var track = new PartnerUnmatchedTrack { Title = "Ice Ice Baby", Artist = "Vanilla Ice", CandidateSongIds = $"{a},{b}" };

        Assert.IsNull(m4d.ViewModels.PartnerUnmatchedModel.SameSongCandidate(track, songs));
    }

    [TestMethod]
    public void SameSongCandidate_CountsTwoIdsOfOneSongOnce()
    {
        // The second id was merged into the first since the lookup; FindCurrentSongs maps both to it
        Guid a = Guid.NewGuid(), merged = Guid.NewGuid();
        var song = new Song { SongId = a, Title = "Ice Ice Baby", Artist = "Vanilla Ice" };
        var songs = new Dictionary<Guid, Song> { [a] = song, [merged] = song };
        var track = new PartnerUnmatchedTrack { Title = "Ice Ice Baby", Artist = "Vanilla Ice", CandidateSongIds = $"{a},{merged}" };

        Assert.AreEqual(a, m4d.ViewModels.PartnerUnmatchedModel.SameSongCandidate(track, songs)?.SongId);
    }

    [TestMethod]
    public async Task AttachSameSongs_NothingPending_SaysSo()
    {
        var setup = await Create();
        SignIn(setup.Controller, DanceMusicCoreService.SiteAdminRole);
        _ = await AddTrack(setup.Context, PartnerUnmatchedStatus.Found);

        var result = await setup.Controller.AttachSameSongs();

        StringAssert.Contains(RouteValue(result, "message"), "No pending tracks");
    }
}
