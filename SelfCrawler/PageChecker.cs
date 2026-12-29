using OpenQA.Selenium;

namespace SelfCrawler;


[TestClass]
public abstract class PageChecker : IDisposable
{
    public TestContext? TestContext { get; set; }

    protected Crawler<bool>? Crawler;
    protected readonly HttpClient Client = new();
    protected int ErrorCount;

    protected static readonly string _testUrl = @"https://m4d-test.azurewebsites.net/";

    public PageChecker()
    {
        Client.DefaultRequestHeaders.Add("User-Agent", "Music4Dance.net Link Checker");
        Client.Timeout = TimeSpan.FromMinutes(5);
    }

    public void Dispose()
    {
        Crawler?.Dispose();
    }

    protected bool CheckSite(Crawler<bool> crawler)
    {
        Crawler = crawler;
        var siteMapPassed = true;
        var results = Crawler.CrawlPages(
            CrawlPage, driver => siteMapPassed = CheckSiteMap(driver), SiteMapLinks);
        // A site map that didn't render links nothing, which would otherwise pass
        Assert.AreNotEqual(0, results.Count, "No pages found on the site map");
        var otherPagesPassed = CheckOtherPages(Crawler);
        return siteMapPassed && results.All(r => r) && otherPagesPassed;
    }

    protected bool CheckPage(Crawler<bool> crawler)
    {
        Crawler = crawler;
        var url = "/home/readinglist";
        return Crawler.SinglePage(CrawlPage, url);
    }
    internal static void NavigateTo(string relativePath, string root, IWebDriver driver)
    {
        var sep = relativePath.Contains('?') ? "&" : "?";
        driver.Navigate().GoToUrl($"{root}{relativePath}{sep}flat=true");
    }

    /// <summary>Checks the site map itself, before any of the pages it links are crawled.</summary>
    protected virtual bool CheckSiteMap(IWebDriver driver) => true;

    /// <summary>Selects the site-map links to crawl.</summary>
    protected virtual string SiteMapLinks => Crawler<bool>.ContentLinks;

    /// <summary>Checks pages the site map doesn't link, after the ones it does.</summary>
    protected virtual bool CheckOtherPages(Crawler<bool> crawler) => true;

    protected abstract bool CrawlPage(string relativePath, string root, IWebDriver driver);
}