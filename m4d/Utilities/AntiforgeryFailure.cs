using System.Globalization;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Core.Infrastructure;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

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

    /// <summary>
    /// Registers <see cref="AntiforgeryFailureHeaderFilter"/> for every controller. As an instance:
    /// Filters.Add&lt;T&gt;() wraps it in a TypeFilterAttribute whose Order (0) hides the filter's own.
    /// </summary>
    public static void AddHeaderFilter(MvcOptions options) =>
        options.Filters.Add(new AntiforgeryFailureHeaderFilter());
}

/// <summary>
/// Adds <see cref="AntiforgeryFailure.HeaderName"/> to the 400 that [ValidateAntiForgeryToken]
/// returns, and logs it (as a warning unless it's an anonymous post with no cookie). That rejection
/// short-circuits as an authorization filter, so only an always-run result filter sees it. It has
/// to run before [ApiController]'s ClientErrorResultFilter (Order -2000), which replaces the
/// antiforgery result with a ProblemDetails one.
/// </summary>
public class AntiforgeryFailureHeaderFilter : IAlwaysRunResultFilter, IOrderedFilter
{
    public int Order => -3000;

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is IAntiforgeryValidationFailedResult)
        {
            AntiforgeryFailure.MarkResponse(context.HttpContext.Response);
            LogFailure(context.HttpContext);
        }
    }

    // The framework logs the rejection at Information, which production doesn't keep, so a plain
    // form post's 400 left no trace of why. An anonymous post with no antiforgery cookie is almost
    // always a bot or a scanner (one that scrapes a form's token keeps no cookies), not a page that
    // went stale, so it stays at Information rather than filling the warnings. Path only: a query
    // string can carry search text.
    private static void LogFailure(HttpContext httpContext)
    {
        var services = httpContext.RequestServices;
        var logger = services?.GetService<ILogger<AntiforgeryFailureHeaderFilter>>();
        if (logger == null)
        {
            return;
        }

        var options = services.GetService<IOptions<AntiforgeryOptions>>()?.Value ?? new AntiforgeryOptions();
        var request = httpContext.Request;
        // The configured name is set at startup; without it, any cookie of the default prefix
        var cookieName = options.Cookie.Name;
        var hasCookie = cookieName != null
            ? request.Cookies.ContainsKey(cookieName)
            : request.Cookies.Keys.Any(k => k.StartsWith(DefaultCookiePrefix, StringComparison.Ordinal));
        // The form is already read by the validation; this never reads the body itself
        var form = httpContext.Features.Get<IFormFeature>()?.Form;
        var hasFormToken = form?.ContainsKey(options.FormFieldName) == true;
        var hasHeaderToken = options.HeaderName != null && request.Headers.ContainsKey(options.HeaderName);
        var authenticated = httpContext.User.Identity?.IsAuthenticated == true;
        var level = authenticated || hasCookie ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level,
            "Antiforgery validation failed for {Method} {Path}. HasAntiforgeryCookie={HasAntiforgeryCookie}, " +
            "HasFormToken={HasFormToken}, HasHeaderToken={HasHeaderToken}, Authenticated={Authenticated}",
            request.Method, LoggablePath(request.Path), hasCookie, hasFormToken, hasHeaderToken, authenticated);
    }

    private const string DefaultCookiePrefix = ".AspNetCore.Antiforgery";

    // The path is percent-decoded, so an encoded newline (or a Unicode line or paragraph separator,
    // which some viewers break on) would start a forged line in the log
    private static string LoggablePath(PathString path) =>
        string.Concat((path.Value ?? string.Empty).Select(c => IsLineBreaking(c) ? '?' : c));

    private static bool IsLineBreaking(char c) =>
        char.IsControl(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
