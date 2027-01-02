namespace m4dModels;

/// <summary>
/// Text in the title, artist or album. Any of the words in any of the fields, unless the options
/// say all of the words (<c>words.all:moon river</c>) or name the fields
/// (<c>words.title.artist:moon</c>).
/// </summary>
public sealed class WordsKind : ConditionKind
{
    public const string AllWords = "all";

    private static readonly string[] s_fields = ["title", "artist", "album"];

    public override string Name => "words";

    public override IReadOnlyList<string> Options { get; } = [AllWords, .. s_fields];

    public override string Canonical(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public override string Phrase(QueryCondition condition)
    {
        var text = Or(condition.Values.Select(v => $"\"{v}\""));
        if (condition.Options.Count == 0)
        {
            return $"{(condition.Negated ? "not " : "")}matching {text}";
        }

        var named = condition.Options.Where(o => o != AllWords).ToList();
        // One word is the same asked either way
        var any = !condition.Options.Contains(AllWords) && condition.Values.Any(v => v.Any(char.IsWhiteSpace));
        return $"{(condition.Negated ? "without" : "with")} {(any ? "any word of " : "")}{text} " +
            $"in the {Or(named.Count > 0 ? named : s_fields)}";
    }
}
