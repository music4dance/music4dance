#nullable disable

using m4d.Areas.Identity;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace m4d.Tests.Identity;

// dbAdmin and showDiagnostics were merged into siteAdmin. Startup runs ConsolidateAdminRoles in
// every environment, so it has to convert a database once and then do nothing. It leaves the
// retired roles in place so the previous build still works after a rollback.
[TestClass]
public class AdminRoleConsolidationTests
{
    private sealed record Setup(UserManager<ApplicationUser> Users, RoleManager<IdentityRole> Roles);

    private static Setup Create()
    {
        var context = new DanceMusicContext(new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"admin-role-consolidation-{Guid.NewGuid()}")
            .Options);
        var normalizer = new UpperInvariantLookupNormalizer();
        var users = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser>(context), Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(), [], [], normalizer, new IdentityErrorDescriber(),
            null, NullLogger<UserManager<ApplicationUser>>.Instance);
        var roles = new RoleManager<IdentityRole>(
            new RoleStore<IdentityRole>(context), [], normalizer, new IdentityErrorDescriber(),
            NullLogger<RoleManager<IdentityRole>>.Instance);
        return new Setup(users, roles);
    }

    private static async Task<ApplicationUser> AddUser(Setup setup, string name, params string[] roles)
    {
        var user = new ApplicationUser { UserName = name, Email = $"{name}@example.invalid" };
        _ = await setup.Users.CreateAsync(user);
        foreach (var role in roles)
        {
            if (!await setup.Roles.RoleExistsAsync(role))
            {
                _ = await setup.Roles.CreateAsync(new IdentityRole { Name = role });
            }

            _ = await setup.Users.AddToRoleAsync(user, role);
        }

        return user;
    }

    [TestMethod]
    public async Task GivesHoldersOfEitherRetiredRoleSiteAdmin()
    {
        var setup = Create();
        var both = await AddUser(setup, "owner", "dbAdmin", "showDiagnostics", "canEdit");
        var diagOnly = await AddUser(setup, "alias", "showDiagnostics");
        var editor = await AddUser(setup, "editor", "canEdit");

        var converted = await UserManagerHelpers.ConsolidateAdminRoles(setup.Users, setup.Roles);

        Assert.AreEqual(2, converted);
        CollectionAssert.AreEquivalent(
            new[] { "siteAdmin", "dbAdmin", "showDiagnostics", "canEdit" },
            (await setup.Users.GetRolesAsync(both)).ToList());
        CollectionAssert.AreEquivalent(
            new[] { "siteAdmin", "showDiagnostics" }, (await setup.Users.GetRolesAsync(diagOnly)).ToList());
        CollectionAssert.AreEquivalent(
            new[] { "canEdit" }, (await setup.Users.GetRolesAsync(editor)).ToList());
    }

    [TestMethod]
    public async Task KeepsTheRetiredRolesForARollback()
    {
        // The previous build authorizes only on dbAdmin and showDiagnostics, so a rollback needs
        // both roles, and their members, to still be there.
        var setup = Create();
        var owner = await AddUser(setup, "owner", "dbAdmin", "showDiagnostics");

        _ = await UserManagerHelpers.ConsolidateAdminRoles(setup.Users, setup.Roles);

        Assert.IsTrue(await setup.Users.IsInRoleAsync(owner, "dbAdmin"));
        Assert.IsTrue(await setup.Users.IsInRoleAsync(owner, "showDiagnostics"));
        Assert.IsTrue(await setup.Users.IsInRoleAsync(owner, DanceMusicCoreService.SiteAdminRole));
    }

    [TestMethod]
    public async Task SecondRunDoesNothing()
    {
        var setup = Create();
        var owner = await AddUser(setup, "owner", "dbAdmin");

        _ = await UserManagerHelpers.ConsolidateAdminRoles(setup.Users, setup.Roles);
        var converted = await UserManagerHelpers.ConsolidateAdminRoles(setup.Users, setup.Roles);

        Assert.AreEqual(0, converted);
        CollectionAssert.AreEquivalent(
            new[] { "siteAdmin", "dbAdmin" }, (await setup.Users.GetRolesAsync(owner)).ToList());
    }

    [TestMethod]
    public async Task UserAlreadyInSiteAdminIsNotCountedAgain()
    {
        // A database reloaded from an older backup after a partial conversion.
        var setup = Create();
        var owner = await AddUser(setup, "owner", "siteAdmin", "dbAdmin");

        var converted = await UserManagerHelpers.ConsolidateAdminRoles(setup.Users, setup.Roles);

        Assert.AreEqual(0, converted);
        CollectionAssert.AreEquivalent(
            new[] { "siteAdmin", "dbAdmin" }, (await setup.Users.GetRolesAsync(owner)).ToList());
    }

    [TestMethod]
    public async Task CreatesSiteAdminOnAnEmptyDatabase()
    {
        var setup = Create();

        var converted = await UserManagerHelpers.ConsolidateAdminRoles(setup.Users, setup.Roles);

        Assert.AreEqual(0, converted);
        Assert.IsTrue(await setup.Roles.RoleExistsAsync(DanceMusicCoreService.SiteAdminRole));
    }

    [TestMethod]
    [DataRow("dbAdmin", "siteAdmin")]
    [DataRow("showDiagnostics", "siteAdmin")]
    [DataRow("DBADMIN", "siteAdmin")]
    [DataRow("showdiagnostics", "siteAdmin")]
    [DataRow("canEdit", "canEdit")]
    [DataRow("partnerDeveloper", "partnerDeveloper")]
    public void BackupRoleNamesMapToCurrentOnes(string fromBackup, string expected)
    {
        Assert.AreEqual(expected, DanceMusicCoreService.CurrentRoleName(fromBackup));
    }

    // Until the conversion succeeds no admin can open an admin page, so a failure at startup
    // retries in the background instead of waiting for the next restart.
    [TestMethod]
    public async Task Retry_SucceedsOnALaterAttempt()
    {
        var attempts = 0;
        Task<int> Convert() => ++attempts < 3
            ? Task.FromException<int>(new InvalidOperationException("database waking up"))
            : Task.FromResult(1);

        var succeeded = await UserManagerHelpers.RetryAdminRoleConversion(
            Convert, NullLogger.Instance, Enumerable.Repeat(TimeSpan.Zero, 5), CancellationToken.None);

        Assert.IsTrue(succeeded);
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task Retry_GivesUpAfterTheLastDelay()
    {
        var attempts = 0;
        Task<int> Convert()
        {
            attempts++;
            return Task.FromException<int>(new InvalidOperationException("still broken"));
        }

        var succeeded = await UserManagerHelpers.RetryAdminRoleConversion(
            Convert, NullLogger.Instance, Enumerable.Repeat(TimeSpan.Zero, 3), CancellationToken.None);

        Assert.IsFalse(succeeded);
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task Retry_StopsWhenTheAppShutsDown()
    {
        var attempts = 0;
        Task<int> Convert()
        {
            attempts++;
            return Task.FromResult(0);
        }

        using var stopping = new CancellationTokenSource();
        stopping.Cancel();

        var succeeded = await UserManagerHelpers.RetryAdminRoleConversion(
            Convert, NullLogger.Instance, [TimeSpan.FromMinutes(1)], stopping.Token);

        Assert.IsFalse(succeeded);
        Assert.AreEqual(0, attempts);
    }
}
