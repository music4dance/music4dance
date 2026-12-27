using m4d.Security;
using m4d.ViewModels;

namespace m4d.Utilities;

public class BotFilterInfo
{
    public const string SectionName = "Configuration:BotFilter";

    public string ExcludeTokens { get; set; }
    public string ExcludeFragments { get; set; }
    public string BadFragments { get; set; }

    public IReadOnlyList<string> ExcludeTokenList => ListFromString(ExcludeTokens);
    public IReadOnlyList<string> ExcludeFragmentList => ListFromString(ExcludeFragments);
    public IReadOnlyList<string> BadFragmentList => ListFromString(BadFragments);

    private static IReadOnlyList<string> ListFromString(string value) =>
        value != null
        ? value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : new List<string>();
}

public static class SpiderManager
{
    public static DateTime StartTime => GlobalState.StartTime;
    public static TimeSpan UpTime => GlobalState.UpTime;

    public static bool CheckAnySpiders(string userAgent, IConfiguration configuration)
    {
        return CheckSpiders(userAgent, false, configuration);
    }

    public static bool CheckBadSpiders(string userAgent, IConfiguration configuration)
    {
        return CheckSpiders(userAgent, true, configuration);
    }

    /// <summary>
    /// The same classification as <see cref="CheckAnySpiders"/>, without adding to the bot
    /// report. For callers that look at a request a controller will classify again, such as
    /// CrawlerThrottleMiddleware.
    /// </summary>
    public static bool IsSpider(string userAgent, IConfiguration configuration)
    {
        return CheckSpiders(userAgent, false, configuration, record: false);
    }

    /// <summary>
    /// Known crawler user-agent fragments: bots that should never need to authenticate.
    /// RateLimitingMiddleware returns a clean 200 HTML response to them on identity pages
    /// instead of a redirect loop. A fragment must not match a real browser: "whatsapp" and
    /// "instagram" are deliberately left out because those tokens appear in in-app browser
    /// user agents for real users, and we don't want to short-circuit their Identity flow.
    /// </summary>
    public static readonly IReadOnlyList<string> KnownCrawlerFragments =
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
        // Sogou's crawler ("Sogou web spider/4.0"). Not a bare "sogou": that also matches the
        // Sogou Mobile Browser ("SogouMSE,SogouMobileBrowser/5.x"), which real people use
        "sogou web spider",
        // Huawei / Petal Search
        "petalbot",
        // NewsAI
        "newsai"
    ];

    /// <summary>
    /// True when the user agent contains one of <see cref="KnownCrawlerFragments"/>. An empty
    /// user agent isn't a known crawler.
    /// </summary>
    public static bool IsKnownCrawler(string userAgent)
    {
        if (string.IsNullOrEmpty(userAgent))
        {
            return false;
        }

        var agent = userAgent.ToLowerInvariant();
        return KnownCrawlerFragments.Any(agent.Contains);
    }

    /// <summary>
    /// The tags our own automated tools add to their user agent: the error check, the page
    /// indexer and the deploy smoke test. The first two otherwise look like Chrome, so that they
    /// get the real pages. Only <see cref="IsCrawler"/> reads this list, which keeps them out of
    /// the usage and search logs without changing what they're served.
    /// </summary>
    public static readonly IReadOnlyList<string> OwnToolFragments =
    [
        "m4d-error-checker",
        "m4d-indexer",
        "music4dance-deploy-smoke"
    ];

    /// <summary>
    /// The widest crawler check: <see cref="IsSpider"/> (the BotFilter lists, and an empty user
    /// agent), <see cref="KnownCrawlerFragments"/>, <see cref="OwnToolFragments"/>, or a crawler
    /// named in CrawlerThrottle's AgentLimits. Meta's AI crawlers (meta-externalagent, meta-webindexer) say neither "bot"
    /// nor "spider", so the BotFilter lists miss them and they get real search pages. For
    /// callers that only want to leave crawlers out of something, like search logging; it
    /// doesn't add to the bot report. AgentLimits can name a browser build a disguised scraper
    /// uses (chrome/48.0.2564.116), so this can match real visitors on that build: don't apply
    /// it to signed-in users.
    /// </summary>
    public static bool IsCrawler(string userAgent, IConfiguration configuration)
    {
        if (IsSpider(userAgent, configuration) || IsKnownCrawler(userAgent))
        {
            return true;
        }

        var agent = userAgent.ToLowerInvariant();
        if (OwnToolFragments.Any(agent.Contains))
        {
            return true;
        }

        return CrawlerThrottleOptions.FromConfiguration(configuration).AgentLimitList
            .Any(a => agent.Contains(a.Fragment));
    }

    private static bool CheckSpiders(string userAgent, bool badOnly, IConfiguration configuration,
        bool record = true)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            if (record)
            {
                EmptyAgents += 1;
            }
            return true;
        }

        var agent = userAgent.ToLowerInvariant();
        var botFilter = configuration
            .GetSection(BotFilterInfo.SectionName).Get<BotFilterInfo>() ?? new BotFilterInfo();

        if (!botFilter.ExcludeFragmentList.Any(agent.Contains) &&
            !botFilter.ExcludeTokenList.Any(t => agent.Equals(t)))
        {
            return false;
        }

        if (record)
        {
            lock (s_botHits)
            {
                if (!s_botHits.TryGetValue(agent, out var count))
                {
                    count = 0;
                }

                s_botHits[agent] = count + 1;
            }
        }

        return !badOnly || botFilter.BadFragmentList.Any(agent.Contains);
    }

    public static IEnumerable<BotHitModel> CreateBotReport()
    {
        lock (s_botHits)
        {
            return BotHitModel.Create(UpTime, EmptyAgents, s_botHits);
        }
    }

    private static readonly Dictionary<string, long> s_botHits = [];

    public static int EmptyAgents { get; set; }
}
