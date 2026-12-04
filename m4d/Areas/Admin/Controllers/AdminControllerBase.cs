using m4d.Controllers;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// The base of every controller in the Admin area (architecture/users-admin/admin-pages.md). It
/// puts them under /Admin and requires siteAdmin for every action, so a new admin page can't
/// forget the role. AdminControllerAuthorizationTests checks that every controller in the area
/// derives from it.
/// </summary>
[Area("Admin")]
[Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
public abstract class AdminControllerBase(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger logger, ServiceHealthManager serviceHealth)
    : DanceMusicController(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
}
