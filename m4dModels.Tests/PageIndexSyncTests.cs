namespace m4dModels.Tests;

[TestClass]
public class PageIndexSyncTests
{
    private static PageSearch Page(string url, string title = "Waltz", string content = "Some text") =>
        new() { Url = url, Title = title, Description = "", Content = content };

    private static List<PageSearch> Pages(int count) =>
        [.. Enumerable.Range(0, count).Select(i => Page($"dances/dance-{i}"))];

    [TestMethod]
    public void Problems_GoodCrawl_None()
    {
        var problems = PageIndexSync.Problems(Pages(10), 10, []);

        Assert.IsEmpty(problems);
    }

    [TestMethod]
    public void Problems_EmptyCrawl_Rejected()
    {
        var problems = PageIndexSync.Problems([], 0, [], allowShrink: true);

        Assert.HasCount(1, problems);
    }

    [TestMethod]
    public void Problems_ShrinkBelowThreshold_Rejected()
    {
        // 77 indexed: 70 is at least 90% (69.3, so 70), 69 isn't
        Assert.IsEmpty(PageIndexSync.Problems(Pages(70), 77, []));
        Assert.HasCount(1, PageIndexSync.Problems(Pages(69), 77, []));
    }

    [TestMethod]
    public void Problems_ShrinkAllowed_Accepted()
    {
        var problems = PageIndexSync.Problems(Pages(5), 77, [], allowShrink: true);

        Assert.IsEmpty(problems);
    }

    [TestMethod]
    public void Problems_EmptyIndex_AnyCrawlAccepted()
    {
        var problems = PageIndexSync.Problems(Pages(1), 0, []);

        Assert.IsEmpty(problems);
    }

    [TestMethod]
    public void Problems_KeyCollision_Rejected()
    {
        // "/" and "_" both encode to "_", so these two pages would share a key
        var problems = PageIndexSync.Problems([Page("home/faq"), Page("home_faq")], 0, []);

        Assert.HasCount(1, problems);
        StringAssert.Contains(problems[0], "home_faq");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void Problems_NoUrl_Rejected(string url)
    {
        var problems = PageIndexSync.Problems([Page("home/faq"), Page(url)], 0, []);

        Assert.HasCount(1, problems);
        StringAssert.Contains(problems[0], "no URL");
    }

    [TestMethod]
    public void Problems_EmptyContent_Rejected()
    {
        var problems = PageIndexSync.Problems([Page("home/faq", content: "  ")], 0, []);

        Assert.HasCount(1, problems);
    }

    [TestMethod]
    [DataRow("Error")]
    [DataRow("Log in")]
    [DataRow("Just a moment...")]
    [DataRow("Attention Required! | Cloudflare")]
    [DataRow("")]
    public void Problems_NotAContentPage_Rejected(string title)
    {
        var problems = PageIndexSync.Problems([Page("home/faq", title: title)], 0, []);

        Assert.HasCount(1, problems);
    }

    [TestMethod]
    public void Problems_ContentPageTitles_Accepted()
    {
        // Titles that contain, but don't start with, a bad-title word
        var problems = PageIndexSync.Problems(
            [Page("a", title: "Terms of Service"), Page("b", title: "Wedding Error Avoidance")], 0, []);

        Assert.IsEmpty(problems);
    }

    [TestMethod]
    public void Problems_BodyFallback_Rejected()
    {
        var problems = PageIndexSync.Problems(Pages(3), 3, ["dances/dance-1"]);

        Assert.HasCount(1, problems);
        StringAssert.Contains(problems[0], "dances/dance-1");
    }

    [TestMethod]
    public void StaleKeys_ReturnsIndexedKeysNotCrawled()
    {
        var stale = PageIndexSync.StaleKeys(
            ["home", "dances_waltz"],
            ["home", "dances_waltz", "song_holidaymusic", "dances_tango-=OPballroom=CP"]);

        CollectionAssert.AreEqual(
            new[] { "dances_tango-=OPballroom=CP", "song_holidaymusic" }, stale.ToArray());
    }

    [TestMethod]
    public void StaleKeys_IsCaseSensitive()
    {
        var stale = PageIndexSync.StaleKeys(["home"], ["Home"]);

        CollectionAssert.AreEqual(new[] { "Home" }, stale.ToArray());
    }
}
