namespace SelfCrawler;

/// <summary>
/// Sorts a browser console message by the host that caused it. Chrome starts a message with the
/// URL of the script or request behind it. Only the hosts listed here are excused: anything else,
/// including a CDN the pages depend on, still fails the check.
/// </summary>
public static class ThirdPartyLogs
{
    // Never requested, to keep the checker's visits out of Analytics
    private static readonly string[] BlockedHosts =
    [
        "googletagmanager.com",
        "google-analytics.com",
    ];

    // Ads and the old-browser notice: a page works without them, and we can't fix what they log
    private static readonly string[] IgnoredHosts =
    [
        "googlesyndication.com",
        "doubleclick.net",
        "adtrafficquality.google",
        "amazon-adsystem.com",
        "browser-update.org",
    ];

    /// <summary>Patterns that keep Chrome from requesting the blocked hosts.</summary>
    public static string[] BlockedUrlPatterns => [.. BlockedHosts.Select(h => $"*{h}*")];

    /// <summary>True for a message the block itself causes: not worth showing.</summary>
    public static bool IsFromBlockedHost(string message) => IsFrom(message, BlockedHosts);

    /// <summary>True for a message that is shown but doesn't fail the check.</summary>
    public static bool IsFromIgnoredHost(string message) => IsFrom(message, IgnoredHosts);

    private static bool IsFrom(string message, string[] hosts)
    {
        return Uri.TryCreate(message.Split(' ')[0], UriKind.Absolute, out var source) &&
            hosts.Any(h => source.Host.Equals(h, StringComparison.OrdinalIgnoreCase) ||
                source.Host.EndsWith($".{h}", StringComparison.OrdinalIgnoreCase));
    }
}
