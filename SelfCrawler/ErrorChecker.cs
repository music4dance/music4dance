using OpenQA.Selenium;

namespace SelfCrawler;


[TestClass]
public class ErrorChecker : PageChecker, IDisposable
{
    private const string UserAgentTag = "m4d-error-checker";

    // Time for requests a page starts after loading to finish and log any failure
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);

    private readonly string[] _knownLogs =
    [
        @"Ads paused",
        @"""Download the Vue Devtools extension for a better development experience",
        @"""You are running Vue in development mode.",
        @"""[BootstrapVue warn]: tooltip - The provided target is no valid HTML element.""",
        @"https://ir-na.amazon-adsystem.com",
        @"[vite] connecting",
        @"[vite] connected",
        @"Third-party cookie will be blocked",
        @"CSS Hot Reload ignoring",
        @"Ads running",
        @"Ads are",
        @"Usage tracking:",
        // Injected by the Visual Studio / C# Dev Kit dev tooling (Browser Link / hot reload),
        // never served in production; it trips Chrome's "unload is not allowed" policy.
        @"/_vs/browserLink",
    ];

    [TestMethod]
    public void CheckLocalSiteForErrors()
    {
        Assert.IsTrue(CheckSite(new Crawler<bool>()));
    }

    [TestMethod]
    public void CheckLocalPageForErrors()
    {
        Assert.IsTrue(CheckPage(new Crawler<bool>()));
    }

    /// <summary>The site in <c>M4D_CRAWL_ROOT</c>, or the test site.</summary>
    [TestMethod]
    public void CheckDeployedSiteForErrors()
    {
        Assert.IsTrue(CheckSite(StartDeployedCrawler()));
    }

    [TestMethod]
    public void CheckDeployedPageForErrors()
    {
        Assert.IsTrue(CheckPage(StartDeployedCrawler()));
    }

    // M4D_CRAWL_HEADLESS applies here so the Error check workflow can run without a window
    private Crawler<bool> StartDeployedCrawler()
    {
        var root = CrawlerSettings.RootOr(_testUrl);
        // Assigned first, so Dispose closes Chrome if tagging fails
        Crawler = new Crawler<bool>(root, CrawlerSettings.Headless);
        Crawler.TagUserAgent(UserAgentTag);
        Crawler.BlockUrls(ThirdPartyLogs.BlockedUrlPatterns);
        return Crawler;
    }

    protected override bool CrawlPage(string relativePath, string root, IWebDriver driver)
    {
        NavigateTo(relativePath, root, driver);
        return CheckLogs(relativePath, driver);
    }

    protected override bool CheckSiteMap(IWebDriver driver) => CheckLogs("/home/sitemap", driver);

    // TODO: Do we wnat to make LinkChecker also check logs?
    private bool CheckLogs(string relativePath, IWebDriver driver)
    {
        // GetLog empties the log, so anything logged after this is charged to the next page
        Thread.Sleep(SettleTime);
        var logs = driver.Manage().Logs;
        var logEntries = logs.GetLog(LogType.Browser)
            .Where(l => !IsKnownLog(l.Message) && !ThirdPartyLogs.IsFromBlockedHost(l.Message))
            .ToList();

        // An ad or notice script can't fail the check, but what it logged is still shown
        foreach (var entry in logEntries.Where(l => ThirdPartyLogs.IsFromIgnoredHost(l.Message)))
        {
            TestContext?.WriteLine($"Ignored (third party) on {relativePath}: {entry.Message}");
        }
        logEntries = [.. logEntries.Where(l => !ThirdPartyLogs.IsFromIgnoredHost(l.Message))];

        if (logEntries.Count != 0)
        {
            TestContext?.WriteLine($"FAILED (LOGS): {relativePath}");
            foreach (var logEntry in logEntries)
            {
                TestContext?.WriteLine($"{logEntry.Level}: {logEntry.Message}");
            }

            ErrorCount += logEntries.Count;
            if (ErrorCount > 100)
            {
                throw new Exception(
                    $"Something is very wrong, stopping at {ErrorCount} errors");
            }
            return false;
        }

        return true;
    }

    private bool IsKnownLog(string log)
    {
        return _knownLogs.Any(log.Contains);
    }
}
