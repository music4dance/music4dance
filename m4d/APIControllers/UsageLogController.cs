using m4d.Services;
using m4d.Utilities;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace m4d.APIControllers;

[ApiController]
[Route("api/[controller]")]
public class UsageLogController(
    DanceMusicContext context,
    UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService,
    IDanceStatsManager danceStatsManager,
    IConfiguration configuration,
    ILogger<UsageLogController> logger,
    IBackgroundTaskQueue backgroundTaskQueue,
    IAntiforgery antiforgery,
    UsageLogCap usageLogCap) : DanceMusicApiController(context, userManager, searchService, danceStatsManager, configuration, logger, backgroundTaskQueue)
{
    private readonly IAntiforgery _antiforgery = antiforgery;
    private readonly UsageLogCap _usageLogCap = usageLogCap;

    [HttpPost("batch")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> LogBatch([FromForm] string events)
    {
        // The browser-side bot check in useUsageTracking.ts doesn't stop a rendering farm that
        // runs the page's script, or a client that posts here directly. Check the request's own
        // User-Agent, and answer a bot exactly like a person (202) so it learns nothing. Bots
        // don't sign in, and the crawler lists can match a real browser build, so a signed-in
        // user's views are always kept (the same rule as search logging).
        var userAgent = Request.Headers.UserAgent.ToString();
        if (User?.Identity?.IsAuthenticated != true && BotUserAgents.IsBot(userAgent, Configuration))
        {
            return Accepted();
        }

        // Validated explicitly (rather than via [ValidateAntiForgeryToken]) so a failure can
        // be logged with enough detail to diagnose it - this endpoint is the only one hit via
        // navigator.sendBeacon on page unload, which gives the client no way to surface or
        // retry a failure, and the framework's own antiforgery filter fails silently (no log
        // at any level). See architecture/observability/usage-tracking.md and the
        // investigation of the recurring 400s on this route in local/4xx-errors.txt.
        try
        {
            await _antiforgery.ValidateRequestAsync(HttpContext);
        }
        catch (AntiforgeryValidationException ex)
        {
            var hasAntiforgeryCookie = Request.Cookies.Keys
                .Any(k => k.StartsWith(".AspNetCore.Antiforgery", StringComparison.Ordinal));
            var hasFormToken = Request.HasFormContentType &&
                !string.IsNullOrEmpty(Request.Form["__RequestVerificationToken"]);

            Logger.LogWarning(
                ex,
                "Antiforgery validation failed for usage log batch. " +
                "HasAntiforgeryCookie={HasAntiforgeryCookie}, HasFormToken={HasFormToken}, " +
                "ContentType={ContentType}, IsAuthenticated={IsAuthenticated}",
                hasAntiforgeryCookie, hasFormToken, Request.ContentType,
                User?.Identity?.IsAuthenticated == true);

            return BadRequest("Antiforgery validation failed");
        }

        // 1. Validate input is not null/empty
        if (string.IsNullOrWhiteSpace(events))
        {
            return BadRequest("No events provided");
        }

        // 2. Deserialize events from form field
        List<UsageEventDto> eventList;
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            eventList = JsonSerializer.Deserialize<List<UsageEventDto>>(events, options);
        }
        catch (JsonException ex)
        {
            Logger.LogWarning(ex, "Invalid JSON format in events field");
            return BadRequest("Invalid JSON format");
        }

        // 3. Validate payload
        if (eventList == null || eventList.Count == 0)
        {
            return BadRequest("No events provided");
        }

        if (eventList.Count > 100)
        {
            return BadRequest("Batch size exceeds limit (100 events)");
        }

        // 4. Detect authenticated user
        var isAuthenticated = User?.Identity?.IsAuthenticated == true;
        var userName = isAuthenticated ? User.Identity.Name : null;

        // Get full user object if authenticated
        ApplicationUser authenticatedUser = null;
        if (isAuthenticated)
        {
            authenticatedUser = await UserManager.GetUserAsync(User);
        }

        // 5. Cap events per UsageId and per client address a day (UsageLogCap). Signed-in
        //    users aren't capped: bots don't sign in, and a heavy user's views are worth keeping.
        if (!isAuthenticated)
        {
            var client = HttpContext.Connection.RemoteIpAddress;
            eventList = [.. eventList.Where(e => e == null || _usageLogCap.TryAdmit(e.UsageId, client))];
            if (eventList.Count == 0)
            {
                return Accepted();
            }
        }

        // 6. Enqueue to background task
        TaskQueue.EnqueueTask(async (serviceScopeFactory, cancellationToken) =>
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<DanceMusicContext>();

                var usageLogs = eventList
                    .Select(eventDto => ToUsageLog(eventDto, userName, userAgent))
                    .Where(log => log != null)
                    .ToList();
                if (usageLogs.Count < eventList.Count)
                {
                    Logger.LogWarning("Usage log batch: skipped {Skipped} of {Count} malformed events",
                        eventList.Count - usageLogs.Count, eventList.Count);
                }

                await dbContext.UsageLog.AddRangeAsync(usageLogs, cancellationToken);

                // Update user LastActive and HitCount if authenticated
                if (authenticatedUser != null)
                {
                    // Get fresh copy from context
                    var user = await dbContext.Users.FindAsync([authenticatedUser.Id], cancellationToken);
                    if (user != null)
                    {
                        user.LastActive = DateTime.Now;
                        user.HitCount += eventList.Count;
                    }
                }

                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to save usage log batch");
            }
        });

        // 7. Return 202 Accepted immediately (background processing)
        return Accepted();
    }

    /// <summary>
    /// The row for one beacon event, with each string cut to its column's length, or null for an
    /// event missing a required field or with a timestamp out of range. One bad or over-long
    /// value (a long advanced-search filter) otherwise fails SaveChanges and drops the whole
    /// batch. The JSON is deserialized by hand, so UsageEventDto's [Required] isn't checked.
    /// The user name and user agent come from the request, never from the event: userName is the
    /// signed-in user (null when anonymous) and userAgent the request's User-Agent header. The
    /// client can claim anything in the event's own UserName and UserAgent.
    /// </summary>
    public static UsageLog ToUsageLog(UsageEventDto eventDto, string userName, string userAgent)
    {
        if (eventDto == null
            || string.IsNullOrWhiteSpace(eventDto.UsageId)
            || string.IsNullOrWhiteSpace(eventDto.Page)
            || string.IsNullOrWhiteSpace(userAgent)
            || eventDto.Timestamp < MinTimestamp
            || eventDto.Timestamp > MaxTimestamp)
        {
            return null;
        }

        return new UsageLog
        {
            UsageId = Clip(eventDto.UsageId, UsageLog.UsageIdLength),
            UserName = userName,
            Date = NotAfterNow(DateTimeOffset.FromUnixTimeMilliseconds(eventDto.Timestamp)),
            Page = Clip(eventDto.Page, UsageLog.PageLength),
            Query = Clip(eventDto.Query, UsageLog.QueryLength),
            Filter = Clip(eventDto.Filter, UsageLog.FilterLength),
            Referrer = Clip(eventDto.Referrer, UsageLog.ReferrerLength),
            UserAgent = Clip(userAgent, UsageLog.UserAgentLength)
        };
    }

    // The range DateTimeOffset.FromUnixTimeMilliseconds accepts
    private static readonly long MinTimestamp = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxTimestamp = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    // A client whose clock runs fast would date an event in the future, where the admin pages'
    // windows (which end now) never show it.
    private static DateTime NotAfterNow(DateTimeOffset timestamp)
    {
        var now = DateTimeOffset.UtcNow;
        return (timestamp > now ? now : timestamp).UtcDateTime;
    }

    private static string Clip(string value, int length)
    {
        return value == null || value.Length <= length ? value : value[..length];
    }
}

public class UsageEventDto
{
    [Required]
    public string UsageId { get; set; }

    [Required]
    public long Timestamp { get; set; }

    [Required]
    public string Page { get; set; }

    public string Query { get; set; }

    public string Referrer { get; set; }

    /// <summary>Sent by the client but not stored: the row gets the request's User-Agent.</summary>
    public string UserAgent { get; set; }

    public string Filter { get; set; }

    /// <summary>Sent by the client but not stored: the row gets the signed-in user, if any.</summary>
    public string UserName { get; set; }
}
