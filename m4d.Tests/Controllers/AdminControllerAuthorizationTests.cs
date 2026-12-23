using m4d.Areas.Admin.Controllers;
using m4d.Controllers;

using m4dModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using System.Reflection;

namespace m4d.Tests.Controllers;

/// <summary>
/// Every controller in the Admin area derives from AdminControllerBase, which requires siteAdmin.
/// These tests keep that the only way in: nothing in the area may skip the base class, allow
/// anonymous access, or name a different role.
/// </summary>
[TestClass]
public class AdminControllerAuthorizationTests
{
    // By namespace or by [Area("Admin")], so a controller that names the area from elsewhere is
    // checked too (and fails EveryAreaControllerDerivesFromTheBase unless it uses the base)
    private static List<Type> AreaControllers =>
        [.. typeof(AdminControllerBase).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t)
                && !t.IsAbstract
                && (t.Namespace == typeof(AdminControllerBase).Namespace
                    || t.GetCustomAttribute<AreaAttribute>(inherit: true)?.RouteValue == "Admin"))];

    private static IEnumerable<MethodInfo> Actions =>
        AreaControllers.SelectMany(t => t
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null));

    private static string NameOf(MethodInfo action) =>
        $"{action.DeclaringType!.Name}.{action.Name}";

    [TestMethod]
    public void TheAreaHasItsControllers()
    {
        Assert.IsTrue(AreaControllers.Count > 10, "Found too few controllers in the Admin area");
    }

    [TestMethod]
    public void BaseClassRequiresSiteAdmin()
    {
        var authorize = typeof(AdminControllerBase).GetCustomAttribute<AuthorizeAttribute>();
        Assert.AreEqual(DanceMusicCoreService.SiteAdminRole, authorize?.Roles);

        var area = typeof(AdminControllerBase).GetCustomAttribute<AreaAttribute>();
        Assert.AreEqual("Admin", area?.RouteValue);
    }

    [TestMethod]
    public void EveryAreaControllerDerivesFromTheBase()
    {
        var strays = AreaControllers
            .Where(t => !typeof(AdminControllerBase).IsAssignableFrom(t))
            .Select(t => t.Name)
            .ToList();

        Assert.AreEqual(0, strays.Count,
            $"Admin area controllers that don't derive from AdminControllerBase: {string.Join(", ", strays)}");
    }

    [TestMethod]
    public void NothingInTheAreaAllowsAnonymous()
    {
        var anonymous = AreaControllers.Cast<MemberInfo>().Concat(Actions)
            .Where(m => m.GetCustomAttribute<AllowAnonymousAttribute>() != null)
            .Select(m => m is Type t ? t.Name : NameOf((MethodInfo)m))
            .ToList();

        Assert.AreEqual(0, anonymous.Count, $"Anonymous admin actions: {string.Join(", ", anonymous)}");
    }

    /// <summary>
    /// An [Authorize] on an action adds to the base class's, so it can only narrow access, but
    /// a different role there almost certainly means a mistake.
    /// </summary>
    [TestMethod]
    public void NoActionNamesAnotherRole()
    {
        var others = AreaControllers.Cast<MemberInfo>().Concat(Actions)
            .Where(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false)
                .Any(a => !string.IsNullOrEmpty(a.Roles) && a.Roles != DanceMusicCoreService.SiteAdminRole))
            .Select(m => m is Type t ? t.Name : NameOf((MethodInfo)m))
            .ToList();

        Assert.AreEqual(0, others.Count, $"Admin actions naming another role: {string.Join(", ", others)}");
    }

    /// <summary>
    /// Actions that change site-wide state or data must not be reachable by a GET, or a link or
    /// image on another site could trigger them in a signed-in admin's browser.
    /// </summary>
    [TestMethod]
    [DataRow(typeof(OperationsController), nameof(OperationsController.ToggleTestKeys))]
    [DataRow(typeof(OperationsController), nameof(OperationsController.ClearSongCache))]
    [DataRow(typeof(OperationsController), nameof(OperationsController.ReloadDances))]
    [DataRow(typeof(OperationsController), nameof(OperationsController.UpdateSitemap))]
    [DataRow(typeof(OperationsController), nameof(OperationsController.UpdateWarning))]
    [DataRow(typeof(OperationsController), nameof(OperationsController.ExportFallbacks))]
    [DataRow(typeof(StatusController), nameof(StatusController.Reset))]
    [DataRow(typeof(SearchIndexController), nameof(SearchIndexController.SetActive))]
    [DataRow(typeof(SearchIndexController), nameof(SearchIndexController.Reset))]
    [DataRow(typeof(SearchIndexController), nameof(SearchIndexController.Update))]
    [DataRow(typeof(SearchIndexController), nameof(SearchIndexController.Clone))]
    [DataRow(typeof(SearchIndexController), nameof(SearchIndexController.ReloadAllSongs))]
    [DataRow(typeof(SearchIndexController), nameof(SearchIndexController.AddFields))]
    [DataRow(typeof(BackupsController), nameof(BackupsController.ReloadDatabase))]
    [DataRow(typeof(BackupsController), nameof(BackupsController.LoadIndex))]
    [DataRow(typeof(BackupsController), nameof(BackupsController.LoadUsage))]
    [DataRow(typeof(BackupsController), nameof(BackupsController.LoadUsageFromAppData))]
    [DataRow(typeof(CatalogJobsController), nameof(CatalogJobsController.Artists))]
    [DataRow(typeof(CatalogJobsController), nameof(CatalogJobsController.SeasonalCleanup))]
    [DataRow(typeof(UploadCatalogController), nameof(UploadCatalogController.Commit))]
    [DataRow(typeof(UploadCatalogController), nameof(UploadCatalogController.Preview))]
    [DataRow(typeof(UploadCatalogController), nameof(UploadCatalogController.CommitPreview))]
    [DataRow(typeof(SongsController), nameof(SongsController.ModifyBySearch))]
    [DataRow(typeof(SongsController), nameof(SongsController.RefreshBySearch))]
    [DataRow(typeof(TrafficController), nameof(TrafficController.ToggleRateLimitLogging))]
    [DataRow(typeof(MemoryController), nameof(MemoryController.CaptureGcSnapshot))]
    [DataRow(typeof(MemoryController), nameof(MemoryController.ForceGarbageCollection))]
    [DataRow(typeof(MemoryController), nameof(MemoryController.CreateDump))]
    [DataRow(typeof(MemoryController), nameof(MemoryController.DeleteDump))]
    [DataRow(typeof(MemoryController), nameof(MemoryController.DeleteAllDumps))]
    [DataRow(typeof(LoggingController), nameof(LoggingController.SetLevel))]
    [DataRow(typeof(LoggingController), nameof(LoggingController.TestLog))]
    [DataRow(typeof(DiagnosticsController), nameof(DiagnosticsController.ThrowException))]
    [DataRow(typeof(DiagnosticsController), nameof(DiagnosticsController.ExpireMySpotifyConnection))]
    [DataRow(typeof(RankedSearchController), nameof(RankedSearchController.Clear))]
    public void GlobalStateActionsArePostWithAntiforgery(Type controller, string name)
    {
        var action = controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Single(m => m.Name == name);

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
        var types = typeof(AdminControllerBase).Assembly.GetTypes()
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

    /// <summary>The cache-clearing action on the Users page and the Usage Log pages' cooldown reset</summary>
    [TestMethod]
    [DataRow(typeof(ApplicationUsersController), "ClearCache")]
    [DataRow(typeof(UsageLogController), "ResetCooldown")]
    public void StateResetIsPostWithAntiforgery(Type controller, string name)
    {
        var action = controller.GetMethod(name)!;

        Assert.IsNotNull(action.GetCustomAttribute<HttpPostAttribute>(), $"{controller.Name}.{name} must be [HttpPost]");
        Assert.IsNotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(),
            $"{controller.Name}.{name} must validate the antiforgery token");
    }

    [TestMethod]
    public void ActivityLogRequiresARole()
    {
        var authorize = typeof(ActivityLogController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.IsFalse(string.IsNullOrEmpty(authorize?.Roles), "ActivityLogController must require a role");
    }
}
