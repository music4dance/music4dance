namespace m4dModels;

/// <summary>Available on any of these music services, by letter: <c>on:S;I</c></summary>
public sealed class ServiceKind : ConditionKind
{
    private static readonly Dictionary<string, string> s_names = new()
    {
        ["S"] = "Spotify",
        ["I"] = "iTunes",
        ["A"] = "Amazon",
        ["R"] = "ISRC",
    };

    public override string Name => "on";

    public override string Canonical(string value)
    {
        var letter = value.Trim().ToUpperInvariant();
        return s_names.ContainsKey(letter) ? letter : null;
    }

    public override string Phrase(QueryCondition condition) =>
        $"{(condition.Negated ? "not " : "")}available on {Or(condition.Values.Select(v => s_names[v]))}";
}
