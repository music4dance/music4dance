using Microsoft.AspNetCore.Identity;
namespace m4d.Areas.Identity;

public static class UserManagerHelpers
{
    public static async Task SeedData(this UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager, IConfiguration configuration)
    {
        await SeedRoles(roleManager);
        _ = await ConsolidateAdminRoles(userManager, roleManager);
        await SeedAdminUser(userManager, configuration);
        await SeedTestUser(userManager, configuration);
        await SeedEditorUser(userManager, configuration);
    }

    private static async Task SeedAdminUser(UserManager<ApplicationUser> userManager, IConfiguration configuration)
    {
        var adminUser = configuration["M4D_ADMIN_USER"];
        if (string.IsNullOrEmpty(adminUser) || await userManager.FindByNameAsync(adminUser) != null)
        {
            return;
        }

        var adminPassword = configuration["M4D_ADMIN_PASSWORD"];

        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            throw new Exception("M4D_ADMIN_USER and M4D_ADMIN_PASSWORD must be set in the configuration.");
        }

        var user = new ApplicationUser
        {
            UserName = adminUser, Email = $"{adminUser}@music4dance.net",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, adminPassword);

        if (result.Succeeded)
        {
            string[] roles =
            {
                DanceMusicCoreService.TagRole, DanceMusicCoreService.EditRole,
                DanceMusicCoreService.SiteAdminRole
            };

            foreach (var role in roles)
            {
                userManager.AddToRoleAsync(user, role).Wait();
            }
        }
    }

    /// <summary>
    /// A deliberately low-privilege account (no roles at all) for testing the ordinary
    /// voting/tagging path a real user hits - [Authorize]-only actions like
    /// SongController.UndoUserChanges, not the canEdit-gated bulk-edit surface. See
    /// architecture/dev-testing/contributor-test-environments.md, L1d.
    /// </summary>
    private static async Task SeedTestUser(UserManager<ApplicationUser> userManager, IConfiguration configuration)
    {
        var testUser = configuration["M4D_TEST_USER"];
        if (string.IsNullOrEmpty(testUser) || await userManager.FindByNameAsync(testUser) != null)
        {
            return;
        }

        var testPassword = configuration["M4D_TEST_PASSWORD"];

        if (string.IsNullOrWhiteSpace(testPassword))
        {
            throw new Exception("M4D_TEST_USER and M4D_TEST_PASSWORD must be set in the configuration.");
        }

        // Deliberately NOT @music4dance.net - that domain flips ApplicationUser.IsM4d/IsPseudo,
        // which would silently stop this account from exercising the real-user code path.
        var user = new ApplicationUser
        {
            UserName = testUser, Email = $"{testUser}@example.invalid",
            EmailConfirmed = true
        };
        await userManager.CreateAsync(user, testPassword);
    }

    /// <summary>
    /// Covers the canEdit-gated tag-removal/full-edit surface without handing out siteAdmin.
    /// See architecture/dev-testing/contributor-test-environments.md, L1d.
    /// </summary>
    private static async Task SeedEditorUser(UserManager<ApplicationUser> userManager, IConfiguration configuration)
    {
        var editorUser = configuration["M4D_EDITOR_USER"];
        if (string.IsNullOrEmpty(editorUser) || await userManager.FindByNameAsync(editorUser) != null)
        {
            return;
        }

        var editorPassword = configuration["M4D_EDITOR_PASSWORD"];

        if (string.IsNullOrWhiteSpace(editorPassword))
        {
            throw new Exception("M4D_EDITOR_USER and M4D_EDITOR_PASSWORD must be set in the configuration.");
        }

        var user = new ApplicationUser
        {
            UserName = editorUser, Email = $"{editorUser}@example.invalid",
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, editorPassword);

        if (result.Succeeded)
        {
            await userManager.AddToRoleAsync(user, DanceMusicCoreService.EditRole);
        }
    }

    /// <summary>
    /// Adds siteAdmin to everyone who holds a retired admin role (dbAdmin, showDiagnostics).
    /// It leaves the retired roles and their members in place, so the previous build still works
    /// if a deploy has to be rolled back; removing them is a later cleanup. Runs at every startup
    /// in every environment (and from SeedData, for hosts like the sandbox that skip startup's
    /// database step), so it also converts a database just reloaded from an older backup file.
    /// Idempotent. Returns the number of users given siteAdmin.
    /// </summary>
    public static async Task<int> ConsolidateAdminRoles(UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager)
    {
        var siteAdmin = DanceMusicCoreService.SiteAdminRole;
        if (!await roleManager.RoleExistsAsync(siteAdmin))
        {
            Check(await roleManager.CreateAsync(new IdentityRole { Name = siteAdmin }), $"create {siteAdmin}");
        }

        var converted = 0;
        foreach (var retired in DanceMusicCoreService.RetiredAdminRoles)
        {
            if (!await roleManager.RoleExistsAsync(retired))
            {
                continue;
            }

            foreach (var user in await userManager.GetUsersInRoleAsync(retired))
            {
                if (!await userManager.IsInRoleAsync(user, siteAdmin))
                {
                    Check(await userManager.AddToRoleAsync(user, siteAdmin), $"add {user.UserName} to {siteAdmin}");
                    converted += 1;
                }
            }
        }

        return converted;
    }

    /// <summary><see cref="ConsolidateAdminRoles(UserManager{ApplicationUser}, RoleManager{IdentityRole})"/> in its own scope.</summary>
    public static async Task<int> ConsolidateAdminRoles(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        return await ConsolidateAdminRoles(
            sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<RoleManager<IdentityRole>>());
    }

    // Roughly an hour of retries: long enough to outlast a database that's waking up or briefly
    // unavailable, without retrying forever against one that's genuinely broken.
    internal static readonly TimeSpan[] RoleConversionRetryDelays =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30)
    ];

    /// <summary>
    /// Runs <see cref="ConsolidateAdminRoles(IServiceProvider)"/> once. If it fails, it logs an
    /// error and keeps retrying in the background, because until it succeeds no admin can open an
    /// admin page. Never throws.
    /// </summary>
    public static async Task ConvertAdminRolesOrRetry(IServiceProvider services, ILogger logger,
        CancellationToken stopping)
    {
        Task<int> Convert() => ConsolidateAdminRoles(services);
        if (!await TryConvertAdminRoles(Convert, logger))
        {
            _ = Task.Run(() => RetryAdminRoleConversion(Convert, logger, RoleConversionRetryDelays, stopping),
                CancellationToken.None);
        }
    }

    /// <summary>Retries the conversion after each delay until it succeeds. True if it did.</summary>
    internal static async Task<bool> RetryAdminRoleConversion(Func<Task<int>> convert, ILogger logger,
        IEnumerable<TimeSpan> delays, CancellationToken stopping)
    {
        foreach (var delay in delays)
        {
            try
            {
                await Task.Delay(delay, stopping);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (await TryConvertAdminRoles(convert, logger))
            {
                return true;
            }
        }

        logger.LogCritical(
            "Gave up converting the retired admin roles to {Role}; admins can't open admin pages until the app restarts",
            DanceMusicCoreService.SiteAdminRole);
        return false;
    }

    private static async Task<bool> TryConvertAdminRoles(Func<Task<int>> convert, ILogger logger)
    {
        try
        {
            var converted = await convert();
            if (converted > 0)
            {
                // Warning, so it reaches production's file logs (Warning and above).
                logger.LogWarning("Gave {Count} user(s) the {Role} role", converted, DanceMusicCoreService.SiteAdminRole);
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Admin role conversion failed: {Error}", ex.Message);
            return false;
        }
    }

    private static void Check(IdentityResult result, string action)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Couldn't {action}: {string.Join("; ", result.Errors.Select(e => e.Description))}");
        }
    }

    private static async Task SeedRoles(RoleManager<IdentityRole> roleManager)
    {
        foreach (var roleName in DanceMusicCoreService.Roles)
        {
            if (!roleManager.RoleExistsAsync(roleName).Result)
            {
                _ = await roleManager.CreateAsync(new IdentityRole { Name = roleName });
            }
        }
    }
}
