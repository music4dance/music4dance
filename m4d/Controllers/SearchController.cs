using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using Microsoft.FeatureManagement;

namespace m4d.Controllers;

public class SearchController : DanceMusicController
{
    public SearchController(
        DanceMusicContext context, UserManager<ApplicationUser> userManager,
        ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
        IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
        IFeatureManagerSnapshot featureManager, ILogger<SearchController> logger,
        ServiceHealthManager serviceHealth) :
        base(context, userManager, searchService, danceStatsManager, configuration,
            fileProvider, backroundTaskQueue, featureManager, logger, serviceHealth)
    {
        //HelpPage = "song-list";
    }

    // GET: Search
    public async Task<IActionResult> Index([FromServices] ArtistIndexCache artistIndexCache, string search)
    {
        // Current, not GetAsync: an artist link is a nicety, not worth holding the page for a build.
        // Crawlers skip it - Current starts a build when there's no fresh snapshot, and a crawler
        // sweeping /search shouldn't be what sets one off for a link it has no use for.
        var artist = !string.IsNullOrWhiteSpace(search) &&
            !SpiderManager.CheckAnySpiders(Request.Headers[HeaderNames.UserAgent], Configuration) &&
            await FeatureManager.IsEnabledAsync(FeatureFlags.ArtistIndex)
                ? artistIndexCache.Current(Database)?.Find(search)?.Name
                : null;

        return Vue3(
            "music4dance search results", "music4dance search results", "search",
            new SiteSearchModel(search, artist), danceEnvironment: true);
    }
}
