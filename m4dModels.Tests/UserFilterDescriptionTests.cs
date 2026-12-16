using Microsoft.VisualStudio.TestTools.UnitTesting;

using Newtonsoft.Json.Linq;

namespace m4dModels.Tests;

// Cases are shared with m4d/ClientApp/src/models/__tests__/UserFilter.test.ts, so the server and
// the client describe a user cell in the same words.
[TestClass]
public class UserFilterDescriptionTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new FileNotFoundException(relativePath);
    }

    [TestMethod]
    public void Description_MatchesTheSharedCases()
    {
        var path = FindRepoFile(Path.Combine(
            "m4d", "ClientApp", "src", "models", "__tests__", "user-filter-descriptions.json"));
        var cases = JObject.Parse(File.ReadAllText(path))["cases"]!;

        foreach (var c in cases)
        {
            var cell = (string)c["cell"]!;
            var trivial = (bool?)c["trivial"] ?? false;
            var expected = (string)c["description"]!;
            // The server's description leads with a space, to follow the rest of the filter's
            var actual = UserFilter.Parse(cell).Description(trivial);
            Assert.AreEqual(expected, actual.TrimStart(), $"cell: {cell}, trivial: {trivial}");
        }
    }
}
