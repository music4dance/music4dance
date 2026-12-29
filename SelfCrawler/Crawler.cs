using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;

using System.Diagnostics;

namespace SelfCrawler;

public static class DriverHelpers
{
    public static void SetTimeouts(this IWebDriver driver, TimeSpan timeout)
    {
        var timeouts = driver.Manage().Timeouts();
        timeouts.PageLoad = timeout;
        timeouts.AsynchronousJavaScript = timeout;
        timeouts.ImplicitWait = timeout;
    }

    public static void LogTimeouts(this IWebDriver driver)
    {
        var timeouts = driver.Manage().Timeouts();

        Debug.WriteLine($"PageLoad: {timeouts.PageLoad}");
        Debug.WriteLine($"AsynchronousJavaScript: {timeouts.AsynchronousJavaScript}");
        Debug.WriteLine($"ImplicitWait: {timeouts.ImplicitWait}");
    }
}

/// <summary>
/// Crawler settings from environment variables, so an unattended run can change them without a
/// code change. Unset, they give the manual defaults: the local dev server in a visible Chrome
/// window. The Indexer reads all of them; the error checker's deployed-site runs read
/// <see cref="Root"/> (defaulting to the test site) and <see cref="Headless"/>. The link checker
/// crawls the root it's given, or localhost.
/// </summary>
public static class CrawlerSettings
{
    public const string DefaultRoot = "https://localhost:5001";

    /// <summary><c>M4D_CRAWL_ROOT</c>: the site to crawl, e.g. https://msc4dnc.azurewebsites.net.</summary>
    public static string Root => RootOr(DefaultRoot);

    /// <summary><c>M4D_CRAWL_ROOT</c>, or <paramref name="fallback"/> when it isn't set.</summary>
    public static string RootOr(string fallback) =>
        (Environment.GetEnvironmentVariable("M4D_CRAWL_ROOT") is { Length: > 0 } root ? root : fallback)
            .TrimEnd('/');

    /// <summary><c>M4D_CRAWL_HEADLESS=true</c>: run Chrome without a window.</summary>
    public static bool Headless => Flag("M4D_CRAWL_HEADLESS");

    public static bool Flag(string name) =>
        bool.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value;
}

public class Crawler<T> : IDisposable
{
    private readonly string _root;
    private const string _altRoot = "https://www.music4dance.net";

    /// <summary>Site-map links to content pages, the ones that belong in site search.</summary>
    public const string ContentLinks = "a.m4d-content";

    /// <summary>Content pages plus the tools, forms and lists that are only checked for errors.</summary>
    public const string CheckedLinks = "a.m4d-content, a.m4d-check";

    private readonly ChromeDriver _driver;

    public Crawler() : this(CrawlerSettings.DefaultRoot)
    {
    }

    public Crawler(string root, bool headless = false)
    {
        var chromeOptions = new ChromeOptions();
        chromeOptions.AddArguments("--ignore-certificate-errors");
        if (headless)
        {
            chromeOptions.AddArguments("--headless=new", "--window-size=1920,1080", "--disable-dev-shm-usage");
        }
        chromeOptions.SetLoggingPreference(LogType.Browser, LogLevel.All);
        _driver = new ChromeDriver(
            ChromeDriverService.CreateDefaultService(), chromeOptions, TimeSpan.FromMinutes(2));
        _root = root.TrimEnd('/');
        Console.WriteLine($"Crawling {_root}{(headless ? " (headless)" : "")}");
        _driver.LogTimeouts();
        _driver.SetTimeouts(TimeSpan.FromMinutes(2));
        _driver.LogTimeouts();
    }

    /// <summary>
    /// Appends <paramref name="tag"/> to Chrome's user agent so these requests are easy to find
    /// in the request log, and drops the "Headless" from HeadlessChrome so the BotFilter lists
    /// don't take the crawler for a bot and serve it the bot stub instead of the real page.
    /// </summary>
    public void TagUserAgent(string tag)
    {
        var agent = _driver.ExecuteScript("return navigator.userAgent") as string
            ?? throw new InvalidOperationException("Chrome didn't report its user agent");
        agent = $"{agent.Replace("HeadlessChrome", "Chrome")} {tag}";
        _ = _driver.ExecuteCdpCommand("Emulation.setUserAgentOverride", new() { ["userAgent"] = agent });
        Console.WriteLine($"User agent: {agent}");
    }

    /// <summary>
    /// Stops Chrome from requesting anything matching <paramref name="patterns"/> (<c>*</c> is a
    /// wildcard). The page sees a blocked request as a failed one.
    /// </summary>
    public void BlockUrls(params string[] patterns)
    {
        _ = _driver.ExecuteCdpCommand("Network.enable", []);
        _ = _driver.ExecuteCdpCommand("Network.setBlockedURLs", new() { ["urls"] = patterns });
    }

    public void Dispose()
    {
        _driver.Quit();
        _driver.Dispose();
    }

    public List<T> CrawlPages(Func<string, string, IWebDriver, T> crawl,
        Action<IWebDriver>? siteMapLoaded = null, string links = ContentLinks)
    {
        _driver.Navigate().GoToUrl($"{_root}/home/sitemap");

        var elements = _driver.FindElements(By.CssSelector(links));
        Assert.IsNotNull(elements);
        siteMapLoaded?.Invoke(_driver);

        var references = new List<string>();

        foreach (var element in elements)
        {
            var reference = element?.GetDomProperty("href");
            if (reference == null)
            {
                continue;
            }
            Console.WriteLine($"{element?.Text} @ {reference}");

            references.Add(RemoveRoot(reference));
        }

        // The site map can link one page from two places; crawl it once
        var pages = references.Distinct().Select(p => crawl(p, _root, _driver));

        return [.. pages];
    }

    public T SinglePage(Func<string, string, IWebDriver, T> crawl, string url)
    {
        return crawl(url, _root, _driver);
    }

    public IWebElement? TryFindElement(By by)
    {
        try
        {
            return _driver.FindElement(by);
        }
        catch
        {
            return null;
        }
    }

    public bool IsSelfReference(string url)
    {
        return url.StartsWith(_root, StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith(_altRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The path of a URL on this site, whichever of its host names the link used.</summary>
    public string RemoveRoot(string url)
    {
        if (url.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
        {
            return url[_root.Length..];
        }

        if (url.StartsWith(_altRoot, StringComparison.OrdinalIgnoreCase))
        {
            return url[_altRoot.Length..];
        }
        return url;
    }

    internal void NavigateTo(string relativePath, string root)
    {
        PageChecker.NavigateTo(relativePath, root, _driver);
    }
}
