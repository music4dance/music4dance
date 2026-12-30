using m4d.Configuration;
using m4d.Controllers;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using m4dModels;
using m4dModels.Utilities;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

using System.Text;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// Site Operations: things that act on the running site. The update banner, the dance stats and
/// sitemap caches, the cold-start fallback snapshots, test keys, and the current admin task.
/// </summary>
public class OperationsController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<OperationsController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/Operations
    public ActionResult Index()
    {
        return View(AdminMonitor.Status);
    }

    //
    // POST: /Admin/Operations/UpdateWarning
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult UpdateWarning(
        [FromServices] UpdateMessageService updateMessage, string message = null, bool persist = false)
    {
        if (!updateMessage.Set(message?.CleanWhitespace(), persist, User.Identity?.Name))
        {
            TempData["ErrorMessage"] =
                "Couldn't save the update message, so it shows on this instance only and won't survive a restart. See the log for details.";
        }
        return RedirectToAction(nameof(Index));
    }

    //
    // POST: /Admin/Operations/ClearSongCache
    // Rebuilds the dance stats from the search index (reloadFromStore) or from the cached file
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> ClearSongCache(bool reloadFromStore = true)
    {
        ViewBag.Name = "ClearSongCache";

        await DanceStatsManager.ClearCache(Database, reloadFromStore);
        ClearJsonCache();
        UsersController.ClearCache();

        ViewBag.Success = true;
        ViewBag.Message = "Cache was cleared";

        return View("Results");
    }

    //
    // POST: /Admin/Operations/ReloadDances
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> ReloadDances()
    {
        ViewBag.Name = "ReloadDances";

        await DanceStatsManager.ReloadDances(Database);

        ViewBag.Success = true;
        ViewBag.Message = "Dances were loaded";

        return View("Results");
    }

    //
    // POST: /Admin/Operations/ExportFallbacks
    //
    // Writes the checked-in cold-start snapshots under ClientApp/src/assets/content:
    //   dance-environment-fallback.json - the current in-memory dance stats (DanceStatsManager.Instance),
    //                                     with the users in its songs anonymized, since the file is
    //                                     public
    //   artist-index-fallback.json      - an artist index built fresh from the search index, not the
    //                                     one ArtistIndexCache holds, which may have been read back
    //                                     from the old fallback itself
    // Run ClearSongCache?reloadFromStore=true first against a production-like DB/index so the
    // snapshots reflect the real catalog, not a sparse local dev dataset.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult> ExportFallbacks([FromServices] IWebHostEnvironment environment)
    {
        ViewBag.Name = "ExportFallbacks";

        var content = Path.Combine(environment.ContentRootPath, "ClientApp", "src", "assets", "content");
        var dancePath = Path.Combine(content, "dance-environment-fallback.json");
        var artistPath = Path.Combine(content, "artist-index-fallback.json");

        var missing = new[] { dancePath, artistPath }.Where(p => !System.IO.File.Exists(p)).ToList();
        if (missing.Count > 0)
        {
            ViewBag.Success = false;
            ViewBag.Message = $"Fallback snapshot not found at {string.Join(", ", missing)}";
            return View("Results");
        }

        // Doesn't throw when the database is down: it answers with whatever users it already had
        var users = await UserMapper.GetUserNameDictionary(UserManager, ServiceHealth);
        if (users.Count == 0)
        {
            ViewBag.Success = false;
            ViewBag.Message = "The users couldn't be loaded to anonymize the songs; no snapshots were written";
            return View("Results");
        }

        ArtistIndex artists;
        try
        {
            artists = await ArtistIndex.BuildAsync(SongIndex.StreamSongArtistsAsync(CruftFilter.NoCruft));
        }
        catch (Exception ex)
        {
            ViewBag.Success = false;
            ViewBag.Message = $"Failed to build the artist index: {ex.Message}";
            return View("Results");
        }

        // An index mid-rebuild answers with no songs rather than failing; a blank fallback would
        // leave a fresh deploy with no artist pages, so refuse it rather than write it.
        if (artists.Count == 0)
        {
            ViewBag.Success = false;
            ViewBag.Message = "The artist index came back empty; no snapshots were written";
            return View("Results");
        }

        try
        {
            System.IO.File.WriteAllText(dancePath,
                UserMapper.AnonymizeDanceStats(DanceStatsManager.Instance.SaveToJson(), users), Encoding.UTF8);
            // Indented with a trailing newline: prettier owns the format of files under src/
            System.IO.File.WriteAllText(artistPath, artists.SaveToJson(Newtonsoft.Json.Formatting.Indented) + "\n");
            ViewBag.Success = true;
            ViewBag.Message = $"Wrote dance stats snapshot to {dancePath} and " +
                $"{artists.Count:N0} artists to {artistPath}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewBag.Success = false;
            ViewBag.Message = $"Failed to write the fallback snapshots: {ex.Message}";
        }

        return View("Results");
    }

    //
    // POST: /Admin/Operations/UpdateSitemap
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult UpdateSitemap([FromServices] IFileProvider fileProvider,
        [FromServices] AppDataPaths appDataPaths)
    {
        SiteMapInfo.ReloadCategories(fileProvider, appDataPaths.AppData, Logger);

        return RedirectToAction("SiteMap", "Home", new { area = "" });
    }

    //
    // POST: /Admin/Operations/ToggleTestKeys
    [HttpPost]
    [ValidateAntiForgeryToken]
    public ActionResult ToggleTestKeys()
    {
        GlobalState.UseTestKeys = !GlobalState.UseTestKeys;
        return RedirectToAction(nameof(Index));
    }
}
