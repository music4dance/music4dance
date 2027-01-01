using System.Text.RegularExpressions;

namespace m4dModels;

/// <summary>
/// Tagged with any of these, anywhere on the song or only on the song itself:
/// <c>tag:Pop:Music;Rock:Music</c>, <c>tag.song:Slow:Tempo</c>
/// </summary>
public sealed partial class TagKind : ConditionKind
{
    /// <summary>On the song itself, not on one of its dances</summary>
    public const string SongOnly = "song";

    public const string Music = "Music";
    public const string Style = "Style";

    private static readonly string[] s_categories = [Music, Style, "Tempo", "Other"];

    public override string Name => "tag";

    public override IReadOnlyList<string> Options { get; } = [SongOnly];

    public override string Canonical(string value) => CanonicalTag(value);

    public override string Phrase(QueryCondition condition) =>
        $"{(condition.Negated ? "not " : "")}tagged {Or(condition.Values.Select(Label))}" +
        (condition.Options.Contains(SongOnly) ? " on the song itself" : "");

    /// <summary>
    /// <c>Value:Category</c>, or null for anything else. The category has to be one the index has a
    /// field for. A value may be one the site has never seen, which no song has.
    /// </summary>
    public static string CanonicalTag(string tag)
    {
        var match = TagRegex().Match(tag.Trim());
        var category = s_categories.FirstOrDefault(c =>
            string.Equals(c, match.Groups[2].Value, StringComparison.OrdinalIgnoreCase));
        return match.Success && category != null ? $"{match.Groups[1].Value}:{category}" : null;
    }

    /// <summary>Whether a canonical tag is in the category</summary>
    public static bool IsIn(string tag, string category) => tag.EndsWith(":" + category, StringComparison.Ordinal);

    public static string Label(string tag) => tag[..tag.IndexOf(':')];

    // A tag list reads a leading + - or ^, and any |, as syntax
    [GeneratedRegex(@"^([^\s+\-^|:](?:[^|:]*[^\s|:])?)\s*:\s*([A-Za-z]+)\z")]
    private static partial Regex TagRegex();
}
