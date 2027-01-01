namespace m4dModels;

/// <summary>
/// A kind of condition, with everything that's particular to it: what its values are, how they're
/// spelled and how they read. A new kind is a class here, one in ConditionKind.ts and a line in
/// each list of kinds.
/// </summary>
public abstract class ConditionKind
{
    public static readonly DanceKind Dance = new();
    public static readonly WordsKind Words = new();
    public static readonly TagKind Tag = new();
    public static readonly TempoKind Tempo = new();
    public static readonly LengthKind Length = new();
    public static readonly ServiceKind Service = new();
    public static readonly UserKind User = new();

    private static readonly Dictionary<string, ConditionKind> s_kinds =
        new ConditionKind[] { Dance, Words, Tag, Tempo, Length, Service, User }.ToDictionary(k => k.Name);

    /// <summary>The kind with this name in a v3 filter, or null</summary>
    public static ConditionKind Find(string name) => s_kinds.GetValueOrDefault(name);

    public static IEnumerable<ConditionKind> Kinds => s_kinds.Values;

    /// <summary>Its name in a v3 filter</summary>
    public abstract string Name { get; }

    /// <summary>The options it takes, in the order they're written</summary>
    public virtual IReadOnlyList<string> Options => [];

    /// <summary>False for a range, which takes one value</summary>
    public virtual bool TakesAlternatives => true;

    /// <summary>The value in its one spelling, or null when it isn't a value of this kind</summary>
    public abstract string Canonical(string value);

    /// <summary>What the condition says about a song, to follow "songs"</summary>
    public abstract string Phrase(QueryCondition condition);

    protected static string Or(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count < 3
            ? string.Join(" or ", list)
            : $"{string.Join(", ", list.SkipLast(1))} or {list[^1]}";
    }

    public override string ToString() => Name;
}
