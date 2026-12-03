using m4d.Controllers;

using m4dModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using System.Reflection;

namespace m4d.Tests.Controllers;

/// <summary>
/// AdminController is [Authorize] at the class level, so a single [AllowAnonymous] on an action
/// silently opens that action to everyone. Every action should also name the role it needs, since
/// the class-level attribute alone admits any signed-in user.
/// </summary>
[TestClass]
public class AdminControllerAuthorizationTests
{
    private static IEnumerable<MethodInfo> Actions =>
        typeof(AdminController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null);

    [TestMethod]
    public void NoActionAllowsAnonymous()
    {
        var anonymous = Actions
            .Where(m => m.GetCustomAttribute<AllowAnonymousAttribute>() != null)
            .Select(m => m.Name)
            .ToList();

        Assert.AreEqual(0, anonymous.Count, $"Anonymous admin actions: {string.Join(", ", anonymous)}");
    }

    [TestMethod]
    public void EveryActionRequiresARole()
    {
        var unroled = Actions
            .Where(m => m.GetCustomAttributes<AuthorizeAttribute>().All(a => string.IsNullOrEmpty(a.Roles)))
            .Select(m => m.Name)
            .Distinct()
            .ToList();

        Assert.AreEqual(0, unroled.Count, $"Admin actions without a role: {string.Join(", ", unroled)}");
    }

    /// <summary>
    /// Actions that change site-wide state or data must not be reachable by a GET, or a link or
    /// image on another site could trigger them in a signed-in admin's browser.
    /// </summary>
    [TestMethod]
    [DataRow(nameof(AdminController.ToggleTestKeys))]
    [DataRow(nameof(AdminController.SetLogLevel))]
    [DataRow(nameof(AdminController.SetSearchIdx))]
    [DataRow(nameof(AdminController.ResetSearchIdx))]
    [DataRow(nameof(AdminController.UpdateSearchIdx))]
    [DataRow(nameof(AdminController.CloneIdx))]
    [DataRow(nameof(AdminController.ClearSongCache))]
    [DataRow(nameof(AdminController.ReloadDances))]
    [DataRow(nameof(AdminController.UpdateSitemap))]
    [DataRow(nameof(AdminController.ResetAdmin))]
    [DataRow(nameof(AdminController.UpdateWarning))]
    [DataRow(nameof(AdminController.ExportFallbacks))]
    [DataRow(nameof(AdminController.ToggleRateLimitLogging))]
    [DataRow(nameof(AdminController.CaptureGcSnapshot))]
    [DataRow(nameof(AdminController.ForceGarbageCollection))]
    [DataRow(nameof(AdminController.CreateMemoryDump))]
    [DataRow(nameof(AdminController.DeleteDump))]
    [DataRow(nameof(AdminController.DeleteAllDumps))]
    [DataRow(nameof(AdminController.TestLog))]
    [DataRow(nameof(AdminController.ThrowException))]
    [DataRow(nameof(AdminController.ExpireMySpotifyConnection))]
    public void GlobalStateActionsArePostWithAntiforgery(string name)
    {
        var action = Actions.Single(m => m.Name == name);

        Assert.IsNotNull(action.GetCustomAttribute<HttpPostAttribute>(), $"{name} must be [HttpPost]");
        Assert.IsNull(action.GetCustomAttribute<HttpGetAttribute>(), $"{name} must not accept GET");
        Assert.IsNotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(),
            $"{name} must validate the antiforgery token");
    }

    /// <summary>
    /// dbAdmin and showDiagnostics were merged into siteAdmin. They only stay in the database so a
    /// rollback to the previous build works, and will be removed, so an [Authorize] that still
    /// names one would eventually lock everyone out of that action.
    /// </summary>
    [TestMethod]
    public void NoAuthorizeNamesARetiredRole()
    {
        var types = typeof(AdminController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t)
                || typeof(Microsoft.AspNetCore.Mvc.RazorPages.PageModel).IsAssignableFrom(t))
            .ToList();
        Assert.IsTrue(types.Count > 10, "Found no controllers to check");

        var offenders = types
            .SelectMany(t => new MemberInfo[] { t }.Concat(
                t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)))
            .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>()
                .Where(a => (a.Roles ?? "").Split(',').Select(r => r.Trim())
                    .Any(r => DanceMusicCoreService.RetiredAdminRoles.Contains(r)))
                .Select(_ => m is Type t ? t.Name : $"{m.DeclaringType!.Name}.{m.Name}"))
            .Distinct()
            .ToList();

        Assert.AreEqual(0, offenders.Count, $"[Authorize] names a retired role: {string.Join(", ", offenders)}");
    }

    /// <summary>The cache-clearing actions on the Users and Usage Log pages</summary>
    [TestMethod]
    [DataRow(typeof(ApplicationUsersController))]
    [DataRow(typeof(UsageLogController))]
    public void ClearCacheIsPostWithAntiforgery(Type controller)
    {
        var action = controller.GetMethod("ClearCache")!;

        Assert.IsNotNull(action.GetCustomAttribute<HttpPostAttribute>(), $"{controller.Name}.ClearCache must be [HttpPost]");
        Assert.IsNotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(),
            $"{controller.Name}.ClearCache must validate the antiforgery token");
    }

    [TestMethod]
    public void ActivityLogRequiresARole()
    {
        var authorize = typeof(ActivityLogController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.IsFalse(string.IsNullOrEmpty(authorize?.Roles), "ActivityLogController must require a role");
    }
}
