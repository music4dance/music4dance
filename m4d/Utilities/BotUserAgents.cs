namespace m4d.Utilities;

/// <summary>
/// The user-agent fragments the usage log treats as bots, in one place. The batch endpoint checks a
/// beacon's real User-Agent header with <see cref="IsBot"/> before writing anything, and the admin
/// usage pages filter stored rows with <see cref="SqlFilter"/>. The named crawlers live in
/// <see cref="SpiderManager.KnownCrawlerFragments"/>, which the identity short-circuit also uses.
/// </summary>
public static class BotUserAgents
{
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
        [.. GenericFragments.Concat(SpiderManager.KnownCrawlerFragments).Distinct()];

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
    /// True for anything <see cref="SpiderManager.IsCrawler"/> calls a crawler (an empty user
    /// agent, the configured BotFilter lists, the known crawlers, our own tools in
    /// <see cref="SpiderManager.OwnToolFragments"/>, CrawlerThrottle's AgentLimits)
    /// or one with a generic automation fragment. Doesn't add to the bot report. AgentLimits can
    /// name a browser build real people use, so, like search logging, apply it only to
    /// anonymous requests.
    /// </summary>
    public static bool IsBot(string userAgent, IConfiguration configuration)
    {
        return SpiderManager.IsCrawler(userAgent, configuration) || MatchesFragment(userAgent);
    }

    /// <summary>
    /// A SQL condition, starting with AND, that keeps or drops rows whose user agent has a known
    /// fragment. Built only from the constants above, never from input. A missing (NULL) user
    /// agent counts as empty, so those rows aren't bots. It lower-cases the column and compares
    /// bytes (a BIN2 collation), which costs much less CPU than the database's default collation:
    /// on production's S0 the usage summary took 14 s with the default collation, 1.4 s with BIN2
    /// and 0.16 s with no bot filter.
    /// </summary>
    public static string SqlFilter(bool botsOnly, string column)
    {
        var agent = $"LOWER(ISNULL({column}, '')) COLLATE Latin1_General_BIN2";
        return botsOnly
            ? "AND (" + string.Join(" OR ", Fragments.Select(f => $"{agent} LIKE '%{f}%'")) + ")"
            : string.Join(" ", Fragments.Select(f => $"AND {agent} NOT LIKE '%{f}%'"));
    }
}
