using m4d.Security;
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
/// Traffic &amp; Security: rate limiting, the crawler throttle, Meta short-circuits, sign-in
/// attempts and bot hits (architecture/security/bot-and-abuse-defense.md).
/// </summary>
public class TrafficController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<TrafficController> logger,
    ServiceHealthManager serviceHealth,
    AuthenticationTracker authTracker,
    RateLimitingTracker rateLimitingTracker)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Traffic
    public ActionResult Index()
    {
        ViewBag.AuthStats = authTracker.GetStats();
        ViewBag.RateLimitStats = rateLimitingTracker.GetStats();
        ViewBag.BotReport = SpiderManager.CreateBotReport();
        return View();
    }

    //
    // GET: /Admin/Traffic/IpDetail?ip=...
    // Every rate-limiting event the tracker holds for one IP
    public ActionResult IpDetail(string ip)
    {
        if (string.IsNullOrEmpty(ip))
        {
            return RedirectToAction(nameof(Index));
        }

        ViewBag.IpAddress = ip;
        ViewBag.Events = rateLimitingTracker.GetEventsForIp(ip);
        return View();
    }

    //
    // POST: /Admin/Traffic/ToggleRateLimitLogging
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult ToggleRateLimitLogging()
    {
        GlobalState.RateLimitLogging = !GlobalState.RateLimitLogging;
        TempData["Message"] = $"Rate limit logging is now {(GlobalState.RateLimitLogging ? "ON" : "OFF")}";
        return RedirectToAction(nameof(Index));
    }
}
