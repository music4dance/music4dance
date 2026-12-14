using m4d.Configuration;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using m4dModels.Utilities;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;
using Microsoft.Net.Http.Headers;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using System.Net;
using System.Security.Principal;

namespace m4d.Controllers;

public class DanceMusicController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger logger, ServiceHealthManager serviceHealth = null) : Controller
{
    protected static readonly JsonSerializerSettings CamelCaseSerializerSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
        DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate,
        ContractResolver = new StatsContractResolver(true, true)
    };

    protected static readonly JsonSerializer CamelCaseSerializer =
        JsonSerializer.Create(CamelCaseSerializerSettings);

    private MusicServiceManager _musicServiceManager;

    // Walk the full exception chain so EF-wrapped SqlException/Win32Exception
    // at any nesting depth are caught and treated as a DB connectivity failure.
    private static bool ContainsDatabaseException(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is Microsoft.Data.SqlClient.SqlException || e is System.ComponentModel.Win32Exception)
                return true;
        return false;
    }

    public override async Task OnActionExecutionAsync(
        ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Create UserMetadata early (needed for both tracking modes)
        UserMetadata userMetadata;
        try
        {
            userMetadata = await UserMetadata.Create(UserName, UserManager);
        }
        catch (Exception ex) when (ContainsDatabaseException(ex))
        {
            ServiceHealth?.MarkUnavailable("Database", $"{ex.GetType().Name}: {ex.Message}");
            userMetadata = UserMetadata.Anonymous;
        }
        ViewData["UserMetadata"] = userMetadata;

        // Check if client-side tracking is enabled early to avoid setting cookies
        if (await FeatureManager.IsEnabledAsync(FeatureFlags.ClientSideUsageLogging))
        {
            // Skip server-side usage tracking (including cookie generation)
            _ = await next();
            return;
        }

        // Server-side tracking flow
        var usageId = GetUsageId();
        var time = DateTime.Now;
        var userAgent = Request.Headers[HeaderNames.UserAgent];

        _ = await next();

        if (SpiderManager.CheckAnySpiders(userAgent, Configuration) ||
            !await FeatureManager.IsEnabledAsync(FeatureFlags.UsageLogging))
        {
            return;
        }

        var filter = await GetFilterFromContext(context);
        if (filter.IsDefault)
        {
            filter = null;
        }
        var filterString = filter?.ToString();
        var page = Request.Path;
        var query = Request.QueryString.ToString();
        var user = userMetadata.User;

        var referrer = Request.GetTypedHeaders().Referer?.ToString();

        var usage = new UsageLog
        {
            UsageId = usageId,
            UserName = user?.UserName,
            Date = time,
            Page = page,
            Query = query,
            Filter = filterString,
            Referrer = referrer,
            UserAgent = userAgent
        };

        // Skip logging if database is unavailable
        if (ServiceHealth?.IsServiceHealthy("Database") == false)
        {
            return;
        }

        TaskQueue.EnqueueTask(
            async (serviceScopeFactory, cancellationToken) =>
            {
                try
                {
                    using var scope = serviceScopeFactory.CreateScope();
                    var context = scope.ServiceProvider.GetRequiredService<DanceMusicContext>();

                    _ = await context.UsageLog.AddAsync(usage, cancellationToken);
                    if (user != null)
                    {
                        // Need to get the user from the context to update it
                        user = await context.Users.FindAsync([user.Id], cancellationToken: cancellationToken);
                        // This guard is for the case where we're reloading the database
                        if (user != null)
                        {
                            user.LastActive = time;
                            user.HitCount += 1;
                        }
                    }
                    _ = await context.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Unable to log usage {ex.Message}");
                }
            });
    }

    private string GetUsageId()
    {
        _ = Request.Cookies.TryGetValue("Usage", out var usageString);
        string usageId;
        var usageCount = 1;
        if (string.IsNullOrEmpty(usageString))
        {
            usageId = Guid.NewGuid().ToString("D");
        }
        else
        {
            var fields = usageString.Split('_');
            usageId = fields[0];
            if (fields.Length > 1)
            {
                _ = int.TryParse(fields[1], out usageCount);
            }
            usageCount += 1;
        }
        Response.Cookies.Append("Usage", $"{usageId}_{usageCount}");
        return usageId;
    }

    protected async Task<SongFilter> GetFilterFromContext(ActionExecutingContext context)
    {
        var user = UserName;
        var filterString = await ReadFilterString(context.HttpContext.Request);
        SongFilter filter;
        if (!string.IsNullOrEmpty(filterString))
        {
            filter = Database.SearchService.GetSongFilter(filterString);
        }
        else
        {
            filter = SongFilter.GetDefault(user);
            context.ActionArguments["filter"] = filter;
        }

        return filter;
    }

    /// <summary>
    /// The raw <c>filter</c> value from the query string, or from a POST's form body. Reading the
    /// form throws when the body isn't form-encoded (a POST with no Content-Type, or JSON), or is
    /// a broken form (multipart with no boundary, malformed, too large, or cut off), so those fall
    /// back to the default filter instead of a 500.
    /// </summary>
    internal static async Task<string> ReadFilterString(HttpRequest request)
    {
        string filterString = request.Query["filter"];
        if (!string.IsNullOrWhiteSpace(filterString) || !HttpMethods.IsPost(request.Method) ||
            !request.HasFormContentType)
        {
            return filterString;
        }

        try
        {
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
            return form["filter"];
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
        {
            return filterString;
        }
    }

    protected UseVue UseVue { get; set; } = UseVue.No;
    public DanceMusicService Database { get; set; } =
            new DanceMusicService(context, userManager, searchService, danceStatsManager);

    protected MusicServiceManager MusicServiceManager =>
        _musicServiceManager ??= new MusicServiceManager(Configuration);

    protected IConfiguration Configuration { get; } = configuration;

    protected ISearchServiceManager SearchService { get; } = searchService;

    protected IDanceStatsManager DanceStatsManager { get; } = danceStatsManager;

    protected ILogger Logger { get; } = logger;

    protected IFileProvider FileProvider { get; } = fileProvider;
    protected IFeatureManagerSnapshot FeatureManager { get; } = featureManager;
    protected IBackgroundTaskQueue TaskQueue { get; } = backgroundTaskQueue;
    protected ServiceHealthManager ServiceHealth { get; } = serviceHealth;

    protected UserManager<ApplicationUser> UserManager => Database.UserManager;

    protected DanceMusicContext Context => Database.Context;

    protected SongIndex SongIndex => Database.SongIndex;

    protected string HelpPage { get; set; }

    protected string UserName => Identity.Name;

    /// <summary>
    /// Song-list histories as this viewer should get them: anonymous viewers (crawlers among
    /// them) get the album properties a list row can't show trimmed away
    /// (SongHistory.TrimAlbumsForList); signed-in viewers get them complete.
    /// </summary>
    protected List<SongHistory> ForListViewer(IEnumerable<SongHistory> histories)
    {
        return User?.Identity?.IsAuthenticated == true
            ? [.. histories]
            : [.. histories.Select(h => h.TrimAlbumsForList())];
    }

    protected IIdentity Identity
    {
        get
        {
            if (User == null)
            {
                throw new Exception("Attempted access undefined User");
            }

            if (User.Identity == null)
            {
                throw new Exception("Attempted to access undefined Identity");
            }

            return User.Identity;
        }
    }

    public ActionResult ReturnError(
        HttpStatusCode statusCode = HttpStatusCode.InternalServerError, string message = null,
        Exception exception = null)
    {
        var model = new ErrorModel
        { HttpStatusCode = (int)statusCode, Message = message, Exception = exception };

        Response.StatusCode = (int)statusCode;
        // Response.TrySkipIisCustomErrors = true;

        UseVue = UseVue.No;
        return View("HttpError", model);
    }

    protected IActionResult JsonCamelCase(object json)
    {
        return new JsonResult(json, JsonHelpers.CamelCaseSerializer);
    }

    public override ViewResult View(string viewName, object model)
    {
        ViewData["Help"] = HelpPage;
        ViewData["UseVue"] = UseVue;
        return base.View(viewName, model);
    }

    public ActionResult CheckSpiders()
    {
        return SpiderManager.CheckBadSpiders(Request.Headers[HeaderNames.UserAgent], Configuration)
            ? View("BotWarning")
            : null;
    }

    protected async Task SaveSong(Song song)
    {
        await SongIndex.SaveSong(song);
    }

    protected async Task<int> CommitCatalog(DanceMusicCoreService dms, Review review,
        ApplicationUser user, string danceIds = null)
    {
        var modified = await MergeCatalogPipeline(dms, review, user, danceIds);

        if (modified == null)
        {
            return 0;
        }

        await dms.SongIndex.SaveSongs(modified);

        if (!string.IsNullOrEmpty(review.PlayList))
        {
            await dms.UpdatePlayList(review.PlayList, review.Merge.Select(m => m.Left));
        }

        return modified.Count;
    }

    /// <summary>
    /// Runs the same pipeline as CommitCatalog (merge, service enrichment, cleanup)
    /// but stops before SaveSongs.  Returns the fully-merged song list so the caller
    /// can cache it and display the resulting SongProperties before committing.
    /// </summary>
    protected async Task<List<Song>> PreviewCatalog(DanceMusicCoreService dms, Review review,
        ApplicationUser user, string danceIds = null)
    {
        return await MergeCatalogPipeline(dms, review, user, danceIds) ?? [];
    }

    /// <summary>
    /// Shared pipeline: parse danceIds, run MergeCatalog, enrich new songs via service
    /// lookup, and clean up properties.  Returns null when there is nothing to process.
    /// </summary>
    private async Task<List<Song>> MergeCatalogPipeline(DanceMusicCoreService dms, Review review,
        ApplicationUser user, string danceIds)
    {
        if (review.Merge.Count <= 0)
        {
            return null;
        }

        List<string> dances = null;
        if (!string.IsNullOrWhiteSpace(danceIds))
        {
            dances = [.. danceIds.Split(';')];
        }

        var modified = dms.SongIndex.MergeCatalog(user, review.Merge, dances).ToList();

        var i = 0;

        foreach (var song in modified)
        {
            AdminMonitor.UpdateTask("UpdateService", i);
            _ = await MusicServiceManager.ConditionalUpdateSongAndServices(dms, song);
            i += 1;
        }

        // Enrichment can give a new song an id that another song already holds
        AdminMonitor.UpdateTask("MergeByServiceIds");
        modified = await dms.SongIndex.MergeNewSongsByServiceIds(user, modified, review.Merge);

        foreach (var song in modified)
        {
            _ = await song.CleanupProperties(dms, "HYE");
        }

        return modified;
    }

    /// <summary>
    /// Which optional index fields a user filter can read: the UserVotes field once the
    /// UserVotesFilter flag is on. Pass the same value to every call that plans one search.
    /// </summary>
    protected async Task<IndexCapabilities> ReadCapabilities() =>
        new(UserVotes: await FeatureManager.IsEnabledAsync(FeatureFlags.UserVotesFilter));

    protected async Task<string> SpotifyFromFilter(SongFilter filter, string userName)
    {
        var filterString = filter.Normalize(userName).ToString();
        var map = await GetSpotifyMap(userName);
        return map.TryGetValue(filterString, out var spotify) ? spotify.Id : null;
    }

    // I'm pretty sure this will only come through as a single userName, since this is per request
    private async Task<Dictionary<string, SpotifyCreate>> GetSpotifyMap(string userName) =>
        _spotifyExports ??= await MapSpotify(userName);
    private Dictionary<string, SpotifyCreate> _spotifyExports;

    private async Task<Dictionary<string, SpotifyCreate>> MapSpotify(string userName)
    {
        var map = new Dictionary<string, SpotifyCreate>();
        foreach (var export in await GetSpotify(userName))
        {
            if (export?.Info == null)
            {
                continue;
            }

            var filter = Database.SearchService.GetSongFilter(export.Info.Filter).Normalize(userName).ToString();
            if (!map.ContainsKey(filter))
            {
                map[filter] = export;
            }
        }
        return map;
    }

    private async Task<List<SpotifyCreate>> GetSpotify(string userName)
    {
        if (string.IsNullOrEmpty(userName))
        {
            return [];
        }

        var user = await UserManager.FindByNameAsync(userName);
        if (user == null)
        {
            return [];
        }

        var userId = user.Id;

        return [.. Database.ActivityLog.Where(l => l.ApplicationUserId == userId).OrderByDescending(e => e.Date).Select(ex => JsonConvert.DeserializeObject<SpotifyCreate>(ex.Details))];
    }

    protected async Task<string> GetLoginKey(string name)
    {
        var user = await UserManager.FindByNameAsync(UserName);
        var services = await UserManager.GetLoginsAsync(user);
        return services.FirstOrDefault(s => s.LoginProvider == name)?.ProviderKey;
    }


    protected async Task<ApplicationUser> GetApplicationUser()
    {
        return User.Identity.IsAuthenticated ? await UserManager.GetUserAsync(User) : null;
    }

    protected List<string> UploadFile(IFormFile file)
    {
        var lines = new List<string>();

        ViewBag.Key = file.Name;
        // ReSharper disable once PossibleNullReferenceException
        ViewBag.Size = file.Length;
        ViewBag.ContentType = file.ContentType;

        // ReSharper disable once PossibleNullReferenceException
        using var stream = file.OpenReadStream();
        using var tr = new StreamReader(stream);

        string s;
        while ((s = tr.ReadLine()) != null)
        {
            if (!string.IsNullOrWhiteSpace(s))
            {
                lines.Add(s);
            }
        }

        return lines;
    }

    protected static async IAsyncEnumerable<string> ReadLinesAsync(IFormFile file)
    {
        using var stream = file.OpenReadStream();
        using var tr = new StreamReader(stream);
        string s;
        while ((s = await tr.ReadLineAsync()) != null)
        {
            if (!string.IsNullOrWhiteSpace(s))
            {
                yield return s;
            }
        }
    }

    protected static string EnsureAppData(AppDataPaths appDataPaths)
    {
        var path = appDataPaths.AppData;
        if (!Directory.Exists(path))
        {
            _ = Directory.CreateDirectory(path);
        }

        return path;
    }




    #region AdminTaskHelpers

    protected void StartAdminTask(string name)
    {
        ViewBag.Name = name;
        if (!AdminMonitor.StartTask(name))
        {
            throw new AdminTaskException(
                name +
                "failed to start because there is already an admin task running");
        }
    }

    protected ActionResult CompleteAdminTask(bool completed, string message)
    {
        ViewBag.Success = completed;
        ViewBag.Message = message;
        AdminMonitor.CompleteTask(completed, message);

        return View("Results");
    }

    protected ActionResult FailAdminTask(string message, Exception e)
    {
        ViewBag.Success = false;
        ViewBag.Message = message;

        if (e is not AdminTaskException)
        {
            AdminMonitor.CompleteTask(false, message, e);
        }

        return View("Results");
    }

    /// <summary>
    /// Redirects to /Admin/Status, the page that shows the admin task a background job just
    /// started, from any controller in or out of the Admin area
    /// </summary>
    protected ActionResult RedirectToAdminStatus()
    {
        return RedirectToAction("Index", "Status", new { area = "Admin" });
    }

    /// <summary>
    /// Starts <paramref name="work"/> as the admin task <paramref name="name"/> in the background,
    /// on a service of its own (disposed when it's done), and redirects to /Admin/Status to
    /// watch it. The task completes with "name: " and what <paramref name="work"/> returns, or
    /// fails with its exception's message.
    /// </summary>
    protected ActionResult RunAdminTask(string name, Func<DanceMusicCoreService, Task<string>> work)
    {
        try
        {
            StartAdminTask(name);
            AdminMonitor.UpdateTask(name);

            var dms = Database.GetTransientService();
            _ = Task.Run(async () =>
            {
                try
                {
                    AdminMonitor.CompleteTask(true, $"{name}: {await work(dms)}");
                }
                catch (Exception e)
                {
                    AdminMonitor.CompleteTask(false, $"{name}: Failed={e.Message}");
                }
                finally
                {
                    dms.Dispose();
                }
            });

            return RedirectToAdminStatus();
        }
        catch (Exception e)
        {
            return FailAdminTask($"{name}: {e.Message}", e);
        }
    }

    protected void BuildEnvironment(bool danceEnvironment = false, bool tagDatabase = false)
    {
        if (danceEnvironment)
        {
            ViewData["DanceEnvironment"] = Database.DanceStats?.GetJsonDanceEnvironment();
        }
        if (tagDatabase)
        {
            ViewData["TagDatabase"] = Database.DanceStats?.GetJsonTagDatabse() ?? "[]";
        }
    }

    protected void BuildEnvironment3(IFileProvider fileProvider, bool danceEnvironment = false, bool tagDatabase = false)
    {
        if (danceEnvironment)
        {
            string danceData = s_danceDatabaseCache;
            if (danceData == null)
            {
                var danceStats = Database.DanceStats;
                var dancesJson = ReadJsonFile(fileProvider, "dances");
                var groupsJson = ReadJsonFile(fileProvider, "dancegroups");
                var metricsJson = danceStats != null
                    ? JArray.FromObject(danceStats.GetMetrics().Values, CamelCaseSerializer)
                    : new JArray();
                var library = new JObject(
                    new JProperty("dances", dancesJson),
                    new JProperty("groups", groupsJson),
                    new JProperty("metrics", metricsJson));
                danceData = library.ToString();
                // Only cache when DanceStats is available; retry next request if degraded
                if (danceStats != null)
                {
                    s_danceDatabaseCache = danceData;
                }
            }
            ViewData["DanceDatabase"] = danceData;
        }
        if (tagDatabase)
        {
            string tagData = s_tagDatabaseCache;
            if (tagData == null)
            {
                var danceStatsForTags = Database.DanceStats;
                tagData = danceStatsForTags?.GetJsonTagDatabse() ?? "[]";
                // Only cache when DanceStats is available; retry next request if degraded
                if (danceStatsForTags != null)
                {
                    s_tagDatabaseCache = tagData;
                }
            }
            ViewData["TagDatabase"] = tagData;
        }
    }

    private JArray ReadJsonFile(IFileProvider fileProvider, string name)
    {
        var path = fileProvider.GetFileInfo($"/wwwroot/content/{name}.json").PhysicalPath ?? throw new Exception($"Unable to find file {name}.json");
        using var reader = System.IO.File.OpenText(path);
        return (JArray)JToken.ReadFrom(new JsonTextReader(reader));
    }

    internal static void ClearJsonCache()
    {
        s_danceDatabaseCache = null;
        s_tagDatabaseCache = null;
    }

    private static string s_danceDatabaseCache = null;
    private static string s_tagDatabaseCache = null;

    protected ActionResult Vue3(string title, string description, string name,
        object model = null, string helpPage = null,
        bool danceEnvironment = false, bool tagEnvironment = false,
        string script = null, bool preserveCase = false)
    {
        UseVue = UseVue.V3;
        if (!string.IsNullOrEmpty(helpPage))
        {
            HelpPage = helpPage;
        }
        if (danceEnvironment || tagEnvironment)
        {
            BuildEnvironment3(FileProvider, danceEnvironment, tagEnvironment);
        }

        return View(
            "Vue3", new VueModel
            {
                Title = title,
                Description = description,
                Name = name,
                Script = script,
                Model = model,
                PreserveCase = preserveCase
            });
    }

    #endregion

    #region Search Service Error Handling

    /// <summary>
    /// Determines if an InvalidOperationException is related to Azure Search service availability or credential issues.
    /// </summary>
    protected static bool IsSearchServiceError(InvalidOperationException ex)
    {
        return ex.Message.Contains("Azure Search service is unavailable") ||
               ex.Message.Contains("Client registration requires a TokenCredential");
    }

    /// <summary>
    /// Handles search service errors by marking the service unavailable and logging the error.
    /// </summary>
    protected void HandleSearchServiceError(InvalidOperationException ex)
    {
        Logger.LogError(ex, "Search operation failed due to unavailable or misconfigured Azure Search service");
        ServiceHealth.MarkUnavailable("SearchService", $"Client error: {ex.Message}");
    }

    #endregion
}
