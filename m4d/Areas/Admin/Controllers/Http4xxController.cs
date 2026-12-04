using m4d.Security;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

using System.Text;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// HTTP 4xx Errors: the URLs that drew 4xx responses (Http4xxTracker). The triage-4xx runbook
/// and the analyze-4xx skill work from the CSV export.
/// </summary>
public class Http4xxController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<Http4xxController> logger,
    ServiceHealthManager serviceHealth,
    Http4xxTracker http4xxTracker)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Http4xx[?filter=ExcludeKnownAttacks]
    // The top 100 URLs by 4xx response
    public ActionResult Index(Http4xxUrlFilter filter = Http4xxUrlFilter.All)
    {
        ViewBag.Http4xxFilter = filter;
        return View(http4xxTracker.GetStats(100, filter));
    }

    //
    // GET: /Admin/Http4xx/ExportCsv
    // Full (uncapped) list of unique 4xx URLs, excluding known scanner/exploit-probe
    // patterns (see Http4xxTracker.IsKnownAttackUrl), for offline analysis of real broken
    // links vs. attack noise.
    public ActionResult ExportCsv()
    {
        var stats = http4xxTracker.GetStats(null, Http4xxUrlFilter.ExcludeKnownAttacks);

        using var memoryStream = new MemoryStream();
        using (var writer = new StreamWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
        {
            Http4xxCsv.Write(writer, stats.TopUrls);
        }

        var dt = DateTime.Now;
        return File(
            memoryStream.ToArray(), "text/csv",
            $"4xx-urls-{dt.Year:d4}-{dt.Month:d2}-{dt.Day:d2}.csv");
    }
}
