using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.ViewModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Controllers;

[Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
public class ActivityLogController : DanceMusicController
{
    public ActivityLogController(
        DanceMusicContext context, UserManager<ApplicationUser> userManager,
        ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
        IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
        IFeatureManagerSnapshot featureManager, ILogger<ActivityLogController> logger,
        ServiceHealthManager serviceHealth, IMemoryCache cache) :
        base(context, userManager, searchService, danceStatsManager, configuration,
            fileProvider, backroundTaskQueue, featureManager, logger, serviceHealth)
    {
        _cache = cache;
        // No admin help page exists, so the page shows no help link.
        HelpPage = null;
    }

    private const int ActivityLogPageSize = 100;

    // The set of Action values barely changes, and Action is an unindexed nvarchar(max), so a
    // SELECT DISTINCT on every page load would scan the whole table; cache it instead.
    private const string ActionTypesCacheKey = "ActivityLog.ActionTypes";
    private static readonly TimeSpan ActionTypesCacheLifetime = TimeSpan.FromHours(1);

    private readonly IMemoryCache _cache;

    // GET: ActivityLogs
    // `type` filters on the Action column (`action` itself is a reserved route value);
    // `user` filters on the exact user name.
    public IActionResult Index(int page = 1, string type = null, string user = null)
    {
        type = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
        user = string.IsNullOrWhiteSpace(user) ? null : user.Trim();
        page = Math.Max(1, page);

        IQueryable<ActivityLog> filtered = Database.Context.ActivityLog;
        if (type != null)
        {
            filtered = filtered.Where(l => l.Action == type);
        }

        if (user != null)
        {
            filtered = filtered.Where(l => l.User.UserName == user);
        }

        var totalCount = filtered.Count();
        var totalPages = (int)Math.Ceiling((double)totalCount / ActivityLogPageSize);
        page = Math.Min(page, Math.Max(1, totalPages));
        var entries = filtered
            .OrderByDescending(l => l.Date)
            .Include(a => a.User)
            .Skip((page - 1) * ActivityLogPageSize)
            .Take(ActivityLogPageSize)
            .AsEnumerable()
            .Select(item => new ActivityLogEntry
            {
                Id = item.Id,
                Date = item.Date,
                UserName = item.User?.UserName,
                Action = item.Action,
                Details = item.Details,
            })
            .ToList();

        var actionTypes = _cache.GetOrCreate(ActionTypesCacheKey, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ActionTypesCacheLifetime;
            return Database.Context.ActivityLog
                .Select(l => l.Action)
                .Where(a => a != null)
                .Distinct()
                .OrderBy(a => a)
                .ToList();
        });

        var viewModel = new ActivityLogPageModel
        {
            Entries = entries,
            Page = page,
            TotalPages = totalPages,
            TotalCount = totalCount,
            ActionType = type,
            UserName = user,
            ActionTypes = actionTypes,
        };

        return Vue3("Activity Log", "Admin: Activity log", "activity-log", viewModel);
    }
}
