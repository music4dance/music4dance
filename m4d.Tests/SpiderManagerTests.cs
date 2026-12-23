using m4d.Utilities;

using Microsoft.Extensions.Configuration;

namespace m4d.Tests;

[TestClass]
public class SpiderManagerTests
{
    private static readonly Dictionary<string, string> _botFilter = new()
    {
        {"Configuration:BotFilter:ExcludeTokens", "alwayson;mediapartners-google"},
        {"Configuration:BotFilter:ExcludeFragments", "spider;bot"},
        {"Configuration:BotFilter:BadFragments", "baiduspider"},
    };

    private static readonly IConfiguration _config =
        new ConfigurationBuilder()
        .AddInMemoryCollection(initialData: _botFilter!)
        .Build();

    [TestMethod]
    public void CheckSpiders_Returns_False_OnBrowserAgent()
    {
        var agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/58.0.3029.110 Safari/537.3";
        var result = SpiderManager.CheckAnySpiders(agent, _config);
        Assert.IsFalse(result);
    }

    [TestMethod]
    public void CheckSpiders_Returns_True_OnGoogleBot()
    {
        var agent = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Googlebot/2.1; +http://www.google.com/bot.html) Chrome/W.X.Y.Z Safari/537.36";
        var result = SpiderManager.CheckAnySpiders(agent, _config);
        Assert.IsTrue(result);
    }

    [TestMethod]
    public void CheckSpiders_Returns_True_OnMediaPartnersBot()
    {
        var agent = "Mediapartners-Google";
        var result = SpiderManager.CheckAnySpiders(agent, _config);
        Assert.IsTrue(result);
    }

    [TestMethod]
    public void CheckBadSpiders_Returns_False_OnGoogleBot()
    {
        var agent = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Googlebot/2.1; +http://www.google.com/bot.html) Chrome/W.X.Y.Z Safari/537.36";
        var result = SpiderManager.CheckBadSpiders(agent, _config);
        Assert.IsFalse(result);
    }

    [TestMethod]
    public void CheckBadSpiders_Returns_True_OnBaiduSpider()
    {
        var agent = "Baiduspider+(+http://www.baidu.com/search/spider.htm);google|baiduspider|baidu|spider|sogou|bing|yahoo|soso|sosospider|360spider|youdao|jikeSpider;)";
        var result = SpiderManager.CheckBadSpiders(agent, _config);
        Assert.IsTrue(result);
    }

    [TestMethod]
    public void CheckSpiders_Returns_False_WhenBotFilterConfigMissing()
    {
        // Simulates Azure App Configuration being unavailable, which is where
        // Configuration:BotFilter is normally sourced from.
        var emptyConfig = new ConfigurationBuilder().Build();
        var agent = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Googlebot/2.1; +http://www.google.com/bot.html) Chrome/W.X.Y.Z Safari/537.36";
        var result = SpiderManager.CheckAnySpiders(agent, emptyConfig);
        Assert.IsFalse(result);
    }

    [TestMethod]
    public void IsSpider_ClassifiesLikeCheckAnySpiders_WithoutRecordingAHit()
    {
        var agent = $"isspider-test-bot/{Guid.NewGuid()}";

        Assert.IsTrue(SpiderManager.IsSpider(agent, _config));
        Assert.IsFalse(SpiderManager.IsSpider("Mozilla/5.0 (Windows NT 10.0) Chrome/130.0", _config));
        Assert.IsFalse(SpiderManager.CreateBotReport().Any(b => b.Agent == agent));

        Assert.IsTrue(SpiderManager.CheckAnySpiders(agent, _config));
        Assert.IsTrue(SpiderManager.CreateBotReport().Any(b => b.Agent == agent));
    }

    private const string MetaExternalAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36 (compatible; meta-externalagent/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/crawler))";

    private const string MetaWebIndexer =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36 (compatible; meta-webindexer/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/crawler))";

    private const string Browser =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36";

    [TestMethod]
    public void IsCrawler_CatchesMetaCrawlers_TheBotFilterListsMiss()
    {
        Assert.IsFalse(SpiderManager.IsSpider(MetaExternalAgent, _config));
        Assert.IsFalse(SpiderManager.IsSpider(MetaWebIndexer, _config));

        // meta-externalagent from the known-crawler list, meta-webindexer from the default
        // CrawlerThrottle:AgentLimits
        Assert.IsTrue(SpiderManager.IsCrawler(MetaExternalAgent, _config));
        Assert.IsTrue(SpiderManager.IsCrawler(MetaWebIndexer, _config));
    }

    [TestMethod]
    public void IsCrawler_IncludesBotFilterMatches_AndEmptyAgents()
    {
        Assert.IsTrue(SpiderManager.IsCrawler("Mozilla/5.0 (compatible; bingbot/2.0)", _config));
        Assert.IsTrue(SpiderManager.IsCrawler("alwayson", _config));
        Assert.IsTrue(SpiderManager.IsCrawler("", _config));
        Assert.IsTrue(SpiderManager.IsCrawler(null, _config));
    }

    [TestMethod]
    public void IsCrawler_ReadsAgentLimitsFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                {"CrawlerThrottle:AgentLimits", "examplecrawler=5"},
            }!)
            .Build();

        Assert.IsTrue(SpiderManager.IsCrawler("Mozilla/5.0 (compatible; ExampleCrawler/1.0)", config));
        Assert.IsFalse(SpiderManager.IsCrawler(MetaWebIndexer, config));
    }

    [TestMethod]
    public void IsCrawler_Returns_False_OnBrowserAgent()
    {
        Assert.IsFalse(SpiderManager.IsCrawler(Browser, _config));
        Assert.IsFalse(SpiderManager.IsCrawler(
            "Mozilla/5.0 (iPhone; CPU iPhone OS 18_7 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Instagram 400.0", _config));
    }

    [TestMethod]
    public void IsKnownCrawler_MatchesTheFragmentList_ButNotEmptyAgents()
    {
        Assert.IsTrue(SpiderManager.IsKnownCrawler(MetaExternalAgent));
        Assert.IsTrue(SpiderManager.IsKnownCrawler("facebookexternalhit/1.1"));
        Assert.IsFalse(SpiderManager.IsKnownCrawler(MetaWebIndexer));
        Assert.IsFalse(SpiderManager.IsKnownCrawler(Browser));
        Assert.IsFalse(SpiderManager.IsKnownCrawler(""));
        Assert.IsFalse(SpiderManager.IsKnownCrawler(null));
    }

    private const string SogouSpider =
        "Sogou web spider/4.0(+http://www.sogou.com/docs/help/webmasters.htm#07)";

    private const string SogouMobileBrowser =
        "Mozilla/5.0 (Linux; Android 10; V2001A) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/75.0.3770.156 Mobile Safari/537.36 SogouMSE,SogouMobileBrowser/5.38.6";

    [TestMethod]
    public void IsKnownCrawler_MatchesSogousCrawler_ButNotItsBrowser()
    {
        Assert.IsTrue(SpiderManager.IsKnownCrawler(SogouSpider));
        Assert.IsFalse(SpiderManager.IsKnownCrawler(SogouMobileBrowser));
    }

    [TestMethod]
    public void IsCrawler_Returns_False_OnSogouMobileBrowser()
    {
        Assert.IsFalse(SpiderManager.IsCrawler(SogouMobileBrowser, _config));
        Assert.IsTrue(SpiderManager.IsCrawler(SogouSpider, _config));
    }

    [TestMethod]
    public void KnownCrawlerFragments_DontMatchRealBrowsers()
    {
        // Every fragment is checked against browser user agents real visitors send, including
        // in-app browsers whose user agents name the app (Instagram, WhatsApp, Sogou)
        string[] browsers =
        [
            Browser,
            SogouMobileBrowser,
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.6943.141 Safari/537.36",
            "Mozilla/5.0 (iPhone; CPU iPhone OS 18_7 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/27.2 Mobile/15E148 Safari/604.1",
            "Mozilla/5.0 (iPhone; CPU iPhone OS 18_7 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Instagram 400.0",
            "WhatsApp/2.24.1 A",
            "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Mobile Safari/537.36 [FBAN/FB4A;FBAV/480.0;]",
        ];

        var matches = browsers.Where(SpiderManager.IsKnownCrawler).ToList();
        Assert.AreEqual(0, matches.Count, "Browser user agents matched: " + string.Join(" | ", matches));
    }
}
