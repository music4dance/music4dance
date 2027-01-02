using Newtonsoft.Json.Linq;

namespace m4dModels.Tests;

/// <summary>
/// Loads test cases that the client's tests run too, so that code written in both C# and TypeScript
/// does the same thing in each. They live with the client's model tests. See
/// architecture/dev-testing/testing-patterns.md.
/// </summary>
internal static class SharedCases
{
    public static JObject Load(string name) => JObject.Parse(File.ReadAllText(FindRepoFile(
        Path.Combine("m4d", "ClientApp", "src", "models", "__tests__", name))));

    private static string FindRepoFile(string relativePath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(relativePath);
    }
}
