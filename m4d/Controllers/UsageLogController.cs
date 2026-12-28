using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

namespace m4d.Controllers;

public class UsageModel
{
    public DateTime LastUpdate { get; set; }
    public List<UsageSummary> Summaries { get; set; }
    public BotFilter BotFilter { get; set; }
    public int Days { get; set; }
    public bool AllowAll { get; set; }
    public string Notice { get; set; }
}

public class PageSummary
{
    public string Page { get; set; }
    public int UniqueUsers { get; set; }
    public DateTimeOffset MinDate { get; set; }
    public DateTimeOffset MaxDate { get; set; }
    public int Hits { get; set; }
}

public enum PageType
{
    All,
    Songs,
    Other
}

public enum UserHitFilter
{
    All,
    SingleHit,
    MultiHit
}

public enum BotFilter
{
    All,
    ExcludeBots,
    BotsOnly
}

public class PageUsageModel
{
    public DateTime LastUpdate { get; set; }
    public List<PageSummary> Summaries { get; set; }
    public bool UseBaseUrl { get; set; }
    public UserHitFilter UserHitFilter { get; set; }
    public PageType PageType { get; set; }
    public BotFilter BotFilter { get; set; }
    public int Days { get; set; }
    public bool AllowAll { get; set; }
    public string Notice { get; set; }
}

// Internal usage reporting only: admin-only. Every query reads a date window of the table (an Id
// range found from the Date index by UsageLogWindow), never all of it, except "all" outside
// Production.
[Authorize(Roles = DanceMusicCoreService.SiteAdminRole)]
public class UsageLogController : DanceMusicController
{
    // A runaway query should fail fast rather than hold one of the database's few workers.
    private const int CommandTimeoutSeconds = 60;

    // Guards against piling up concurrent/repeated runs of the summary queries - a prior failure
    // (e.g. a timeout) blocks retries for a cooldown period instead of every request re-running it.
    private static readonly Lock s_refreshLock = new();
    private static bool s_isRefreshing;
    private static DateTime s_retryAfterUtc = DateTime.MinValue;
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromMinutes(15);

    /// <summary>
    /// SQL WHERE clause fragment to filter bot traffic by UserAgent, from the shared list.
    /// </summary>
    /// <param name="filter">The bot filter to apply</param>
    /// <param name="columnPrefix">Optional table alias prefix (e.g., "u." for aliased queries)</param>
    private static string GetBotFilterSql(BotFilter filter, string columnPrefix = "")
    {
        var column = $"{columnPrefix}[UserAgent]";
        return filter switch
        {
            BotFilter.ExcludeBots => BotUserAgents.SqlFilter(botsOnly: false, column),
            BotFilter.BotsOnly => BotUserAgents.SqlFilter(botsOnly: true, column),
            _ => ""
        };
    }

    public UsageLogController(
        DanceMusicContext context, UserManager<ApplicationUser> userManager,
        ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
        IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
        IFeatureManagerSnapshot featureManager, ILogger<UsageLogController> logger,
        ServiceHealthManager serviceHealth) :
        base(context, userManager, searchService, danceStatsManager, configuration,
            fileProvider, backroundTaskQueue, featureManager, logger, serviceHealth)
    {
        HelpPage = "song-list";
        context.Database.SetCommandTimeout(CommandTimeoutSeconds);
    }

    // Everything is allowed only where the table is a local copy.
    private bool AllowAll =>
        !HttpContext.RequestServices.GetRequiredService<IWebHostEnvironment>().IsProduction();

    /// <summary>
    /// The window as SQL: "WHERE Id >= @lo AND Date >= @from" (with the given alias prefix) and
    /// its parameters, or "WHERE 1=1" and none for everything. Parameters can't be shared between
    /// commands, so call it once per query.
    /// </summary>
    private async Task<(string Where, SqlParameter[] Parameters)> WindowSql(int days, string prefix = "")
    {
        var from = UsageLogWindow.Start(days, DateTimeOffset.UtcNow);
        if (from == null)
        {
            return ("WHERE 1=1", []);
        }

        var lo = await WindowStart(from.Value);
        return ($"WHERE {prefix}[Id] >= @lo AND {prefix}[Date] >= @from",
            [new SqlParameter("@lo", lo), new SqlParameter("@from", from.Value)]);
    }

    private async Task<IQueryable<UsageLog>> Windowed(int days)
    {
        IQueryable<UsageLog> log = Context.UsageLog;
        var from = UsageLogWindow.Start(days, DateTimeOffset.UtcNow);
        if (from == null)
        {
            return log;
        }

        var lo = await WindowStart(from.Value);
        var start = from.Value;
        return log.Where(l => l.Id >= lo && l.Date >= start);
    }

    // The first Id in the window, or past every Id when it's empty.
    private async Task<long> WindowStart(DateTimeOffset from) =>
        (await UsageLogWindow.IdRange(Context, from))?.Lo ?? long.MaxValue;

    /// <summary>
    /// Runs a summary query unless one is already running or one failed within the cooldown, in
    /// which case it returns null and the reason.
    /// </summary>
    private static async Task<(List<T> Rows, string Notice)> Guarded<T>(Func<Task<List<T>>> query)
    {
        lock (s_refreshLock)
        {
            if (s_isRefreshing)
            {
                return (null, "Another usage query is running; try again in a minute.");
            }

            if (DateTime.UtcNow < s_retryAfterUtc)
            {
                return (null,
                    $"A usage query failed recently; queries are paused until {s_retryAfterUtc:u}. " +
                    "Try a shorter window, or Retry Now.");
            }

            s_isRefreshing = true;
        }

        try
        {
            return (await query(), null);
        }
        catch
        {
            lock (s_refreshLock)
            {
                s_retryAfterUtc = DateTime.UtcNow.Add(RetryCooldown);
            }

            throw;
        }
        finally
        {
            lock (s_refreshLock)
            {
                s_isRefreshing = false;
            }
        }
    }

    // GET: UsageLogs
    // Defaults: last 30 days, Exclude Bots
    public async Task<IActionResult> Index(
        BotFilter botFilter = BotFilter.ExcludeBots, int days = UsageLogWindow.DefaultDays)
    {
        var allowAll = AllowAll;
        days = UsageLogWindow.Normalize(days, allowAll);

        var (rows, notice) = await Guarded(async () =>
        {
            var (where, parameters) = await WindowSql(days);
            // One row per user, or per UsageId that never signed in. A signed-out hit counts for
            // the user with the most hits on the same UsageId, unless the UsageId is one that many
            // visitors share. The minimum applies to the combined count.
            // Parts is the only read of the table; the later steps work on its groups.
            var sql = $"""
                WITH Parts AS (
                    SELECT [UsageId], NULLIF(NULLIF([UserName], ''), 'NULL') as UserName,
                        MIN([Date]) as MinDate, MAX([Date]) as MaxDate, COUNT(*) as Hits
                    FROM dbo.UsageLog
                    {where} {GetBotFilterSql(botFilter)}
                    GROUP BY [UsageId], NULLIF(NULLIF([UserName], ''), 'NULL')
                ),
                Owned AS (
                    SELECT [UsageId], MinDate, MaxDate, Hits,
                        COALESCE(UserName, CASE WHEN [UsageId] NOT IN ('', '{UsageLog.FallbackUsageId}')
                            THEN FIRST_VALUE(UserName) OVER (PARTITION BY [UsageId]
                                ORDER BY CASE WHEN UserName IS NULL THEN 1 ELSE 0 END, Hits DESC, UserName) END) as UserName
                    FROM Parts
                ),
                Ids AS (
                    SELECT UserName, [UsageId],
                        MIN(MinDate) as MinDate, MAX(MaxDate) as MaxDate, SUM(Hits) as Hits
                    FROM Owned
                    GROUP BY UserName, [UsageId]
                )
                SELECT '["' + STRING_AGG(CAST(STRING_ESCAPE(NULLIF([UsageId], ''), 'json') as nvarchar(max)), '","')
                        WITHIN GROUP (ORDER BY Hits DESC) + '"]' as UsageIds,
                    UserName, MIN(MinDate) as MinDate, MAX(MaxDate) as MaxDate, SUM(Hits) as Hits
                FROM Ids
                GROUP BY UserName, CASE WHEN UserName IS NULL THEN [UsageId] END
                HAVING SUM(Hits) > 5
                ORDER BY Hits DESC
                OPTION (RECOMPILE)
                """;
            return await Context.Database.SqlQueryRaw<UsageSummary>(sql, parameters).ToListAsync();
        });

        return View(new UsageModel
        {
            Summaries = rows ?? [],
            LastUpdate = DateTime.Now,
            BotFilter = botFilter,
            Days = days,
            AllowAll = allowAll,
            Notice = notice,
        });
    }

    // GET: UsageLogs/DayLog
    // One UTC day: 0 is today, -1 yesterday, and so on.
    public async Task<IActionResult> DayLog(int day = 0)
    {
        day = Math.Min(day, 0);
        var dayStart = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(day), TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);
        // Both ends: without the upper bound, a day long past is found by reading down through
        // every later day's rows.
        var (lo, hi) = await UsageLogWindow.IdRange(Context, dayStart, dayEnd) ?? (1, 0);

        ViewData["day"] = day;
        ViewData["dayStart"] = dayStart;

        return View(await Context.UsageLog
            .Where(l => l.Id >= lo && l.Id <= hi && l.Date >= dayStart && l.Date < dayEnd)
            .OrderByDescending(l => l.Id)
            .Take(5000)
            .ToListAsync());
    }

    // GET: UsageLogs/UserLog
    // UserName is indexed, so this reads only the user's rows: no window needed.
    public IActionResult UserLog(string user)
    {
        if (user == null)
        {
            return NotFound();
        }

        ViewData["user"] = user;

        return View(Database.Context.UsageLog
            .Where(l => l.UserName == user)
            .OrderByDescending(l => l.Id)
            .Take(5000));
    }

    // GET: UsageLogs/IdLog
    // UsageId is indexed, so this reads only the id's rows: no window needed.
    public IActionResult IdLog(string usageId)
    {
        if (usageId == null)
        {
            return NotFound();
        }

        ViewData["usageId"] = usageId;

        return View(Database.Context.UsageLog
            .Where(l => l.UsageId == usageId)
            .OrderByDescending(l => l.Id)
            .Take(5000));
    }

    // POST: UsageLog/ResetCooldown
    // Lets the summary queries run again right away after a failure. Back to returnUrl, the view
    // (and filters) the button was on, if it's a local URL.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult ResetCooldown(string returnUrl = null)
    {
        lock (s_refreshLock)
        {
            s_retryAfterUtc = DateTime.MinValue;
        }

        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl) : RedirectToAction("Index");
    }


    // GET: UsageLogs/Pages
    // Defaults: last 30 days, Other Pages, Base URL Only, Multi-Hit Users, Exclude Bots
    public async Task<IActionResult> Pages(
        bool useBaseUrl = true,
        UserHitFilter userHitFilter = UserHitFilter.MultiHit,
        PageType pageType = PageType.Other,
        BotFilter botFilter = BotFilter.ExcludeBots,
        int days = UsageLogWindow.DefaultDays)
    {
        var allowAll = AllowAll;
        days = UsageLogWindow.Normalize(days, allowAll);

        // Build page filter clause (safe - built from constants, not user input)
        var pageFilter = pageType switch
        {
            PageType.Songs => "AND [Page] LIKE '/song/details/%'",
            PageType.Other => "AND [Page] NOT LIKE '/song/details/%'",
            _ => ""
        };

        // Build bot filter using shared helper (with table alias prefix)
        var botSqlFilter = GetBotFilterSql(botFilter, "u.");

        var minHits = userHitFilter == UserHitFilter.SingleHit ? 1 : 10;

        var pageExpression = useBaseUrl
            ? """
              CASE
                  WHEN CHARINDEX('?', u.[Page]) > 0
                  THEN SUBSTRING(u.[Page], 1, CHARINDEX('?', u.[Page]) - 1)
                  ELSE u.[Page]
              END
              """
            : "u.[Page]";

        var (rows, notice) = await Guarded(async () =>
        {
            var (where, parameters) = await WindowSql(days, "u.");

            // Users' hit counts within the same window (the inner query reuses the parameters).
            var userHitSqlFilter = userHitFilter switch
            {
                UserHitFilter.SingleHit => $"AND u.[UsageId] IN (SELECT u.[UsageId] FROM dbo.UsageLog u {where} GROUP BY u.[UsageId] HAVING COUNT(*) = 1)",
                UserHitFilter.MultiHit => $"AND u.[UsageId] IN (SELECT u.[UsageId] FROM dbo.UsageLog u {where} GROUP BY u.[UsageId] HAVING COUNT(*) > 1)",
                _ => ""
            };

            // SqlQueryRaw because the SQL is built from constants (not user input); the window
            // values are parameters. RECOMPILE, here and in Index, because the best plan depends
            // on the window: a seek on the Date index for a week, a range of the clustered index
            // for a year. A cached plan for one would be reused for the other.
            var sql = $"""
                SELECT
                    {pageExpression} as Page,
                    COUNT(DISTINCT u.[UsageId]) as UniqueUsers,
                    MIN(u.[Date]) as MinDate,
                    MAX(u.[Date]) as MaxDate,
                    COUNT(*) as Hits
                FROM dbo.UsageLog u
                {where} {pageFilter} {userHitSqlFilter} {botSqlFilter}
                GROUP BY {pageExpression}
                HAVING COUNT(*) >= {minHits}
                ORDER BY Hits DESC
                OPTION (RECOMPILE)
                """;
            return await Context.Database.SqlQueryRaw<PageSummary>(sql, parameters).ToListAsync();
        });

        return View(new PageUsageModel
        {
            Summaries = rows ?? [],
            LastUpdate = DateTime.Now,
            UseBaseUrl = useBaseUrl,
            UserHitFilter = userHitFilter,
            PageType = pageType,
            BotFilter = botFilter,
            Days = days,
            AllowAll = allowAll,
            Notice = notice,
        });
    }

    // GET: UsageLogs/PageLog
    public async Task<IActionResult> PageLog(
        string page, bool exactMatch = true, int days = UsageLogWindow.DefaultDays)
    {
        if (string.IsNullOrEmpty(page))
        {
            return NotFound();
        }

        days = UsageLogWindow.Normalize(days, AllowAll);

        ViewData["page"] = page;
        ViewData["exactMatch"] = exactMatch;
        ViewData["days"] = days;

        // If this is a song details page, look up the song info for the header
        await EnrichPageWithSongInfo(page);

        var log = await Windowed(days);
        var query = exactMatch
            ? log.Where(l => l.Page == page)
            : log.Where(l => l.Page.StartsWith(page));

        return View(await query
            .OrderByDescending(l => l.Id)
            .Take(5000)
            .ToListAsync());
    }

    /// <summary>
    /// If the page is a song details page, looks up the song and adds title/artist to ViewData.
    /// </summary>
    private async Task EnrichPageWithSongInfo(string page)
    {
        const string songDetailPrefix = "/song/details/";

        if (!page.StartsWith(songDetailPrefix, StringComparison.OrdinalIgnoreCase))
            return;

        // Extract GUID from URL (handle query strings)
        var guidPart = page[songDetailPrefix.Length..];
        var queryIndex = guidPart.IndexOf('?');
        if (queryIndex >= 0)
            guidPart = guidPart[..queryIndex];

        if (Guid.TryParse(guidPart, out var songGuid))
        {
            try
            {
                var song = await SongIndex.FindSong(songGuid);
                if (song != null)
                {
                    ViewData["SongTitle"] = song.Title;
                    ViewData["SongArtist"] = song.Artist;
                    ViewData["SongId"] = song.SongId;
                }
            }
            catch (Azure.RequestFailedException)
            {
                // Song not found in index - leave ViewData empty
            }
        }
    }

}
