using Microsoft.EntityFrameworkCore;

namespace m4dModels.Tests;

[TestClass]
public class SearchesTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    [TestMethod]
    public void QueryKey_IgnoresCase()
    {
        CollectionAssert.AreEqual(
            Search.QueryKey("v2-Advanced-FXT-.-Marry You"),
            Search.QueryKey("v2-advanced-fxt-.-MARRY YOU"));
        CollectionAssert.AreNotEqual(
            Search.QueryKey("v2-Advanced-FXT-.-Marry You"),
            Search.QueryKey("v2-Advanced-FXT-.-Marry Me"));
    }

    [TestMethod]
    public void SameSearch_HashesTheParameterInTheDatabase()
    {
        // .NET's ToUpperInvariant and SQL Server's UPPER disagree on hundreds of characters, so
        // the lookup has to uppercase and hash the query the way the computed column does: in SQL
        // (#504). ToQueryString doesn't connect.
        var options = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseSqlServer("Server=(localdb)\\none;Database=none").Options;
        using var context = new DanceMusicContext(options);

        var sql = context.Searches.Where(Search.SameSearch(null, "v2-Advanced-FXT-.-Marry You"))
            .ToQueryString();

        StringAssert.Contains(sql, "WHERE [s].[QueryHash] = CAST(HASHBYTES('SHA2_256', UPPER(@");
        StringAssert.Contains(sql, "[s].[ApplicationUserId] IS NULL");
        Assert.AreEqual(Search.QueryKeySql, context.Model.FindEntityType(typeof(Search))
            .FindProperty(nameof(Search.QueryHash)).GetComputedColumnSql());
    }

    [TestMethod]
    public async Task LoadSearches_LoadsAllRecords()
    {
        using var service = await DanceMusicTester.CreatePopulatedService("SearchesTests_LoadAll");

        var count = service.Context.Searches.Count();
        Assert.AreEqual(16, count, "All 16 searches from test-searches.txt should be loaded");
    }

    [TestMethod]
    public async Task LoadSearches_Incremental_UpdatesCountNotDuplicate()
    {
        using var service = await DanceMusicTester.CreateServiceWithUsers("SearchesTests_Incremental");

        var lines = new List<string>
        {
            "dwgray\tMy CHA Search\t.-CHA-.-.-.-.-120.0-124.0\tFalse\t3\t1/1/2024 12:00 PM\t1/1/2024 12:00 PM"
        };
        await service.LoadSearches(lines);

        // Second load of identical user+query with a higher count
        var lines2 = new List<string>
        {
            "dwgray\tMy CHA Search\t.-CHA-.-.-.-.-120.0-124.0\tFalse\t5\t1/1/2024 12:00 PM\t1/2/2024 12:00 PM"
        };
        await service.LoadSearches(lines2);

        var searches = service.Context.Searches
            .Where(s => s.Query == ".-CHA-.-.-.-.-120.0-124.0")
            .ToList();
        Assert.AreEqual(1, searches.Count, "Incremental load must not create a duplicate row");
        Assert.AreEqual(5, searches[0].Count, "Count should be updated to the incoming value");
    }

    [TestMethod]
    public async Task LoadSearches_AnonymousUser_UsesNullUserId()
    {
        using var service = await DanceMusicTester.CreateServiceWithUsers("SearchesTests_Anonymous");

        // A line with an empty username field (anonymous search)
        var lines = new List<string>
        {
            "\tAnon Search\t.-FXT-Advanced-.-.-.-.\tFalse\t1\t1/1/2024 12:00 PM\t1/1/2024 12:00 PM"
        };
        await service.LoadSearches(lines);

        var searches = service.Context.Searches.ToList();
        Assert.AreEqual(1, searches.Count);
        Assert.IsNull(searches[0].ApplicationUserId, "Anonymous user should have null ApplicationUserId");
    }

    [TestMethod]
    public async Task SerializeSearches_RoundTrip()
    {
        using var service = await DanceMusicTester.CreateServiceWithUsers("SearchesTests_RoundTrip");

        var now = DateTime.Now;
        var lines = new List<string>
        {
            $"dwgray\tMy CHA Search\t.-CHA-.-.-.-.-120.0-124.0\tFalse\t3\t{now:g}\t{now:g}",
            $"batch\tMy FXT Search\t.-FXT-.-.-.-.\tFalse\t5\t{now:g}\t{now:g}",
        };
        await service.LoadSearches(lines);
        Assert.AreEqual(2, service.Context.Searches.Count());

        // Serialize
        var serialized = service.SerializeSearches(withHeader: false);
        Assert.AreEqual(2, serialized.Count, "Serialized output should contain 2 records");

        // Clear
        service.Context.Searches.RemoveRange(service.Context.Searches);
        await service.Context.SaveChangesAsync();
        Assert.AreEqual(0, service.Context.Searches.Count());

        // Reload via bulk
        await service.LoadSearches(new List<string>(serialized), reload: true);

        Assert.AreEqual(2, service.Context.Searches.Count(), "Round-trip should preserve all records");
    }

    [TestMethod]
    public async Task LoadSearches_SevenFieldFormat_MostRecentPageIsNull()
    {
        // Backward-compatibility: old 7-field backup files must load without error and
        // produce null MostRecentPage on every row.
        using var service = await DanceMusicTester.CreateServiceWithUsers("SearchesTests_SevenField");

        var lines = new List<string>
        {
            "dwgray\tMy CHA Search\t.-CHA-.-.-.-.-120.0-124.0\tFalse\t3\t1/1/2024 12:00 PM\t1/1/2024 12:00 PM",
            "batch\tMy FXT Search\t.-FXT-.-.-.-.\tFalse\t5\t1/1/2024 12:00 PM\t1/1/2024 12:00 PM"
        };
        await service.LoadSearches(lines);

        var searches = service.Context.Searches.ToList();
        Assert.AreEqual(2, searches.Count, "Both 7-field records should load successfully");
        Assert.IsTrue(searches.All(s => s.MostRecentPage == null),
            "MostRecentPage should be null when loading 7-field (old) backup format");
    }

    [TestMethod]
    public async Task SerializeSearches_WithMostRecentPage_RoundTripsCorrectly()
    {
        using var service = await DanceMusicTester.CreateServiceWithUsers("SearchesTests_MRPRoundTrip");

        var now = DateTime.Now;
        var lines = new List<string>
        {
            $"dwgray\tMy CHA Search\t.-CHA-.-.-.-.-120.0-124.0\tFalse\t3\t{now:g}\t{now:g}"
        };
        await service.LoadSearches(lines);

        // Manually set MostRecentPage on the loaded record to simulate a page-2 visit
        var loaded = service.Context.Searches.First();
        loaded.MostRecentPage = 3;
        _ = await service.Context.SaveChangesAsync();

        // Round-trip
        var serialized = service.SerializeSearches(withHeader: false);
        Assert.AreEqual(1, serialized.Count);

        service.Context.Searches.RemoveRange(service.Context.Searches);
        _ = await service.Context.SaveChangesAsync();

        await service.LoadSearches(new List<string>(serialized), reload: true);

        var restored = service.Context.Searches.First();
        Assert.AreEqual(3, restored.MostRecentPage, "MostRecentPage should survive a serialize/reload round-trip");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("plain text")]
    [DataRow("Blueberry Hill\tFats Domino")]
    [DataRow("line one\nline two\r\nline three")]
    [DataRow(@"C:\music\tango")]
    [DataRow("trailing backslash\\")]
    [DataRow("\\t literal backslash-t and a real\ttab")]
    public void EscapeSearchField_RoundTrips(string value)
    {
        var escaped = DanceMusicService.EscapeSearchField(value);

        Assert.IsFalse(escaped.Contains('\t'), "Escaped value must not contain a tab");
        Assert.IsFalse(escaped.Contains('\n'), "Escaped value must not contain a newline");
        Assert.IsFalse(escaped.Contains('\r'), "Escaped value must not contain a carriage return");
        Assert.AreEqual(value, DanceMusicService.UnescapeSearchField(escaped));
    }

    [TestMethod]
    public void EscapeSearchField_Null_ReturnsNull()
    {
        Assert.IsNull(DanceMusicService.EscapeSearchField(null));
        Assert.IsNull(DanceMusicService.UnescapeSearchField(null));
    }

    [TestMethod]
    public void UnescapeSearchField_UnrecognizedEscape_KeepsBackslash()
    {
        // Older backups were written without escaping, so a stray backslash must survive
        Assert.AreEqual(@"AC\DC", DanceMusicService.UnescapeSearchField(@"AC\DC"));
        Assert.AreEqual(@"end\", DanceMusicService.UnescapeSearchField(@"end\"));
    }

    [TestMethod]
    public async Task SerializeSearches_TabsAndNewlinesInNameAndQuery_RoundTrip()
    {
        using var service = await DanceMusicTester.CreateServiceWithUsers("SearchesTests_Escaping");

        const string name = "Pasted\tName";
        const string query = "v2-Advanced--.-Blueberry Hill\tFats Domino\r\nsecond line";
        var now = DateTime.Now;
        service.Context.Searches.Add(new Search
        {
            Name = name,
            Query = query,
            Favorite = false,
            Count = 1,
            Created = now,
            Modified = now
        });
        _ = await service.Context.SaveChangesAsync();

        var serialized = service.SerializeSearches(withHeader: false);
        Assert.AreEqual(1, serialized.Count);
        Assert.AreEqual(8, serialized[0].Split('\t').Length, "Serialized line must keep its field count");
        Assert.IsFalse(serialized[0].Contains('\n'), "Serialized line must not contain a newline");

        service.Context.Searches.RemoveRange(service.Context.Searches);
        _ = await service.Context.SaveChangesAsync();

        var skipped = await service.LoadSearches(new List<string>(serialized), reload: true);

        Assert.AreEqual(0, skipped);
        var restored = service.Context.Searches.Single();
        Assert.AreEqual(name, restored.Name);
        Assert.AreEqual(query, restored.Query);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LoadSearches_MalformedLines_ReturnsSkippedCount(bool reload)
    {
        using var service = await DanceMusicTester.CreateServiceWithUsers(
            $"SearchesTests_Skipped_{reload}");

        // Lines from a pre-escaping backup where a query contained a raw tab or newline
        var lines = new List<string>
        {
            "dwgray\tMy CHA Search\t.-CHA-.-.-.-.-120.0-124.0\tFalse\t3\t1/1/2024 12:00 PM\t1/1/2024 12:00 PM\t",
            "\t\tv2-Advanced--.-Blueberry Hill\tFats Domino\tFalse\t1\t11/5/2022 5:38 PM\t11/5/2022 5:38 PM\t",
            "\t\tv2-Advanced--.-first half",
            "second half\tFalse\t1\t11/5/2022 5:38 PM\t11/5/2022 5:38 PM\t",
            "batch\tMy FXT Search\t.-FXT-.-.-.-.\tFalse\t5\t1/1/2024 12:00 PM\t1/1/2024 12:00 PM\t"
        };
        var skipped = await service.LoadSearches(lines, reload);

        Assert.AreEqual(3, skipped, "Each malformed line should be counted");
        Assert.AreEqual(2, service.Context.Searches.Count(), "Well-formed lines should still load");
    }
}
