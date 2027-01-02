using System.Text.RegularExpressions;

using Newtonsoft.Json.Linq;

namespace m4dModels.Tests;

// Cases are shared with m4d/ClientApp/src/models/__tests__/SongFilterCases.test.ts, so the server
// and the client read and write a v2 search the same way. Where they don't, and it's deliberate,
// the case says why.
[TestClass]
public partial class SongFilterCaseTests
{
    private static JArray s_cases;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
        s_cases = (JArray)SharedCases.Load("song-filters.json")["cases"];
    }

    [TestMethod]
    public void Filters_ReadAsTheSharedCasesSay()
    {
        Assert.IsTrue(s_cases.Count > 0);
        foreach (var c in s_cases)
        {
            var text = (string)c["filter"];
            var expected = Expected(c);
            var actual = Read(SongFilter.Create(false, text));
            Assert.IsTrue(JToken.DeepEquals(Sorted(expected), Sorted(actual)),
                $"'{text}'\nexpected: {expected}\nactual: {actual}");

            foreach (var phrase in c["says"]?.Values<string>() ?? [])
            {
                StringAssert.Contains(SongFilter.Create(false, text).Description, phrase, StringComparison.OrdinalIgnoreCase, $"'{text}'");
            }
        }
    }

    [TestMethod]
    public void Filters_ReadTheSameOnceWritten()
    {
        foreach (var c in s_cases)
        {
            var filter = SongFilter.Create(false, (string)c["filter"]);
            Assert.AreEqual(filter.ToString(), SongFilter.Create(false, filter.ToString()).ToString());
        }
    }

    [TestMethod]
    public void Cases_SayWhyTheServerDiffers()
    {
        foreach (var c in s_cases)
        {
            var text = (string)c["filter"];
            Assert.AreEqual(c["server"] == null, c["differs"] == null, $"'{text}' needs both or neither");
            if (c["server"] != null)
            {
                Assert.IsFalse(JToken.DeepEquals(Sorted(Expected(c)), Sorted((JObject)c["reads"])),
                    $"'{text}' no longer differs");
            }
        }
    }

    /// <summary>
    /// One side of scripts/compare-search-models.mjs, which names the searches to read and where to
    /// put the results. Skipped in every other run.
    /// </summary>
    [TestMethod]
    public void CompareWithTheClient()
    {
        var folder = Environment.GetEnvironmentVariable("M4D_COMPARE_SEARCHES");
        if (string.IsNullOrEmpty(folder))
        {
            Assert.Inconclusive("Run by scripts/compare-search-models.mjs");
        }

        var searches = JArray.Parse(File.ReadAllText(Path.Combine(folder, "searches.json")));
        var results = searches.Select(s => ReadAll(SongFilter.Create(false, (string)s)));
        File.WriteAllText(Path.Combine(folder, "server.json"), new JArray(results).ToString());
    }

    // What the case expects here: what both read, with what only the server does on top
    private static JObject Expected(JToken c)
    {
        var expected = (JObject)c["reads"].DeepClone();
        foreach (var (name, value) in (JObject)c["server"] ?? [])
        {
            if (value.Type == JTokenType.Null)
            {
                expected.Remove(name);
            }
            else
            {
                expected[name] = value;
            }
        }
        return expected;
    }

    private static JObject Sorted(JObject o) => new(o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal));

    /// <summary>Everything a filter reads as, less what's empty. Mirrors read in SongFilterCases.test.ts</summary>
    private static JObject Read(SongFilter filter)
    {
        var dances = filter.DanceQuery;
        var sort = filter.SongSort;
        var values = new Dictionary<string, object>
        {
            ["version"] = filter.Version,
            ["action"] = filter.Action,
            ["dances"] = filter.Dances,
            ["sortOrder"] = filter.SortOrder,
            ["searchString"] = filter.SearchString,
            ["purchase"] = filter.Purchase,
            ["user"] = filter.User,
            ["tempoMin"] = Number(filter.TempoMin),
            ["tempoMax"] = Number(filter.TempoMax),
            ["lengthMin"] = filter.LengthMin,
            ["lengthMax"] = filter.LengthMax,
            ["page"] = filter.Page,
            ["tags"] = filter.Tags,
            ["level"] = filter.Level,
            ["written"] = WithoutDots(filter.ToString()),
            ["raw"] = filter.IsRaw ? true : null,
            ["unknownDance"] = dances.IsValid ? null : true,
            ["singleDance"] = dances.IsValid && filter.IsSingleDance ? true : null,
            ["allDances"] = dances.IsExclusive ? true : null,
            ["scopeDance"] = dances.IsValid ? dances.PrimaryDanceId : null,
            ["sort"] = (sort.Id ?? SongSort.Closest) + (sort.Descending ? "_desc" : ""),
        };
        return new JObject(values
            .Where(v => v.Value is not (null or ""))
            .Select(v => new JProperty(v.Key, v.Value)));
    }

    private static JObject ReadAll(SongFilter filter)
    {
        var result = Read(filter);
        var query = filter.DanceQuery.IsValid && !filter.IsRaw ? SongQueryConverter.FromFilter(filter) : null;
        if (query != null)
        {
            result["v3"] = query.ToString();
            result["spelling"] = WithoutDots(SongQueryConverter.Spelling(query));
            result["v3Description"] = query.Description;
        }
        if (filter.DanceQuery.IsValid)
        {
            result["description"] = filter.Description;
        }
        return result;
    }

    // 100.0 is the same limit as 100
    private static object Number(decimal? value) =>
        value is null ? null : value == Math.Truncate(value.Value) ? (object)(long)value : (double)value;

    // In v2 an empty cell is "." here and nothing at all on the client, and both read either
    private static string WithoutDots(string filter) =>
        filter.StartsWith("v3-") ? filter : EmptyCell().Replace(filter, "");

    [GeneratedRegex(@"(?<=-)\.(?=-)")]
    private static partial Regex EmptyCell();
}
