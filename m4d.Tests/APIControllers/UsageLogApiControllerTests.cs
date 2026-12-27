using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using m4d.APIControllers;
using m4d.Utilities;
using m4d.Tests.TestHelpers;
using m4dModels;
using m4dModels.Tests;
using Moq;
using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;

namespace m4d.Tests.APIControllers;

/// <summary>
/// Integration tests for UsageLogController.
/// Tests the controller logic including request validation and task enqueueing.
/// Background task execution is tested separately (would require full service provider setup).
/// </summary>
[TestClass]
public class UsageLogControllerIntegrationTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        // Load dances once for all tests to avoid concurrency issues
        await DanceMusicTester.LoadDances();
    }

    private static IConfiguration CreateTestConfiguration()
    {
        var configBuilder = new ConfigurationBuilder();
        configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["UsageTracking:Enabled"] = "true",
            ["UsageTracking:AnonymousThreshold"] = "3",
            ["UsageTracking:AnonymousBatchSize"] = "5",
            ["UsageTracking:AuthenticatedBatchSize"] = "1",
            ["UsageTracking:MaxQueueSize"] = "100"
        });
        return configBuilder.Build();
    }

    private static (UsageLogController controller, TestBackgroundTaskQueue taskQueue) CreateController(
        DanceMusicService dms, IConfiguration? config = null, IAntiforgery? antiforgery = null)
    {
        config ??= CreateTestConfiguration();
        var taskQueue = new TestBackgroundTaskQueue();

        // Access internal DanceStatsManager via reflection
        // C# compiler generates a backing field like <PropertyName>k__BackingField for auto-properties
        var danceStatsManagerField = typeof(DanceMusicCoreService)
            .GetField("<DanceStatsManager>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        if (danceStatsManagerField == null)
        {
            throw new InvalidOperationException("Could not access DanceStatsManager field via reflection. " +
                "This test infrastructure needs updating if the property implementation changed.");
        }

        var danceStats = (IDanceStatsManager)danceStatsManagerField.GetValue(dms)!;

        // Real IAntiforgery needs request-scoped services DefaultHttpContext doesn't provide,
        // so tests pass a stub that accepts by default; individual tests can pass one that
        // throws to exercise the failure path.
        antiforgery ??= CreatePassingAntiforgery();

        var controller = new UsageLogController(
            dms.Context,
            dms.UserManager,
            dms.SearchService,
            danceStats,
            config,
            NullLogger<UsageLogController>.Instance,
            taskQueue,
            antiforgery,
            new UsageLogCap(new MemoryCache(new MemoryCacheOptions()), config, TimeProvider.System,
                NullLogger<UsageLogCap>.Instance)
        );

        return (controller, taskQueue);
    }

    private const string BrowserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // LogBatch drops requests with no User-Agent, or a bot's, before anything else.
    private static DefaultHttpContext BrowserHttpContext(ClaimsPrincipal? user = null, string agent = BrowserAgent)
    {
        var httpContext = new DefaultHttpContext();
        if (user != null)
        {
            httpContext.User = user;
        }
        httpContext.Request.Headers.UserAgent = agent;
        return httpContext;
    }

    private static IAntiforgery CreatePassingAntiforgery()
    {
        var mock = new Mock<IAntiforgery>();
        mock.Setup(a => a.ValidateRequestAsync(It.IsAny<HttpContext>())).Returns(Task.CompletedTask);
        return mock.Object;
    }

    [TestMethod]
    public async Task LogBatch_ValidAnonymousRequest_AcceptsAndEnqueuesTask()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Anonymous");
        var (controller, taskQueue) = CreateController(dms);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext()
        };

        var events = new List<UsageEventDto>
        {
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Page = "/test/page",
                Query = "?filter=test",
                Referrer = "https://google.com",
                UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)",
                Filter = "test-filter"
            }
        };

        var eventsJson = JsonSerializer.Serialize(events);

        // Act
        var result = await controller.LogBatch(eventsJson);

        // Assert
        Assert.IsInstanceOfType<AcceptedResult>(result, "Should return 202 Accepted");
        Assert.AreEqual(1, taskQueue.Count, "Should enqueue exactly one background task");
    }

    [TestMethod]
    public async Task LogBatch_AuthenticatedUser_AcceptsAndEnqueuesTask()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Authenticated");
        var (controller, taskQueue) = CreateController(dms);

        // Set up authenticated user context
        var identity = new GenericIdentity("dwgray", "TestAuthentication");
        var principal = new ClaimsPrincipal(identity);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext(principal)
        };

        var events = new List<UsageEventDto>
        {
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Page = "/admin",
                UserAgent = "Mozilla/5.0",
            }
        };

        var eventsJson = JsonSerializer.Serialize(events);

        // Act
        var result = await controller.LogBatch(eventsJson);

        // Assert
        Assert.IsInstanceOfType<AcceptedResult>(result, "Should return 202 Accepted for authenticated user");
        Assert.AreEqual(1, taskQueue.Count, "Should enqueue exactly one background task");
    }

    [TestMethod]
    public async Task LogBatch_MultipleEvents_AcceptsAndEnqueuesTask()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Multiple");
        var (controller, taskQueue) = CreateController(dms);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext()
        };

        var events = new List<UsageEventDto>
        {
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Page = "/page1",
                UserAgent = "Mozilla/5.0"
            },
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000,
                Page = "/page2",
                UserAgent = "Mozilla/5.0"
            },
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 2000,
                Page = "/page3",
                UserAgent = "Mozilla/5.0"
            }
        };

        var eventsJson = JsonSerializer.Serialize(events);

        // Act
        var result = await controller.LogBatch(eventsJson);

        // Assert
        Assert.IsInstanceOfType<AcceptedResult>(result);
        Assert.AreEqual(1, taskQueue.Count, "Should enqueue one task for batch of 3 events");
    }

    [TestMethod]
    public async Task LogBatch_EmptyEvents_ReturnsBadRequest()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Empty");
        var (controller, taskQueue) = CreateController(dms);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext()
        };

        var events = new List<UsageEventDto>();
        var eventsJson = JsonSerializer.Serialize(events);

        // Act
        var result = await controller.LogBatch(eventsJson);

        // Assert
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        var badRequest = (BadRequestObjectResult)result;
        Assert.AreEqual("No events provided", badRequest.Value);
        Assert.AreEqual(0, taskQueue.Count, "Should not enqueue any tasks");
    }

    [TestMethod]
    public async Task LogBatch_NullRequest_ReturnsBadRequest()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Null");
        var (controller, taskQueue) = CreateController(dms);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext()
        };

        // Act
        var result = await controller.LogBatch(null!);

        // Assert
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(0, taskQueue.Count, "Should not enqueue any tasks");
    }

    [TestMethod]
    public async Task LogBatch_TooManyEvents_ReturnsBadRequest()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_TooMany");
        var (controller, taskQueue) = CreateController(dms);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext()
        };

        // Create 101 events (over the limit of 100)
        var events = Enumerable.Range(0, 101).Select(i => new UsageEventDto
        {
            UsageId = Guid.NewGuid().ToString(),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Page = $"/test{i}",
            UserAgent = "Mozilla/5.0"
        }).ToList();

        var eventsJson = JsonSerializer.Serialize(events);

        // Act
        var result = await controller.LogBatch(eventsJson);

        // Assert
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        var badRequest = (BadRequestObjectResult)result;
        Assert.AreEqual("Batch size exceeds limit (100 events)", badRequest.Value);
        Assert.AreEqual(0, taskQueue.Count, "Should not enqueue any tasks for oversized batch");
    }

    [TestMethod]
    public async Task LogBatch_AntiforgeryValidationFails_ReturnsBadRequestWithoutEnqueueing()
    {
        // Arrange
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_AntiforgeryFail");
        var failingAntiforgery = new Mock<IAntiforgery>();
        failingAntiforgery
            .Setup(a => a.ValidateRequestAsync(It.IsAny<HttpContext>()))
            .ThrowsAsync(new AntiforgeryValidationException("Simulated antiforgery failure"));

        var (controller, taskQueue) = CreateController(dms, antiforgery: failingAntiforgery.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext()
        };

        var events = new List<UsageEventDto>
        {
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Page = "/test/page",
                UserAgent = "Mozilla/5.0"
            }
        };
        var eventsJson = JsonSerializer.Serialize(events);

        // Act
        var result = await controller.LogBatch(eventsJson);

        // Assert
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        var badRequest = (BadRequestObjectResult)result;
        Assert.AreEqual("Antiforgery validation failed", badRequest.Value);
        Assert.AreEqual(0, taskQueue.Count, "Should not enqueue a task when antiforgery validation fails");
    }

    [TestMethod]
    public void UsageEventDto_RequiredFields_HaveRequiredAttribute()
    {
        // Arrange & Act - Check that required fields have [Required] attribute
        var usageIdProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.UsageId));
        var timestampProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.Timestamp));
        var pageProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.Page));

        // Assert
        Assert.IsNotNull(usageIdProperty, "UsageId property should exist");
        Assert.IsTrue(usageIdProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "UsageId should have [Required] attribute");

        Assert.IsNotNull(timestampProperty, "Timestamp property should exist");
        Assert.IsTrue(timestampProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "Timestamp should have [Required] attribute");

        Assert.IsNotNull(pageProperty, "Page property should exist");
        Assert.IsTrue(pageProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "Page should have [Required] attribute");
    }

    [TestMethod]
    public void UsageEventDto_OptionalFields_DoNotHaveRequiredAttribute()
    {
        // Arrange & Act - Check that optional fields don't have [Required] attribute
        var queryProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.Query));
        var referrerProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.Referrer));
        var filterProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.Filter));
        var userNameProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.UserName));
        // Sent by the client but not stored: the row gets the request's User-Agent header
        var userAgentProperty = typeof(UsageEventDto).GetProperty(nameof(UsageEventDto.UserAgent));

        // Assert
        Assert.IsNotNull(queryProperty, "Query property should exist");
        Assert.IsFalse(queryProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "Query should NOT have [Required] attribute");

        Assert.IsNotNull(referrerProperty, "Referrer property should exist");
        Assert.IsFalse(referrerProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "Referrer should NOT have [Required] attribute");

        Assert.IsNotNull(filterProperty, "Filter property should exist");
        Assert.IsFalse(filterProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "Filter should NOT have [Required] attribute");

        Assert.IsNotNull(userNameProperty, "UserName property should exist");
        Assert.IsFalse(userNameProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "UserName should NOT have [Required] attribute");

        Assert.IsNotNull(userAgentProperty, "UserAgent property should exist");
        Assert.IsFalse(userAgentProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false).Any(),
            "UserAgent should NOT have [Required] attribute");
    }

    [TestMethod]
    public void ToUsageLog_OverLongFields_AreClippedToTheirColumns()
    {
        var dto = new UsageEventDto
        {
            UsageId = new string('u', 50),
            Timestamp = 1700000000000,
            Page = "/song/" + new string('p', 200),
            Query = new string('q', 300),
            Filter = "v2-advanced-----------" + new string('f', 400),
            Referrer = new string('r', 2000),
        };

        var log = UsageLogController.ToUsageLog(dto, "dwgray", new string('a', 300));

        Assert.AreEqual(40, log.UsageId.Length);
        Assert.AreEqual(100, log.Page.Length);
        Assert.AreEqual(256, log.Query.Length);
        Assert.AreEqual(256, log.Filter.Length);
        Assert.AreEqual(1024, log.Referrer.Length);
        Assert.AreEqual(256, log.UserAgent.Length);
        Assert.AreEqual("dwgray", log.UserName);
    }

    [TestMethod]
    [DataRow(null, "/song", "agent", 1700000000000L)]
    [DataRow("abc", "", "agent", 1700000000000L)]
    [DataRow("abc", "/song", null, 1700000000000L)]
    [DataRow("abc", "/song", "agent", long.MaxValue)]
    [DataRow("abc", "/song", "agent", long.MinValue)]
    public void ToUsageLog_MalformedEvent_IsSkipped(string usageId, string page, string userAgent, long timestamp)
    {
        var dto = new UsageEventDto
        {
            UsageId = usageId, Page = page, Timestamp = timestamp,
        };

        Assert.IsNull(UsageLogController.ToUsageLog(dto, null, userAgent));
    }

    [TestMethod]
    public void ToUsageLog_ShortAndMissingFields_AreKept()
    {
        var dto = new UsageEventDto
        {
            UsageId = "abc", Timestamp = 1700000000000, Page = "/song", UserAgent = "agent",
        };

        var log = UsageLogController.ToUsageLog(dto, null, "agent");

        Assert.AreEqual("/song", log.Page);
        Assert.IsNull(log.Filter);
        Assert.IsNull(log.UserName);
    }

    [TestMethod]
    public void ToUsageLog_FutureTimestamp_IsDatedNow()
    {
        var dto = new UsageEventDto
        {
            UsageId = "abc", Page = "/song",
            Timestamp = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds(),
        };

        var log = UsageLogController.ToUsageLog(dto, null, "agent");

        Assert.IsTrue(log.Date <= DateTimeOffset.UtcNow, $"dated {log.Date:u}, in the future");
        Assert.IsTrue(log.Date > DateTimeOffset.UtcNow.AddMinutes(-1), $"dated {log.Date:u}, not now");
    }

    [TestMethod]
    public void ToUsageLog_StoresTheRequestsUserAndAgent_NotTheClaimedOnes()
    {
        var dto = new UsageEventDto
        {
            UsageId = "abc", Timestamp = 1700000000000, Page = "/song",
            UserAgent = "claimed-agent", UserName = "claimed-user",
        };

        var anonymous = UsageLogController.ToUsageLog(dto, null, "header-agent");
        Assert.IsNull(anonymous.UserName, "an anonymous request can't name a user");
        Assert.AreEqual("header-agent", anonymous.UserAgent);

        var signedIn = UsageLogController.ToUsageLog(dto, "dwgray", "header-agent");
        Assert.AreEqual("dwgray", signedIn.UserName);
    }

    [TestMethod]
    [DataRow("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [DataRow("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/120.0.0.0 Safari/537.36")]
    [DataRow("")]
    public async Task LogBatch_BotAgent_AcceptsWithoutEnqueueing(string agent)
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Bot");

        // A bot is turned away before the antiforgery check, so it doesn't log a warning either.
        var failingAntiforgery = new Mock<IAntiforgery>();
        failingAntiforgery
            .Setup(a => a.ValidateRequestAsync(It.IsAny<HttpContext>()))
            .ThrowsAsync(new AntiforgeryValidationException("Simulated antiforgery failure"));
        var (controller, taskQueue) = CreateController(dms, antiforgery: failingAntiforgery.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext(agent: agent)
        };

        var events = new List<UsageEventDto>
        {
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Page = "/test/page",
                UserAgent = BrowserAgent
            }
        };

        var result = await controller.LogBatch(JsonSerializer.Serialize(events));

        Assert.IsInstanceOfType<AcceptedResult>(result, "A bot gets the same answer as a person");
        Assert.AreEqual(0, taskQueue.Count, "Nothing is written for a bot");
        failingAntiforgery.Verify(a => a.ValidateRequestAsync(It.IsAny<HttpContext>()), Times.Never);
    }

    [TestMethod]
    public async Task LogBatch_SignedInUserWithABotLikeAgent_IsStillLogged()
    {
        // The crawler lists can match a real browser build, so signed-in users skip the bot check
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_SignedInBotAgent");
        var (controller, taskQueue) = CreateController(dms);

        var principal = new ClaimsPrincipal(new GenericIdentity("dwgray", "TestAuthentication"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = BrowserHttpContext(principal, "Mozilla/5.0 (Linux; Android 10; CUBOT_X30)")
        };

        var events = new List<UsageEventDto>
        {
            new() {
                UsageId = Guid.NewGuid().ToString(),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Page = "/test/page",
            }
        };

        var result = await controller.LogBatch(JsonSerializer.Serialize(events));

        Assert.IsInstanceOfType<AcceptedResult>(result);
        Assert.AreEqual(1, taskQueue.Count, "A signed-in user's views are kept");
    }

    private static IConfiguration CappedConfiguration(int idLimit) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [UsageLogCap.IdLimitKey] = idLimit.ToString(),
                [UsageLogCap.AddressLimitKey] = "1000",
            })
            .Build();

    private static string Batch(string usageId, int count) =>
        JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new UsageEventDto
        {
            UsageId = usageId,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + i,
            Page = $"/page{i}",
        }).ToList());

    [TestMethod]
    public async Task LogBatch_AnonymousOverTheDailyCap_AcceptsWithoutEnqueueing()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_Capped");
        var (controller, taskQueue) = CreateController(dms, CappedConfiguration(idLimit: 5));
        var httpContext = BrowserHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        var usageId = Guid.NewGuid().ToString();

        Assert.IsInstanceOfType<AcceptedResult>(await controller.LogBatch(Batch(usageId, 5)));
        Assert.AreEqual(1, taskQueue.Count, "The first five events are within the cap");

        var result = await controller.LogBatch(Batch(usageId, 5));

        Assert.IsInstanceOfType<AcceptedResult>(result, "A capped client still gets 202");
        Assert.AreEqual(1, taskQueue.Count, "Nothing is queued once the id is over its cap");
    }

    [TestMethod]
    public async Task LogBatch_SignedInUser_IsNotCapped()
    {
        var dms = await DanceMusicTester.CreateServiceWithUsers("UsageLog_SignedInNotCapped");
        var (controller, taskQueue) = CreateController(dms, CappedConfiguration(idLimit: 1));
        var principal = new ClaimsPrincipal(new GenericIdentity("dwgray", "TestAuthentication"));
        controller.ControllerContext = new ControllerContext { HttpContext = BrowserHttpContext(principal) };
        var usageId = Guid.NewGuid().ToString();

        await controller.LogBatch(Batch(usageId, 3));
        await controller.LogBatch(Batch(usageId, 3));

        Assert.AreEqual(2, taskQueue.Count, "A signed-in user's views are always kept");
    }
}
