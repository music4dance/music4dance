using m4d.Utilities;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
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
}
