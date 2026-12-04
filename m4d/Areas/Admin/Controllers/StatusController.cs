using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// The current admin task (AdminMonitor): where every background admin job, here and in the song,
/// playlist and shared-id controllers, lands to be watched (RedirectToAdminStatus).
/// </summary>
public class StatusController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<StatusController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Status
    public ActionResult Index()
    {
        return View(AdminMonitor.Status);
    }

    //
    // POST: /Admin/Status/Reset
    // Marks the current admin task failed, so a new one can start after one died without
    // finishing. The button is on Site Operations, which shows the task too.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult Reset()
    {
        AdminMonitor.CompleteTask(false, "Force Reset");
        TempData["Message"] = "Admin task reset.";
        return RedirectToAction(nameof(OperationsController.Index), "Operations");
    }
}
