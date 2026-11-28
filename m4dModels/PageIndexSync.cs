namespace m4dModels;

/// <summary>
/// The checks and key arithmetic for replacing the pages index with a fresh crawl
/// (SelfCrawler's Indexer). A crawl that fails <see cref="Problems"/> must not be written, so
/// a broken crawl (the site down, a challenge page, a sign-in redirect) leaves the previous
/// index in place rather than overwriting or deleting it. See architecture/search/page-search.md.
/// </summary>
public static class PageIndexSync
{
    /// <summary>
    /// A crawl must find at least this percentage of the pages already in the index (rounded
    /// up), unless shrinking is explicitly allowed.
    /// </summary>
    public const int MinimumCrawlPercent = 90;

    // Page titles (less the site suffix) that mean the crawler got something other than the
    // page it asked for: the app's error and sign-in pages, and Cloudflare's challenge and
    // block pages.
    private static readonly string[] s_badTitlePrefixes =
        ["Error", "Log in", "Just a moment", "Attention Required"];

    /// <summary>
    /// Why the crawled <paramref name="pages"/> shouldn't replace an index holding
    /// <paramref name="indexedCount"/> documents; empty when they can.
    /// <paramref name="bodyFallbacks"/> are the URLs whose text came from &lt;body&gt; because
    /// they had no #body-content.
    /// </summary>
    public static IReadOnlyList<string> Problems(
        IReadOnlyCollection<PageSearch> pages, int indexedCount,
        IReadOnlyCollection<string> bodyFallbacks, bool allowShrink = false)
    {
        if (pages.Count == 0)
        {
            return ["The crawl found no pages"];
        }

        var minimum = (indexedCount * MinimumCrawlPercent + 99) / 100;
        string[] shrank = !allowShrink && pages.Count < minimum
            ? [$"The crawl found {pages.Count} pages but the index holds {indexedCount} " +
                $"(at least {minimum} expected); set M4D_CRAWL_ALLOW_SHRINK=true if pages were removed on purpose"]
            : [];

        var noUrl = pages
            .Where(p => string.IsNullOrWhiteSpace(p.Url))
            .Select(p => $"The page titled '{p.Title}' has no URL");

        // Two pages whose URLs encode to the same key would overwrite each other in the index
        var collisions = pages
            .Where(p => !string.IsNullOrWhiteSpace(p.Url))
            .GroupBy(p => p.GetEncoded().Url, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{string.Join(", ", g.Select(p => p.Url))} all map to the key {g.Key}");

        var empty = pages
            .Where(p => string.IsNullOrWhiteSpace(p.Content))
            .Select(p => $"{p.Url} has no content");

        var badTitles = pages
            .Where(p => string.IsNullOrWhiteSpace(p.Title) || s_badTitlePrefixes.Any(
                t => p.Title.Trim().StartsWith(t, StringComparison.OrdinalIgnoreCase)))
            .Select(p => $"{p.Url} has the title '{p.Title}', which isn't a content page");

        var fallbacks = bodyFallbacks.Select(u => $"{u} has no #body-content");

        return [.. shrank, .. noUrl, .. collisions, .. empty, .. badTitles, .. fallbacks];
    }

    /// <summary>
    /// The keys in the index that the crawl didn't produce: pages that have left the site map.
    /// Both sides are encoded keys (<see cref="PageSearch.GetEncoded"/>).
    /// </summary>
    public static IReadOnlyList<string> StaleKeys(
        IEnumerable<string> crawledKeys, IEnumerable<string> indexedKeys) =>
        [.. indexedKeys.Except(crawledKeys, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
