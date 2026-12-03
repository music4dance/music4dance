using Microsoft.AspNetCore.Mvc.Core.Infrastructure;
using Microsoft.AspNetCore.Mvc.Filters;

namespace m4d.Utilities;

/// <summary>
/// Marks a response rejected for a bad or missing antiforgery token, so the client can tell it
/// from any other 400, fetch a fresh token (which also sets a new cookie) and retry once
/// (ClientApp/src/models/MenuContext.ts, axiosXsrf). The usual cause is a session cookie the
/// browser dropped while the page, or the token kept in sessionStorage, outlived it.
/// </summary>
public static class AntiforgeryFailure
{
    public const string HeaderName = "X-Antiforgery-Failed";

    public static void MarkResponse(HttpResponse response) => response.Headers[HeaderName] = "1";
}

/// <summary>
/// Adds <see cref="AntiforgeryFailure.HeaderName"/> to the 400 that [ValidateAntiForgeryToken]
/// returns. That rejection short-circuits as an authorization filter, so only an always-run
/// result filter sees it.
/// </summary>
public class AntiforgeryFailureHeaderFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is IAntiforgeryValidationFailedResult)
        {
            AntiforgeryFailure.MarkResponse(context.HttpContext.Response);
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
