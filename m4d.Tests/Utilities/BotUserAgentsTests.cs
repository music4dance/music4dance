using m4d.Utilities;

using Microsoft.Extensions.Configuration;

namespace m4d.Tests.Utilities;

[TestClass]
public class BotUserAgentsTests
{
    private static readonly IConfiguration EmptyConfig = new ConfigurationBuilder().Build();

    private static readonly IConfiguration Config = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "Configuration:BotFilter:ExcludeFragments", "ahrefs" },
        })
        .Build();

    private const string Chrome =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    [TestMethod]
    [DataRow("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [DataRow("facebookexternalhit/1.1")]
    [DataRow("Sogou web spider/4.0")]
    [DataRow("Mozilla/5.0 (compatible; meta-externalagent/1.1)")]
    [DataRow("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/120.0.0.0 Safari/537.36")]
    [DataRow("Mediapartners-Google")]
    public void IsBot_KnownFragments_AreBots(string agent)
    {
        Assert.IsTrue(BotUserAgents.IsBot(agent, EmptyConfig));
    }

    [TestMethod]
    [DataRow("m4d-error-checker")]
    [DataRow("m4d-indexer")]
    [DataRow("music4dance-deploy-smoke")]
    public void IsBot_OurOwnTools_AreBots(string tag)
    {
        var agent = $"{Chrome} {tag}";

        Assert.IsTrue(BotUserAgents.IsBot(agent, EmptyConfig));
        // Not spiders, so they're still served the real pages
        Assert.IsFalse(SpiderManager.IsSpider(agent, EmptyConfig));
    }

    [TestMethod]
    public void IsBot_ABrowser_IsNotABot()
    {
        Assert.IsFalse(BotUserAgents.IsBot(Chrome, EmptyConfig));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void IsBot_EmptyAgent_IsABot(string agent)
    {
        Assert.IsTrue(BotUserAgents.IsBot(agent, EmptyConfig));
    }

    [TestMethod]
    public void IsBot_ConfiguredFragment_IsABot()
    {
        const string agent = "Mozilla/5.0 (compatible; AhrefsSiteAudit/6.1)";
        Assert.IsFalse(BotUserAgents.IsBot(agent, EmptyConfig));
        Assert.IsTrue(BotUserAgents.IsBot(agent, Config));
    }

    [TestMethod]
    public void Fragments_IncludeTheKnownCrawlers()
    {
        CollectionAssert.IsSubsetOf(SpiderManager.KnownCrawlerFragments.ToList(), BotUserAgents.Fragments.ToList());
        Assert.AreEqual(BotUserAgents.Fragments.Count, BotUserAgents.Fragments.Distinct().Count());
    }

    [TestMethod]
    public void SqlFilter_UsesEveryFragmentAndNothingElse()
    {
        var exclude = BotUserAgents.SqlFilter(botsOnly: false, "u.[UserAgent]");
        var only = BotUserAgents.SqlFilter(botsOnly: true, "[UserAgent]");

        foreach (var fragment in BotUserAgents.Fragments)
        {
            StringAssert.Contains(exclude,
                $"AND LOWER(ISNULL(u.[UserAgent], '')) COLLATE Latin1_General_BIN2 NOT LIKE '%{fragment}%'");
            StringAssert.Contains(only,
                $"LOWER(ISNULL([UserAgent], '')) COLLATE Latin1_General_BIN2 LIKE '%{fragment}%'");
            // The comparison is binary, against a lower-cased column
            Assert.AreEqual(fragment.ToLowerInvariant(), fragment);
            Assert.IsFalse(fragment.Contains('\'') || fragment.Contains('[') || fragment.Contains('_'),
                $"{fragment} would need escaping in LIKE");
        }

        StringAssert.StartsWith(only, "AND (");
    }
}
