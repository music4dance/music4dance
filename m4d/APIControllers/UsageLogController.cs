using m4d.Services;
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
    IAntiforgery antiforgery) : DanceMusicApiController(context, userManager, searchService, danceStatsManager, configuration, logger, backgroundTaskQueue)
{
    private readonly IAntiforgery _antiforgery = antiforgery;

    [HttpPost("batch")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> LogBatch([FromForm] string events)
    {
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

        // 5. Rate limit check (basic implementation)
        // TODO: Implement proper rate limiting using IMemoryCache

        // 6. Enqueue to background task
        TaskQueue.EnqueueTask(async (serviceScopeFactory, cancellationToken) =>
        {
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<DanceMusicContext>();

                var usageLogs = eventList.Select(eventDto => ToUsageLog(eventDto, userName));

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
    /// The row for one beacon event, with each string cut to its column's length
    /// (DanceMusicContext.OnModelCreating): one over-long value, such as a long advanced-search
    /// filter, otherwise fails SaveChanges and drops the whole batch.
    /// </summary>
    public static UsageLog ToUsageLog(UsageEventDto eventDto, string userName)
    {
        return new UsageLog
        {
            UsageId = Clip(eventDto.UsageId, 40),
            UserName = userName ?? eventDto.UserName, // Server-side auth takes precedence
            Date = DateTimeOffset.FromUnixTimeMilliseconds(eventDto.Timestamp).UtcDateTime,
            Page = Clip(eventDto.Page, 100),
            Query = Clip(eventDto.Query, 256),
            Filter = Clip(eventDto.Filter, 256),
            Referrer = Clip(eventDto.Referrer, 1024),
            UserAgent = Clip(eventDto.UserAgent, 256)
        };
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

    [Required]
    public string UserAgent { get; set; }

    public string Filter { get; set; }

    public string UserName { get; set; }
}
