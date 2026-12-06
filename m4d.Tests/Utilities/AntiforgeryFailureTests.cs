using System.Net;
using System.Reflection;
using System.Security.Claims;

using m4d.Utilities;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

namespace m4d.Tests.Utilities;

[TestClass]
public class AntiforgeryFailureTests
{
    private static (ResultExecutingContext, HttpResponse) Executing(IActionResult result)
    {
        var httpContext = new DefaultHttpContext();
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var context = new ResultExecutingContext(actionContext, [], result, controller: new object());
        return (context, httpContext.Response);
    }

    [TestMethod]
    public void Filter_MarksTheAntiforgeryRejection()
    {
        // What [ValidateAntiForgeryToken] short-circuits with when the token doesn't validate
        var (context, response) = Executing(new AntiforgeryValidationFailedResult());

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        Assert.AreEqual("1", response.Headers[AntiforgeryFailure.HeaderName].ToString());
    }

    // An antiforgery rejection of a POST to path, with the logger (and other services) to see it
    private static (ResultExecutingContext, CapturingLogger) Rejected(string path) => Rejected(path, _ => { });

    private static (ResultExecutingContext, CapturingLogger) Rejected(string path, Action<IServiceCollection> services)
    {
        var logger = new CapturingLogger();
        var (context, _) = Executing(new AntiforgeryValidationFailedResult());
        var collection = new ServiceCollection().AddSingleton(logger.Object);
        services(collection);
        var httpContext = context.HttpContext;
        httpContext.RequestServices = collection.BuildServiceProvider();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = path;
        return (context, logger);
    }

    private static void PostForm(HttpContext httpContext, string tokenField = "__RequestVerificationToken") =>
        httpContext.Features.Set<IFormFeature>(new FormFeature(new FormCollection(
            new Dictionary<string, StringValues> { [tokenField] = "t", ["id"] = "3" })));

    [TestMethod]
    public void Filter_LogsTheRejectionAsAWarning()
    {
        // An admin's form post whose antiforgery cookie had expired: the token came, the cookie didn't
        var (context, logger) = Rejected("/PartnerKeys/DismissUnmatched");
        context.HttpContext.Request.QueryString = new QueryString("?secret=1");
        context.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));
        PostForm(context.HttpContext);

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        var (level, message) = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, level);
        StringAssert.Contains(message, "POST /PartnerKeys/DismissUnmatched.");
        StringAssert.Contains(message, "HasAntiforgeryCookie=False, HasFormToken=True");
        Assert.DoesNotContain("secret", message);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "no token")]
    [DataRow(true, DisplayName = "token scraped from the form")]
    public void Filter_LogsAnAnonymousPostWithNoCookieAsInformation(bool scrapedToken)
    {
        // A bot posting to the login page: no cookie, nobody signed in
        var (context, logger) = Rejected("/Identity/Account/Login");
        if (scrapedToken)
        {
            PostForm(context.HttpContext);
        }

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        Assert.AreEqual(LogLevel.Information, logger.Entries.Single().Level);
    }

    [TestMethod]
    public void Filter_KeepsControlCharactersInThePathOffTheLog()
    {
        // The path arrives percent-decoded, so %0A (or %E2%80%A8, a line separator) would
        // otherwise start a forged log line
        var (context, logger) = Rejected("/Song/Edit/x\n2026-12-06 Warning: fake\u2028y");
        PostForm(context.HttpContext);

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        var message = logger.Entries.Single().Message;
        Assert.DoesNotContain("\n", message);
        Assert.DoesNotContain("\u2028", message);
        StringAssert.Contains(message, "/Song/Edit/x?2026-12-06 Warning: fake?y");
    }

    [TestMethod]
    public void Filter_LooksForTheConfiguredCookie()
    {
        var (context, logger) = Rejected("/PartnerKeys/DismissUnmatched",
            services => services.AddAntiforgery(o => o.Cookie.Name = "__Host-af"));
        context.HttpContext.Request.Headers.Cookie = "__Host-af=c; .AspNetCore.Antiforgery.other=x";
        PostForm(context.HttpContext);

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        // Anonymous, but the cookie came: a real mismatch, so a warning
        var (level, message) = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, level);
        StringAssert.Contains(message, "HasAntiforgeryCookie=True");
    }

    [TestMethod]
    public void Filter_LogsNothingForOtherBadRequests()
    {
        var logger = new CapturingLogger();
        var (context, _) = Executing(new BadRequestObjectResult("Invalid dances"));
        context.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton(logger.Object)
            .BuildServiceProvider();

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        Assert.IsEmpty(logger.Entries);
    }

    // The level and formatted message of each Log call
    private sealed class CapturingLogger
    {
        private readonly Mock<ILogger<AntiforgeryFailureHeaderFilter>> _mock = new();

        public ILogger<AntiforgeryFailureHeaderFilter> Object => _mock.Object;

        public List<(LogLevel Level, string Message)> Entries =>
        [
            .. _mock.Invocations
                .Where(i => i.Method.Name == nameof(ILogger.Log))
                .Select(i => (i.Arguments[0] is LogLevel level ? level : LogLevel.None, $"{i.Arguments[2]}")),
        ];
    }

    [TestMethod]
    public void Filter_LeavesOtherBadRequestsUnmarked()
    {
        // The client retries only a marked 400, so an ordinary one must not look like it
        var (context, response) = Executing(new BadRequestObjectResult("Invalid dances"));

        new AntiforgeryFailureHeaderFilter().OnResultExecuting(context);

        Assert.IsFalse(response.Headers.ContainsKey(AntiforgeryFailure.HeaderName));
    }

    // The unit tests above call the filter on its own. [ApiController] adds a ClientErrorResultFilter
    // that turns the antiforgery 400 into ProblemDetails before a default-ordered filter sees it,
    // so these send requests through the real MVC pipeline.

    [TestMethod]
    public async Task Pipeline_ApiControllerAntiforgeryRejection_IsMarked()
    {
        await using var app = await StartApplication();
        using var response = await app.GetTestClient().GetAsync("/api/antiforgeryprobe/validated");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues(AntiforgeryFailure.HeaderName, out var values),
            "An [ApiController] antiforgery rejection must carry the header");
        Assert.AreEqual("1", values.Single());
    }

    [TestMethod]
    public async Task Pipeline_OtherBadRequest_IsNotMarked()
    {
        await using var app = await StartApplication();
        using var response = await app.GetTestClient().GetAsync("/api/antiforgeryprobe/bad");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(response.Headers.Contains(AntiforgeryFailure.HeaderName));
    }

    private static async Task<WebApplication> StartApplication()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddControllersWithViews(AntiforgeryFailure.AddHeaderFilter)
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.FeatureProviders.Add(new ProbeControllerFeature());
            });
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    // Only the probe controller, so the test host doesn't need the site's services
    private sealed class ProbeControllerFeature : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(AntiforgeryProbeController).GetTypeInfo());
    }
}

// Shaped like the site's API controllers: [ApiController] with [ValidateAntiForgeryToken]
[ApiController]
[Route("api/[controller]")]
public class AntiforgeryProbeController : ControllerBase
{
    [HttpGet("validated")]
    [ValidateAntiForgeryToken]
    public IActionResult Validated() => Ok();

    [HttpGet("bad")]
    public IActionResult Bad() => BadRequest();
}
