using System.Collections.Concurrent;
using System.Diagnostics;

using Azure.Core;

using m4d.Utilities;

using AccessToken = Azure.Core.AccessToken;

namespace m4d.Configuration;

/// <summary>
/// Wraps the app's shared Azure credential and logs a Warning each time it hands out a new token,
/// or takes longer than <see cref="DefaultSlowThreshold"/> to answer, with how long the call took
/// and the token's expiry and refresh times. A diagnostic: Search-backed pages stall for 6–22 s
/// about every 13 hours, on a schedule that survives restarts, while the Search service's own
/// latency stays flat (architecture/runbooks/read-production-logs.md, the <c>Response … took</c>
/// row). The working theory is that a managed-identity token refresh holds the requests; these
/// lines, lined up with the app request log, confirm or rule it out. Never logs the token itself.
/// </summary>
/// <remarks>
/// The Azure clients cache tokens (BearerTokenAuthenticationPolicy), so the credential is only
/// called when a client needs a new one: a few calls per scope a day, plus one per scope at
/// startup. Calls made before the app's logger factory exists (App Configuration's first load)
/// go to the console instead.
/// </remarks>
public sealed class TimedTokenCredential : TokenCredential
{
    internal static readonly TimeSpan DefaultSlowThreshold = TimeSpan.FromSeconds(1);

    private readonly TokenCredential _inner;
    private readonly Func<ILogger> _logger;
    private readonly TimeSpan _slowThreshold;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastExpiry = new();

    public TimedTokenCredential(TokenCredential inner, Func<ILogger> logger = null,
        TimeSpan? slowThreshold = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger ?? (() => ApplicationLogging.LoggerFactory?.CreateLogger<TimedTokenCredential>());
        _slowThreshold = slowThreshold ?? DefaultSlowThreshold;
    }

    public override AccessToken GetToken(TokenRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        AccessToken token;
        try
        {
            token = _inner.GetToken(requestContext, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up (a visitor disconnected, a startup timeout): not a credential failure
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(requestContext, Stopwatch.GetElapsedTime(start), ex);
            throw;
        }

        Record(requestContext, token, Stopwatch.GetElapsedTime(start));
        return token;
    }

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        AccessToken token;
        try
        {
            token = await _inner.GetTokenAsync(requestContext, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up (a visitor disconnected, a startup timeout): not a credential failure
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(requestContext, Stopwatch.GetElapsedTime(start), ex);
            throw;
        }

        Record(requestContext, token, Stopwatch.GetElapsedTime(start));
        return token;
    }

    private static string Scopes(TokenRequestContext context) =>
        string.Join(" ", context.Scopes ?? []);

    // A request for the same scopes with another tenant or a claims challenge gets its own token,
    // so it's tracked separately; otherwise alternating requests would each look like a new token
    private static string CacheKey(TokenRequestContext context) =>
        $"{Scopes(context)}|{context.TenantId}|{context.Claims}";

    // Logging must never cost the caller its token: a disposed logger factory at shutdown, or a
    // console that throws, is swallowed here
    private void Record(TokenRequestContext context, AccessToken token, TimeSpan elapsed)
    {
        try
        {
            LogToken(context, token, elapsed);
        }
        catch (Exception)
        {
            // Diagnostic only
        }
    }

    private void RecordFailure(TokenRequestContext context, TimeSpan elapsed, Exception ex)
    {
        try
        {
            LogFailure(context, elapsed, ex);
        }
        catch (Exception)
        {
            // Diagnostic only; the caller still gets the original exception
        }
    }

    private void LogToken(TokenRequestContext context, AccessToken token, TimeSpan elapsed)
    {
        var scopes = Scopes(context);
        DateTimeOffset? previous = null;
        _ = _lastExpiry.AddOrUpdate(CacheKey(context), token.ExpiresOn, (_, old) =>
        {
            previous = old;
            return token.ExpiresOn;
        });

        var isNew = previous != token.ExpiresOn;
        var isSlow = elapsed >= _slowThreshold;
        if (!isNew && !isSlow)
        {
            return;
        }

        var reason = isNew && isSlow ? "new token, slow" : isNew ? "new token" : "slow";
        const string format =
            "Azure token for {Scopes} took {ElapsedMs} ms ({Reason}): expires {ExpiresOn:u}, refresh on {RefreshOn:u}, previous expiry {PreviousExpiresOn:u}";
        var elapsedMs = (long)elapsed.TotalMilliseconds;
        var logger = _logger();
        if (logger != null)
        {
            logger.LogWarning(format, scopes, elapsedMs, reason, token.ExpiresOn, token.RefreshOn,
                previous);
        }
        else
        {
            Console.WriteLine(
                $"[Azure] Token for {scopes} took {elapsedMs} ms ({reason}): expires {token.ExpiresOn:u}, refresh on {token.RefreshOn:u}, previous expiry {previous:u}");
        }
    }

    private void LogFailure(TokenRequestContext context, TimeSpan elapsed, Exception ex)
    {
        var scopes = Scopes(context);
        var elapsedMs = (long)elapsed.TotalMilliseconds;
        var logger = _logger();
        if (logger != null)
        {
            logger.LogWarning(ex, "Azure token for {Scopes} failed after {ElapsedMs} ms", scopes, elapsedMs);
        }
        else
        {
            Console.WriteLine(
                $"[Azure] Token for {scopes} failed after {elapsedMs} ms: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
