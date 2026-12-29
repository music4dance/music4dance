using OpenQA.Selenium;

namespace SelfCrawler;


[TestClass]
public class ErrorChecker : PageChecker, IDisposable
{
    private const string UserAgentTag = "m4d-error-checker";

    // Time for requests a page starts after loading to finish and log any failure
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);

    // How long a page has to show some content, on top of SettleTime
    private static readonly TimeSpan ContentTimeout = TimeSpan.FromSeconds(10);

    // The list the sample song comes from, and how many of its songs to try
    private const string SampleList = "/song";
    private const int MaxSampleSongs = 5;

    private const string SongLinks = "#body-content a[href*='/song/details/']";
    private const string ArtistLinks = "#body-content h1 a[href*='/song/artist?name=']";
    private const string AlbumLinks = "#body-content a[href*='/song/album?title=']";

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
        // Google's reCAPTCHA frames on the register page, when Chrome blocks third-party cookies.
        // Only this message: any other reCAPTCHA error still fails the check.
        @"requestStorageAccess: Permission denied",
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
        // Both, so a page that fails one still reports the other
        return CheckLogs(relativePath, driver) & CheckContent(relativePath, driver);
    }

    protected override string SiteMapLinks => Crawler<bool>.CheckedLinks;

    protected override bool CheckOtherPages(Crawler<bool> crawler) =>
        crawler.SinglePage(CheckSamplePages, SampleList);

    /// <summary>
    /// Checks one song, artist and album page. The site map doesn't list any, so this follows the
    /// links a visitor would: a song from the song list, then its artist and album. Nothing is
    /// hard-coded, because any one song can be merged or deleted.
    /// </summary>
    private bool CheckSamplePages(string listPath, string root, IWebDriver driver)
    {
        var passed = CrawlPage(listPath, root, driver);

        var songs = FindLinks(SongLinks, driver)
            .DistinctBy(l => l.Path).Take(MaxSampleSongs).ToList();
        foreach (var song in songs)
        {
            passed &= CrawlPage(song.Path, root, driver);
            // When search is down the song page is a 200 with no song on it
            passed &= Expect(
                Text("#body-content h1", driver).Contains(song.Text, StringComparison.Ordinal),
                song.Path, $"the heading doesn't name the song '{song.Text}'");

            var artist = FindLinks(ArtistLinks, driver).FirstOrDefault();
            var album = FindLinks(AlbumLinks, driver).FirstOrDefault();
            if (artist == null || album == null)
            {
                continue;
            }

            return passed & CheckSongListPage(artist.Path, root, driver)
                & CheckSongListPage(album.Path, root, driver);
        }

        return Expect(false, listPath,
            $"none of the first {songs.Count} songs links to both an artist and an album");
    }

    // An artist or album page that rendered lists at least the song that linked to it
    private bool CheckSongListPage(string relativePath, string root, IWebDriver driver)
    {
        return CrawlPage(relativePath, root, driver)
            & Expect(FindLinks(SongLinks, driver).Count > 0, relativePath, "no songs on the page");
    }

    /// <summary>
    /// Fails a page with nothing in its #body-content: the Vue app didn't mount, which can happen
    /// without anything in the console.
    /// </summary>
    private bool CheckContent(string relativePath, IWebDriver driver)
    {
        var deadline = DateTime.UtcNow + ContentTimeout;
        while (Text("#body-content", driver).Length == 0)
        {
            if (DateTime.UtcNow > deadline)
            {
                return Expect(false, relativePath, "the page has no content");
            }
            Thread.Sleep(250);
        }
        return true;
    }

    private bool Expect(bool condition, string relativePath, string problem)
    {
        if (!condition)
        {
            TestContext?.WriteLine($"FAILED (CONTENT): {relativePath}: {problem}");
        }
        return condition;
    }

    private sealed record PageLink(string Path, string Text);

    // These query with script because FindElement waits out the driver's two-minute implicit
    // wait when nothing matches
    private List<PageLink> FindLinks(string selector, IWebDriver driver)
    {
        var links = (IEnumerable<object>)((IJavaScriptExecutor)driver).ExecuteScript(
            "return Array.from(document.querySelectorAll(arguments[0]))" +
            ".filter(a => a.textContent.trim()).map(a => [a.href, a.textContent])", selector)!;
        return
        [
            .. links.Cast<IEnumerable<object>>().Select(l => l.Cast<string>().ToArray())
                .Select(l => new PageLink(Crawler!.RemoveRoot(l[0]), Normalize(l[1])))
        ];
    }

    /// <summary>The text of the first match, or an empty string if there isn't one.</summary>
    private static string Text(string selector, IWebDriver driver)
    {
        return Normalize((string)((IJavaScriptExecutor)driver).ExecuteScript(
            "return document.querySelector(arguments[0])?.textContent ?? ''", selector)!);
    }

    private static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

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
