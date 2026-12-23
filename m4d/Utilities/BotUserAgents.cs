namespace m4d.Utilities;

/// <summary>
/// The user-agent fragments the code itself knows as bots, in one place. The usage log checks a
/// beacon's real User-Agent header against these (and the configured
/// <see cref="BotFilterInfo"/> lists, through <see cref="SpiderManager.IsSpider"/>) before writing
/// anything, and the admin usage pages filter stored rows with the same list.
/// </summary>
public static class BotUserAgents
{
    /// <summary>
    /// Named crawlers that never need to sign in. RateLimitingMiddleware answers these on Identity
    /// pages with a static page instead of a redirect loop. "whatsapp" and "instagram" are left out
    /// on purpose: they appear in the in-app browser user agents of real people.
    /// </summary>
    public static readonly IReadOnlyList<string> KnownCrawlers =
    [
        // Meta / Facebook
        "facebookexternalhit",
        "facebot",
        "meta-externalagent",
        "meta-externalfetcher",
        // Google
        "googlebot",
        // OpenAI
        "gptbot",
        // Moz
        "dotbot",
        // Sogou
        "sogou",
        // Huawei / Petal Search
        "petalbot",
        // NewsAI
        "newsai",
    ];

    /// <summary>
    /// Generic markers of automation: the admin pages' old pattern list and the browser-side check
    /// in useUsageTracking.ts. Lower case; matched as substrings.
    /// </summary>
    public static readonly IReadOnlyList<string> GenericFragments =
    [
        "bot",
        "spider",
        "crawl",
        "slurp",
        "mediapartners",
        "headless",
        "phantomjs",
        "puppeteer",
        "selenium",
        "webdriver",
    ];

    /// <summary>Every fragment, lower case, without duplicates.</summary>
    public static readonly IReadOnlyList<string> Fragments =
        [.. GenericFragments.Concat(KnownCrawlers).Distinct()];

    /// <summary>True when the user agent contains a known fragment (case ignored).</summary>
    public static bool MatchesFragment(string userAgent)
    {
        if (string.IsNullOrEmpty(userAgent))
        {
            return false;
        }

        var agent = userAgent.ToLowerInvariant();
        return Fragments.Any(agent.Contains);
    }

    /// <summary>
    /// True for an empty user agent, one the configured bot filter matches, or one with a known
    /// fragment. Doesn't add to the bot report.
    /// </summary>
    public static bool IsBot(string userAgent, IConfiguration configuration)
    {
        return SpiderManager.IsSpider(userAgent, configuration) || MatchesFragment(userAgent);
    }

    /// <summary>
    /// A SQL condition, starting with AND, that keeps or drops rows whose user agent has a known
    /// fragment. Built only from the constants above, never from input. SQL Server's default
    /// collation is case-insensitive, so the lower-case fragments match any case.
    /// </summary>
    public static string SqlFilter(bool botsOnly, string column)
    {
        return botsOnly
            ? "AND (" + string.Join(" OR ", Fragments.Select(f => $"{column} LIKE '%{f}%'")) + ")"
            : string.Join(" ", Fragments.Select(f => $"AND {column} NOT LIKE '%{f}%'"));
    }
}
