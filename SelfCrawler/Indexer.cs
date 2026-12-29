using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;

using m4dModels;

using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

using OpenQA.Selenium;

namespace SelfCrawler;

/// <summary>
/// Builds the pages index behind site search by crawling the site map's content pages. Run by
/// hand (architecture/runbooks/refresh-page-index.md); settings come from environment
/// variables, see <see cref="CrawlerSettings"/>, <see cref="OutputPath"/>,
/// <see cref="AllowShrink"/> and <see cref="WriteIndex"/>. How the index is used:
/// architecture/search/page-search.md.
/// </summary>
[TestClass]
public class Indexer : IDisposable
{
    private const string UserAgentTag = "m4d-indexer";
    private const string DefaultOutputPath = @"C:\Temp\SearchIndex.json";

    // Started on first use, so LoadAndStore (a rollback) doesn't need a working Chrome
    private readonly Lazy<Crawler<PageSearch>> _lazyCrawler = new(StartCrawler);

    // Pages with no #body-content, whose text came from <body>: a sign the page didn't render
    private readonly List<string> _bodyFallbacks = [];

    private Crawler<PageSearch> ActiveCrawler => _lazyCrawler.Value;

    private static Crawler<PageSearch> StartCrawler()
    {
        var crawler = new Crawler<PageSearch>(CrawlerSettings.Root, CrawlerSettings.Headless);
        try
        {
            crawler.TagUserAgent(UserAgentTag);
            return crawler;
        }
        catch
        {
            // Don't leave Chrome running when the crawler can't be set up
            crawler.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_lazyCrawler.IsValueCreated)
        {
            _lazyCrawler.Value.Dispose();
        }
    }

    /// <summary>
    /// <c>M4D_CRAWL_OUTPUT</c>: where a crawl that passes the checks is saved as JSON, and where
    /// LoadAndStore reads from.
    /// </summary>
    private static string OutputPath =>
        Environment.GetEnvironmentVariable("M4D_CRAWL_OUTPUT") is { Length: > 0 } path
            ? path
            : DefaultOutputPath;

    /// <summary>
    /// Where a crawl that fails the checks is saved, beside <see cref="OutputPath"/>, so it
    /// doesn't overwrite the last good crawl.
    /// </summary>
    private static string RejectedPath => Path.ChangeExtension(OutputPath, ".rejected.json");

    /// <summary>
    /// <c>M4D_CRAWL_ALLOW_SHRINK=true</c>: accept a crawl with fewer than
    /// <see cref="PageIndexSync.MinimumCrawlPercent"/>% of the indexed pages, after removing
    /// pages from the site on purpose.
    /// </summary>
    private static bool AllowShrink => CrawlerSettings.Flag("M4D_CRAWL_ALLOW_SHRINK");

    /// <summary>
    /// <c>M4D_CRAWL_WRITE_INDEX=true</c>: allow writes to the live index. Without it the tests that
    /// write fail before they crawl, so running the whole project can't change site search.
    /// </summary>
    private static bool WriteIndex => CrawlerSettings.Flag("M4D_CRAWL_WRITE_INDEX");

    [TestMethod]
    public void CrawlAndStore()
    {
        var client = CreateSearchClient();
        var pages = ActiveCrawler.CrawlPages(CrawlPage);
        ReplaceIndex(client, pages, saveCrawl: true);
    }

    /// <summary>
    /// Crawls and saves without touching the index. With no index to compare against, the
    /// 90% check can't run; the others do, and a crawl that fails them goes to
    /// <see cref="RejectedPath"/>.
    /// </summary>
    [TestMethod]
    public void Crawl()
    {
        var pages = ActiveCrawler.CrawlPages(CrawlPage);
        var problems = PageIndexSync.Problems(pages, 0, _bodyFallbacks);
        SaveCrawl(pages, problems);
        if (problems.Count > 0)
        {
            Assert.Fail($"The crawl ({pages.Count} pages) has problems:\n{string.Join("\n", problems)}");
        }
    }

    [TestMethod]
    public void LoadAndStore()
    {
        var client = CreateSearchClient();
        var pages = LoadPages();
        _bodyFallbacks.AddRange(LoadBodyFallbacks());
        ReplaceIndex(client, pages, saveCrawl: false);
    }

    [TestMethod]
    public void SinglePage()
    {
        var client = CreateSearchClient();
        var url = "/home/readinglist";
        var page = ActiveCrawler.SinglePage(CrawlPage, url);
        var problems = PageIndexSync.Problems([page], 0, _bodyFallbacks);
        if (problems.Count > 0)
        {
            Assert.Fail($"Not uploading {url}:\n{string.Join("\n", problems)}");
        }
        Upload(client, [page.GetEncoded()]);
    }

    /// <summary>
    /// Makes the index match the crawl: uploads every crawled page (replacing what was there)
    /// and deletes the pages the crawl didn't find. Writes nothing if the crawl looks broken.
    /// With <paramref name="saveCrawl"/>, also saves the crawl (see <see cref="SaveCrawl"/>).
    /// </summary>
    private void ReplaceIndex(SearchClient client, List<PageSearch> pages, bool saveCrawl)
    {
        var indexedKeys = GetIndexedKeys(client);

        var problems = PageIndexSync.Problems(pages, indexedKeys.Count, _bodyFallbacks, AllowShrink);
        if (saveCrawl)
        {
            SaveCrawl(pages, problems);
        }
        if (problems.Count > 0)
        {
            Assert.Fail(
                $"Not updating the index ({indexedKeys.Count} pages) from this crawl " +
                $"({pages.Count} pages):\n{string.Join("\n", problems)}");
        }

        var encoded = pages.Select(p => p.GetEncoded()).ToList();
        Upload(client, encoded);

        var stale = PageIndexSync.StaleKeys(encoded.Select(p => p.Url), indexedKeys);
        if (stale.Count > 0)
        {
            Console.WriteLine($"Deleting {stale.Count} pages no longer on the site: {string.Join(", ", stale)}");
            Check(client.DeleteDocuments(nameof(PageSearch.Url), stale, ReportErrors).Value, "delete");
        }

        Console.WriteLine(
            $"Index updated: {encoded.Count} pages uploaded, {stale.Count} deleted " +
            $"(was {indexedKeys.Count})");
    }

    private static void Upload(SearchClient client, List<PageSearch> encoded)
    {
        Check(client.UploadDocuments(encoded, ReportErrors).Value, "upload");
    }

    // Return every document's result rather than throwing on the first failure, so Check can
    // list all the documents that failed
    private static readonly IndexDocumentsOptions ReportErrors = new() { ThrowOnAnyError = false };

    private static void Check(IndexDocumentsResult result, string action)
    {
        var failed = result.Results.Where(r => !r.Succeeded).ToList();
        if (failed.Count > 0)
        {
            Assert.Fail(
                $"{failed.Count} of {result.Results.Count} documents failed to {action}:\n" +
                string.Join("\n", failed.Select(r => $"{r.Key}: {r.Status} {r.ErrorMessage}")));
        }
    }

    private static List<string> GetIndexedKeys(SearchClient client)
    {
        var options = new SearchOptions { Size = 1000 };
        options.Select.Add(nameof(PageSearch.Url));
        var response = client.Search<PageSearch>("*", options);
        return [.. response.Value.GetResults().Select(r => r.Document.Url)];
    }

    /// <summary>
    /// Saves a crawl that passed the checks to <see cref="OutputPath"/>, replacing the last good
    /// one, and a crawl that didn't to <see cref="RejectedPath"/>, leaving the last good one
    /// for a rollback.
    /// </summary>
    private void SaveCrawl(List<PageSearch> pages, IReadOnlyList<string> problems)
    {
        SavePages(pages, problems.Count == 0 ? OutputPath : RejectedPath);
    }

    private void SavePages(List<PageSearch> pages, string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            _ = Directory.CreateDirectory(directory);
        }
        var results = JsonConvert.SerializeObject(pages, Formatting.Indented, CamelCaseSerializerSettings);
        File.WriteAllText(path, results);
        Console.WriteLine($"Saved {pages.Count} pages to {path}");

        // PageSearch has no field for it, so the pages with no #body-content are listed in a
        // file beside the JSON, for LoadAndStore to check
        var fallbackPath = BodyFallbacksPath(path);
        if (_bodyFallbacks.Count > 0)
        {
            File.WriteAllLines(fallbackPath, _bodyFallbacks);
            Console.WriteLine($"Saved {_bodyFallbacks.Count} pages with no #body-content to {fallbackPath}");
        }
        else if (File.Exists(fallbackPath))
        {
            File.Delete(fallbackPath);
        }
    }

    /// <summary>Lists the crawled pages that had no #body-content, beside the JSON.</summary>
    private static string BodyFallbacksPath(string jsonPath) =>
        Path.ChangeExtension(jsonPath, ".nobody.txt");

    private static string[] LoadBodyFallbacks()
    {
        var path = BodyFallbacksPath(OutputPath);
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    private static List<PageSearch> LoadPages()
    {
        var text = File.ReadAllText(OutputPath);
        return JsonConvert.DeserializeObject<List<PageSearch>>(text)
            ?? []; // Ensure a non-null return
    }

    private PageSearch CrawlPage(string relativePath, string root, IWebDriver driver)
    {
        ActiveCrawler.NavigateTo(relativePath, root);
        var description = string.Empty;
        var descriptionElement = TryFindElement(By.CssSelector("meta[name='description']"));
        if (descriptionElement != null)
        {
            description = descriptionElement.GetDomAttribute("content");
        }
        var title = driver.Title.Replace(@" - Music4Dance: Shall we dance...to music?", "");

        // The page's URL as stored: no leading or trailing slash, and "/" as "home"
        var url = (relativePath == "/" ? "/home" : relativePath).Trim('/');

        var content = TryFindElement(By.Id("body-content"));
        if (content == null)
        {
            Console.WriteLine($"{url} has no body-content");
            _bodyFallbacks.Add(url);
            content = TryFindElement(By.TagName("body"));
        }
        var body = content?.Text.Replace(@"\r\n", " ").Replace("\r\n", " ");

        return new PageSearch
        {
            Url = url,
            Title = title,
            Description = description,
            Content = body
        };
    }

    protected static readonly JsonSerializerSettings CamelCaseSerializerSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
        DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate,
        ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy()
        }
    };

    protected IWebElement? TryFindElement(By by)
    {
        return ActiveCrawler.TryFindElement(by);
    }

    // Each test that writes calls this first. It fails rather than reporting the test as skipped,
    // so the Page index workflow can't pass without updating the index.
    private static SearchClient CreateSearchClient(string id = "pages")
    {
        if (!WriteIndex)
        {
            Assert.Fail(
                "This test writes to the live index behind site search. " +
                "Set M4D_CRAWL_WRITE_INDEX=true to allow it.");
        }

        var endpoint = new Uri(@"https://m4d.search.windows.net");
        // Never a managed identity: GitHub's Windows runners are Azure VMs, so the IMDS probe
        // can answer there (or fail without falling through) instead of reaching the Azure CLI
        // sign-in the Page index workflow leaves behind. Locally this changes nothing.
        var credential = new DefaultAzureCredential(
            new DefaultAzureCredentialOptions { ExcludeManagedIdentityCredential = true });

        return new SearchClient(endpoint, id, credential);
    }
}
