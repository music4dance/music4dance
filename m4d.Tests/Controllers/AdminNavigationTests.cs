using m4d.Controllers;
using m4d.ViewModels;

using m4dModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

using System.Reflection;
using System.Text.RegularExpressions;

namespace m4d.Tests.Controllers;

/// <summary>
/// The admin menu and the admin index both render ClientApp/src/config/adminNav.ts. These tests
/// keep that file honest from the server side: its sections must match AdminSection (which the
/// Razor breadcrumbs use), and every admin page the server has must be listed there, so a new
/// page can't be added to one place and forgotten in another.
/// </summary>
[TestClass]
public partial class AdminNavigationTests
{
    /// <summary>
    /// siteAdmin GET actions that need no arguments but aren't pages to list: downloads, actions
    /// that change state and redirect, and pages reached from a listed page.
    /// Entries are paths as they'd appear in an href: "/Controller/Action", or
    /// "/Area/Controller/Action" for the Admin area.
    /// </summary>
    private static readonly HashSet<string> NotAPage = new(StringComparer.OrdinalIgnoreCase)
    {
        // The admin index itself
        "/Admin",

        // Pages reached from a listed page
        "/Admin/Status",
        "/ApplicationUsers/Create",
        "/ApplicationUsers/DeleteUnconfirmed",
        "/ApplicationUsers/Merge",
        "/ApplicationUsers/VotingResults",
        "/Offers/Create",
        "/PlayList/BulkCreate",
        "/PlayList/Create",
        "/SharedIds/Preview",
        "/Tag/Facets",
        "/UsageLog/DayLog",
        "/UsageLog/Pages",

        // Downloads
        "/Admin/Backups/BackupDatabase",
        "/Admin/Backups/BackupIndex",
        "/Admin/Http4xx/ExportCsv",

        // OAuth round trip for the Spotify service account page
        "/Admin/SpotifyServiceAccount/Connect",
        "/Admin/SpotifyServiceAccount/Callback",

        // Actions that do something and redirect or report
        "/PlayList/RestoreAll",
        "/PlayList/UpdateAll",

        // Song list admin footer batch jobs, which act on the current search
        "/Song/BatchCleanService",
        "/Song/BatchCleanupProperties",
        "/Song/BatchEchoNest",
        "/Song/BatchISRC",
        "/Song/BatchISRCApple",
        "/Song/BatchReloadSongs",
        "/Song/BatchSamples",
        "/Song/BatchValidateTempo",
        "/Song/CheckProperties",
    };

    private static string ReadAdminNav()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var path = Path.Combine(dir.FullName, "m4d", "ClientApp", "src", "config", "adminNav.ts");
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
            dir = dir.Parent;
        }
        Assert.Fail("Couldn't find m4d/ClientApp/src/config/adminNav.ts above the test directory");
        return null;
    }

    [GeneratedRegex("""key: "([^"]+)",\s*title: "([^"]+)",""")]
    private static partial Regex SectionPattern();

    [GeneratedRegex("""href: "([^"]+)",""")]
    private static partial Regex HrefPattern();

    private static string PathOf(string href)
    {
        var path = href.Split('?', '#')[0].TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    [TestMethod]
    public void SectionsMatchAdminSection()
    {
        var sections = SectionPattern().Matches(ReadAdminNav())
            .Select(m => $"{m.Groups[1].Value}: {m.Groups[2].Value}")
            .ToList();
        var expected = AdminSection.All.Select(s => $"{s.Key}: {s.Title}").ToList();

        CollectionAssert.AreEqual(expected, sections,
            "adminNav.ts sections: " + string.Join(", ", sections));
    }

    [TestMethod]
    public void EveryAdminPageIsInAdminNav()
    {
        var listed = HrefPattern().Matches(ReadAdminNav())
            .Select(m => PathOf(m.Groups[1].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.IsTrue(listed.Count > 10, "Found too few hrefs in adminNav.ts");

        var pages = AdminPageActions().ToList();
        Assert.IsTrue(pages.Count > 10, "Found too few admin page actions");

        var missing = pages
            .Where(p => !listed.Contains(p) && !NotAPage.Contains(p))
            .ToList();
        Assert.AreEqual(0, missing.Count,
            "Add these admin pages to ClientApp/src/config/adminNav.ts, or to NotAPage if they "
            + "aren't pages to list: " + string.Join(", ", missing));
    }

    [TestMethod]
    public void NotAPageEntriesStillExist()
    {
        var pages = AdminPageActions().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = NotAPage.Where(p => !pages.Contains(p)).ToList();
        Assert.AreEqual(0, stale.Count, "Remove these from NotAPage: " + string.Join(", ", stale));
    }

    /// <summary>
    /// The paths of every GET action, on any MVC controller, that only siteAdmin can reach and
    /// that can be opened without arguments.
    /// </summary>
    private static IEnumerable<string> AdminPageActions()
    {
        var controllers = typeof(DanceMusicController).Assembly.GetTypes()
            .Where(t => typeof(Controller).IsAssignableFrom(t) && !t.IsAbstract
                && t.GetCustomAttribute<RouteAttribute>() == null);

        foreach (var controller in controllers)
        {
            var name = controller.Name[..^"Controller".Length];
            // An area's HomeController is the area's index: /Admin, not /Admin/Home
            var area = controller.GetCustomAttribute<AreaAttribute>()?.RouteValue;
            var prefix = area == null ? $"/{name}" : name == "Home" ? $"/{area}" : $"/{area}/{name}";
            var classRoles = Roles(controller.GetCustomAttributes<AuthorizeAttribute>());

            var actions = controller
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName
                    && m.GetCustomAttribute<NonActionAttribute>() == null);

            foreach (var action in actions)
            {
                var verbs = action.GetCustomAttributes<HttpMethodAttribute>().ToList();
                if (verbs.Count > 0 && !verbs.Any(v => v.HttpMethods.Contains("GET")))
                {
                    continue;
                }
                if (action.GetCustomAttribute<AllowAnonymousAttribute>() != null)
                {
                    continue;
                }

                var roles = Roles(action.GetCustomAttributes<AuthorizeAttribute>());
                if (roles.Count == 0)
                {
                    roles = classRoles;
                }
                if (roles.Count != 1 || roles[0] != DanceMusicCoreService.SiteAdminRole)
                {
                    continue;
                }

                if (!action.GetParameters().All(p => p.IsOptional
                    || p.GetCustomAttribute<FromServicesAttribute>() != null))
                {
                    continue;
                }

                var actionName = action.GetCustomAttribute<ActionNameAttribute>()?.Name ?? action.Name;
                yield return actionName == "Index" ? prefix : $"{prefix}/{actionName}";
            }
        }
    }

    private static List<string> Roles(IEnumerable<AuthorizeAttribute> attributes) =>
        [.. attributes
            .SelectMany(a => (a.Roles ?? string.Empty)
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct()];
}
