using System.Net;
using System.Reflection;

using m4d.Utilities;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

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
