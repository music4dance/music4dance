using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>Logging: the minimum log level, and a test message at each level</summary>
public class LoggingController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<LoggingController> logger,
    ServiceHealthManager serviceHealth,
    IOptionsMonitor<LoggerFilterOptions> loggerFilterOptions)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Logging
    public ActionResult Index()
    {
        ViewBag.CurrentLogLevel = loggerFilterOptions.CurrentValue.MinLevel;
        return View();
    }

    //
    // POST: /Admin/Logging/SetLevel
    // Changes the minimum level in memory, until the next restart
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult SetLevel(LogLevel level)
    {
        loggerFilterOptions.CurrentValue.MinLevel = level;
        TempData["Message"] = $"Log level set: {level}";
        return RedirectToAction(nameof(Index));
    }

    //
    // POST: /Admin/Logging/TestLog
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult TestLog(LogLevel level, string message = null)
    {
        message ??= $"Test log for {level}";
        var logEnabled = Logger.IsEnabled(level);

        Logger.Log(level, "Test Log via Logger: {Level} - {Message}", level, message);
        Console.WriteLine($"Test Log via Console: {level} - {message}");

        TempData["Message"] = $"Log message sent: '{message}'. LogLevel is enabled = {logEnabled}";
        return RedirectToAction(nameof(Index));
    }
}
