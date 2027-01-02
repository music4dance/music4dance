using Microsoft.VisualStudio.TestTools.UnitTesting;

using Newtonsoft.Json.Linq;

namespace m4dModels.Tests;

// Cases are shared with m4d/ClientApp/src/models/__tests__/SongQuery.test.ts, so the server and the
// client read, write, convert and describe a v3 search the same way.
[TestClass]
public class SongQueryTests
{
    private static JObject s_cases;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
        s_cases = LoadCases("song-queries.json");
    }

    private static JObject LoadCases(string name)
    {
        var relative = Path.Combine("m4d", "ClientApp", "src", "models", "__tests__", name);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, relative)))
        {
            dir = dir.Parent;
        }

        return JObject.Parse(File.ReadAllText(Path.Combine(
            dir?.FullName ?? throw new FileNotFoundException(relative), relative)));
    }

    // Each side writes a v2 filter in its own way ("." or nothing for an empty cell), so compare
    // what they read as
    private static string V2(string filter) => filter == null ? null : SongFilter.Create(false, filter).ToString();

    private static IEnumerable<JToken> Cases(string name) => s_cases[name]!;

    [TestMethod]
    public void Limits_MatchTheClient()
    {
        Assert.AreEqual(QueryNode.MaxDepth, (int)s_cases["limits"]!["depth"]!);
        Assert.AreEqual(QueryNode.MaxConditions, (int)s_cases["limits"]!["conditions"]!);
    }

    [TestMethod]
    public void Queries_ReadWriteAndDescribe()
    {
        foreach (var c in Cases("queries"))
        {
            var v3 = (string)c["v3"]!;
            var query = SongQuery.Parse(v3);

            Assert.AreEqual(v3, query.ToString());
            Assert.AreEqual((string)c["normalized"] ?? v3, query.Normalize().ToString(), v3);
            Assert.AreEqual((string)c["description"]!, query.Description, v3);
            Assert.AreEqual((string)c["singleDance"], query.SingleDanceId, v3);
        }
    }

    [TestMethod]
    public void Queries_AreSpelledInV2WhenItCan()
    {
        foreach (var c in Cases("queries"))
        {
            var v3 = (string)c["v3"]!;
            var v2 = V2((string)c["v2"]);
            var query = SongQuery.Parse(v3);

            Assert.AreEqual(v2, SongQueryConverter.ToFilter(query)?.ToString(), v3);
            Assert.AreEqual(v2 ?? query.Normalize().ToString(), SongQueryConverter.Spelling(query), v3);
            if (v2 != null)
            {
                // And back to the same spelling
                var back = SongQueryConverter.FromFilter(SongFilter.Create(false, v2));
                Assert.AreEqual(v2, SongQueryConverter.Spelling(back), v3);
            }
        }
    }

    [TestMethod]
    public void Trees_AreAsWritten()
    {
        foreach (var c in Cases("trees"))
        {
            var text = (string)c["text"]!;
            var tree = ReadTree((JObject)c["tree"]!);

            Assert.AreEqual(text, tree.ToString());
            AssertSame(tree, QueryGroup.Parse(text));
        }
    }

    [TestMethod]
    public void Spellings_ReadAsOne()
    {
        foreach (var c in Cases("spellings"))
        {
            var from = (string)c["from"]!;
            var to = (string)c["to"];
            if (to == null)
            {
                _ = Assert.ThrowsExactly<QueryFormatException>(() => QueryGroup.Parse(from), from);
            }
            else
            {
                Assert.AreEqual(to, QueryGroup.Parse(from).ToString(), from);
            }
        }
    }

    [TestMethod]
    public void Simplify_KeepsWhatMatters()
    {
        foreach (var c in Cases("simplify"))
        {
            var from = (string)c["from"]!;
            var simple = (string)c["simple"]!;
            var tree = QueryGroup.Parse(from);

            Assert.AreEqual(simple, tree.Simplify().ToString(), from);
            Assert.AreEqual((string)c["pushed"] ?? simple, tree.PushNegation().ToString(), from);
        }
    }

    [TestMethod]
    public void FromFilter_ReadsV2()
    {
        foreach (var c in Cases("fromV2"))
        {
            var v2 = (string)c["v2"]!;
            var query = SongQueryConverter.FromFilter(SongFilter.Create(false, v2));
            Assert.AreEqual((string)c["v3"], query?.ToString(), v2);
            if (query != null)
            {
                // And it keeps its spelling, unless the case says otherwise
                var spelled = (string)c["spelled"] ?? v2;
                Assert.AreEqual(spelled.StartsWith("v3") ? spelled : V2(spelled), SongQueryConverter.Spelling(query), v2);
            }
        }
    }

    [TestMethod]
    public void Parse_RefusesAnythingElse()
    {
        foreach (var text in Cases("refused").Select(t => (string)t!).Append(null))
        {
            _ = Assert.ThrowsExactly<QueryFormatException>(() => SongQuery.Parse(text), text ?? "null");
        }
    }

    [TestMethod]
    public void Parse_HasLimits()
    {
        static string Rows(int count) => $"all({string.Join(",", Enumerable.Repeat("on:S", count))})";

        Assert.AreEqual(40, QueryGroup.Parse(Rows(40)).ConditionCount);
        _ = Assert.ThrowsExactly<QueryFormatException>(() => QueryGroup.Parse(Rows(41)));
        Assert.AreEqual(4, QueryGroup.Parse("all(any(all(any(on:S))))").Depth);
        // Too deep to follow, which mustn't be a stack overflow
        _ = Assert.ThrowsExactly<QueryFormatException>(() =>
            QueryGroup.Parse(string.Concat(Enumerable.Repeat("all(", 100000))));
    }

    // The clauses of user-filter-descriptions.json, so v2's user cell and v3's rows read the same
    [TestMethod]
    public void UserClauses_ReadAsTheyDoInV2()
    {
        foreach (var c in LoadCases("user-filter-descriptions.json")["cases"]!)
        {
            var cell = (string)c["cell"]!;
            foreach (var clause in UserFilter.Parse(cell).Clauses)
            {
                var filter = SongFilter.Create(false, "v2-Advanced");
                filter.User = clause.Query;
                var query = SongQueryConverter.FromFilter(filter);

                if (clause.Query == "-me|h")
                {
                    Assert.IsTrue(query.HideBlocked);
                    Assert.AreEqual(0, query.Where.Children.Count);
                    continue;
                }

                var row = (QueryCondition)query.Where.Children.Single();
                Assert.AreEqual(clause.IsExclude, row.Negated, cell);
                // A vote for no dance that the site knows means "edited"
                var phrase = clause.IsVoted && clause.ArgumentDances.Count == 0
                    ? $"{(clause.IsIdentity ? "I" : clause.DisplayName)} edited"
                    : clause.Phrase;
                Assert.AreEqual((clause.IsList ? "" : "that ") + phrase,
                    (row with { Negated = false }).Phrase, cell);

                // And it's the same clause on the way back
                var back = SongQueryConverter.ToFilter(query);
                Assert.AreEqual(query.ToString(), SongQueryConverter.FromFilter(back).ToString(), cell);
            }
        }
    }

    [TestMethod]
    public void RandomTrees_SurviveEveryTrip()
    {
        var random = new Random(7);
        var v2 = 0;
        for (var i = 0; i < 4000; i++)
        {
            var tree = RandomGroup(random, 1, random.Next(3) == 0 ? 1 : QueryNode.MaxDepth);
            var query = new SongQuery(tree)
            {
                Sort = Pick(random, null, null, new QuerySort("Title", null, true), new QuerySort("Dances", "SLS")),
                Level = random.Next(8),
                HideBlocked = random.Next(2) == 0,
                Page = random.Next(1, 4),
            };
            var text = query.ToString();
            var read = SongQuery.Parse(text);
            AssertSame(tree, read.Where);
            Assert.AreEqual(text, read.ToString());

            var simple = tree.Simplify();
            var pushed = tree.PushNegation();
            Assert.AreEqual(simple.ToString(), simple.Simplify().ToString(), text);
            Assert.IsTrue(simple.Depth <= tree.Depth, text);
            Assert.IsFalse(pushed.ToString().Contains("none("), text);

            var filter = SongQueryConverter.ToFilter(query);
            var back = filter == null ? null : SongQueryConverter.FromFilter(filter);
            v2 += filter == null ? 0 : 1;

            for (var j = 0; j < 12; j++)
            {
                var facts = new Facts(random.Next());
                var expected = facts.Holds(query);
                Assert.AreEqual(expected, facts.Holds(query with { Where = simple }), $"simplified: {text}");
                Assert.AreEqual(expected, facts.Holds(query with { Where = pushed }), $"pushed: {text}");
                if (back != null)
                {
                    Assert.AreEqual(expected, facts.Holds(back), $"v2: {text} as {filter}");
                }
            }
        }

        Assert.IsTrue(v2 > 200, $"Only {v2} could be said in v2, so that wasn't tested");
    }

    [TestMethod]
    public void RandomText_IsReadOrRefused()
    {
        var random = new Random(11);
        const string characters = @"alnyoe(),;:\!.|@+-0195 '^*SCH";
        for (var i = 0; i < 20000; i++)
        {
            var text = RandomGroup(random, 1, 3).ToString().ToList();
            for (var j = random.Next(1, 4); j > 0; j--)
            {
                var at = random.Next(text.Count);
                if (random.Next(2) == 0)
                {
                    text.RemoveAt(at);
                }
                else
                {
                    text.Insert(at, characters[random.Next(characters.Length)]);
                }
            }

            QueryGroup tree;
            try
            {
                tree = QueryGroup.Parse(string.Concat(text));
            }
            catch (QueryFormatException)
            {
                continue;
            }

            Assert.AreEqual(tree.ToString(), QueryGroup.Parse(tree.ToString()).ToString(), string.Concat(text));
            Assert.IsNotNull(new SongQuery(tree).Description);
            _ = SongQueryConverter.ToFilter(new SongQuery(tree));
        }
    }

    private static QueryNode ReadTree(JObject node)
    {
        foreach (var mode in Enum.GetValues<GroupMode>())
        {
            if (node[mode.ToString().ToLowerInvariant()] is JArray children)
            {
                return new QueryGroup(mode, [.. children.Select(c => ReadTree((JObject)c))]);
            }
        }

        var kind = ConditionKind.Kinds.Single(k => node[k.Name] != null);
        return new QueryCondition(kind, node["options"]?.ToObject<string[]>() ?? [], node[kind.Name]!.ToObject<string[]>()!)
        {
            Negated = (bool?)node["negated"] ?? false
        };
    }

    // Node by node, since the trees' own equality goes by their text
    private static void AssertSame(QueryNode expected, QueryNode actual)
    {
        if (expected is QueryGroup group)
        {
            var other = (QueryGroup)actual;
            Assert.AreEqual(group.Mode, other.Mode);
            Assert.AreEqual(group.Children.Count, other.Children.Count);
            foreach (var (a, b) in group.Children.Zip(other.Children))
            {
                AssertSame(a, b);
            }

            return;
        }

        var (x, y) = ((QueryCondition)expected, (QueryCondition)actual);
        Assert.AreSame(x.Kind, y.Kind);
        Assert.AreEqual(x.Negated, y.Negated);
        CollectionAssert.AreEqual(x.Options.ToList(), y.Options.ToList());
        CollectionAssert.AreEqual(x.Values.ToList(), y.Values.ToList());
    }

    private static T Pick<T>(Random random, params T[] items) => items[random.Next(items.Length)];

    private static QueryGroup RandomGroup(Random random, int depth, int most) =>
        new(Pick(random, GroupMode.All, GroupMode.All, GroupMode.Any, GroupMode.None),
            [.. Enumerable.Range(0, random.Next(4)).Select(_ =>
                depth < most && random.Next(3) == 0 ? (QueryNode)RandomGroup(random, depth + 1, most) : RandomRow(random))]);

    private static QueryCondition RandomRow(Random random)
    {
        var kind = Pick(random, [.. ConditionKind.Kinds]);
        string Value() => kind.Name switch
        {
            "dance" => Pick(random, "SLS", "CHA", "SWZ", "LTN", "SLS+3", "CHA@110..120", "SLS+2@..100|+Traditional:Style|-Odd\\,x:Other"),
            "words" => Pick(random, "love", "rain (live)", @"a,b;c\", "moon -river", "`x", "."),
            "tag" => Pick(random, "Pop:Music", "Rock:Music", "Holiday:Other", "Traditional:Style", @"Odd;(x),\y:Other"),
            "tempo" => Pick(random, "110..120", "..100", "150..", "99.5..120.25"),
            "length" => Pick(random, "..200", "150..250"),
            "on" => Pick(random, "S", "I", "A"),
            _ => Pick(random, "me|l", "me|h", "jane|a", "me|d:SLS,CHA", "jane|x:LTN", "me|t:Holiday:Other",
                "me|r:Pop:Music:^", "jane|t:Flop:Other:CHA,ZZZ"),
        };

        return new QueryCondition(kind,
            [.. kind.Options.Where(_ => random.Next(3) == 0)],
            [.. Enumerable.Range(0, kind.TakesAlternatives ? random.Next(1, 3) : 1).Select(_ => Value())])
        {
            Negated = random.Next(3) == 0
        };
    }

    // A made-up song: whether each value holds, or for a range, that it isn't known. Written apart
    // from the tree's own logic, to check that against
    private sealed class Facts(int seed)
    {
        private readonly Dictionary<string, bool?> _facts = [];
        private readonly Random _random = new(seed);

        public bool Holds(SongQuery query) =>
            Value(query.Where) == true && !(query.HideBlocked && Fact("user", "me|h", false) == true);

        private bool? Fact(string key, string value, bool range)
        {
            var name = $"{key}:{value}";
            if (!_facts.TryGetValue(name, out var fact))
            {
                _facts[name] = fact = _random.Next(range ? 3 : 2) switch { 0 => true, 1 => false, _ => null };
            }

            return fact;
        }

        private bool? Value(QueryNode node)
        {
            if (node is QueryCondition c)
            {
                var key = string.Join(".", c.Options.Prepend(c.Kind.Name));
                var any = Any(c.Values.Select(v => Fact(key, v, !c.Kind.TakesAlternatives)));
                return c.Negated ? !any : any;
            }

            var group = (QueryGroup)node;
            // A group with nothing in it makes no difference
            var values = group.Children.Where(n => n.ConditionCount > 0).Select(Value).ToList();
            return group.Mode switch
            {
                _ when values.Count == 0 => true,
                GroupMode.All => !Any(values.Select(v => !v)),
                GroupMode.Any => Any(values),
                _ => !Any(values),
            };
        }

        private static bool? Any(IEnumerable<bool?> values)
        {
            var list = values.ToList();
            return list.Contains(true) ? true : list.Contains(null) ? null : false;
        }
    }
}
