namespace m4dModels;

/// <summary>How the children of a <see cref="QueryGroup"/> combine.</summary>
public enum GroupMode
{
    All,
    Any,
    None
}

/// <summary>A search that can't be read: the one error any bad v3 text gives.</summary>
public sealed class QueryFormatException(string message) : FormatException(message);

/// <summary>
/// A search as a tree: groups (<see cref="QueryGroup"/>) of conditions
/// (<see cref="QueryCondition"/>). <see cref="ToString"/> is its text in a v3 filter, and since a
/// condition has one spelling, two trees are equal when their text is. Mirrors QueryNode.ts;
/// song-queries.json holds the cases both sides test. See architecture/plans/search-builder.md.
/// </summary>
public abstract record QueryNode
{
    /// <summary>The most levels of groups, the outer one included.</summary>
    public const int MaxDepth = 4;

    public const int MaxConditions = 40;

    public abstract int Depth { get; }

    public abstract int ConditionCount { get; }

    public virtual bool Equals(QueryNode other) => other != null && ToString() == other.ToString();

    public override int GetHashCode() => ToString().GetHashCode();

    public abstract override string ToString();
}

/// <summary>Conditions and groups that count together: all of them, any of them, or none.</summary>
public sealed record QueryGroup(GroupMode Mode, params IReadOnlyList<QueryNode> Children) : QueryNode
{
    public override int Depth =>
        1 + Children.Select(c => c.Depth).DefaultIfEmpty(0).Max();

    public override int ConditionCount => Children.Sum(c => c.ConditionCount);

    /// <summary>False for a tree whose text <see cref="Parse"/> would refuse as too big.</summary>
    public bool IsWithinLimits => Depth <= MaxDepth && ConditionCount <= MaxConditions;

    /// <summary>Reads a tree's text; anything else throws <see cref="QueryFormatException"/>.</summary>
    public static QueryGroup Parse(string text) => QueryParser.Parse(text);

    /// <summary>
    /// The same search without what makes no difference to it: empty groups are dropped, a group
    /// of one is unwrapped, and a group is merged into a parent with the same rule. The order
    /// stays, since it's what the user sees.
    /// </summary>
    public QueryGroup Simplify() => AsGroup(Simplify(this));

    /// <summary>
    /// The same search with every "none" and "not" pushed down to the conditions, so only all and
    /// any are left and what "not" means is up to each kind of condition. Simplified too.
    /// </summary>
    public QueryGroup PushNegation() => AsGroup(Simplify(Push(Simplify(), false)));

    private static QueryGroup AsGroup(QueryNode node) => node switch
    {
        null => new QueryGroup(GroupMode.All),
        QueryGroup group => group,
        _ => new QueryGroup(GroupMode.All, node),
    };

    private static QueryNode Simplify(QueryNode node)
    {
        if (node is not QueryGroup group)
        {
            return node;
        }

        // "None of (any of (a; b); c)" is "none of (a; b; c)"
        var merges = group.Mode == GroupMode.All ? GroupMode.All : GroupMode.Any;
        var children = group.Children
            .Select(Simplify)
            .Where(c => c != null)
            .SelectMany(c => c is QueryGroup g && g.Mode == merges ? g.Children : [c])
            .ToList();

        return children.Count switch
        {
            0 => null,
            1 => group.Mode == GroupMode.None ? Negate(children[0]) : children[0],
            _ => new QueryGroup(group.Mode, children),
        };
    }

    private static QueryNode Negate(QueryNode node) => node switch
    {
        QueryCondition condition => condition.Negate(),
        QueryGroup { Mode: GroupMode.None } group => group.Children.Count == 1
            ? group.Children[0]
            : new QueryGroup(GroupMode.Any, group.Children),
        _ => new QueryGroup(GroupMode.None, node),
    };

    private static QueryNode Push(QueryNode node, bool negate)
    {
        if (node is not QueryGroup group)
        {
            return negate ? Negate(node) : node;
        }

        // "None of" is "any of", negated
        var negated = negate != (group.Mode == GroupMode.None);
        var isAll = group.Mode == GroupMode.All;
        return new QueryGroup(
            isAll != negated ? GroupMode.All : GroupMode.Any,
            [.. group.Children.Select(c => Push(c, negated))]);
    }

    public bool Equals(QueryGroup other) => base.Equals(other);

    public override int GetHashCode() => base.GetHashCode();

    public override string ToString() =>
        $"{Mode.ToString().ToLowerInvariant()}({string.Join(",", Children)})";
}

/// <summary>
/// One condition: a kind, the options that change how it matches, and its values, any of which is
/// enough. The values are in their one spelling, and one that the kind can't use throws
/// <see cref="QueryFormatException"/>, so every condition can be searched for.
/// </summary>
public sealed record QueryCondition : QueryNode
{
    public QueryCondition(ConditionKind kind, params IReadOnlyList<string> values)
        : this(kind, [], values)
    {
    }

    public QueryCondition(ConditionKind kind, IReadOnlyList<string> options, IReadOnlyList<string> values)
    {
        if (options.Any(o => !kind.Options.Contains(o)))
        {
            throw new QueryFormatException($"Unknown option for {kind.Name}");
        }

        if (values.Count == 0 || (values.Count > 1 && !kind.TakesAlternatives))
        {
            throw new QueryFormatException($"Wrong number of values for {kind.Name}");
        }

        Kind = kind;
        Options = [.. kind.Options.Where(options.Contains)];
        Values = [.. values
            .Select(v => kind.Canonical(v) ?? throw new QueryFormatException($"Not a value for {kind.Name}"))
            .Distinct()];
    }

    public ConditionKind Kind { get; }

    /// <summary>In the order of <see cref="ConditionKind.Options"/></summary>
    public IReadOnlyList<string> Options { get; }

    public IReadOnlyList<string> Values { get; }

    public bool Negated { get; init; }

    public override int Depth => 0;

    public override int ConditionCount => 1;

    public QueryCondition Negate() => this with { Negated = !Negated };

    /// <summary>What it says about a song, to follow "songs": "not tagged Holiday"</summary>
    public string Phrase => Kind.Phrase(this);

    public bool Equals(QueryCondition other) => base.Equals(other);

    public override int GetHashCode() => base.GetHashCode();

    public override string ToString() =>
        $"{(Negated ? "!" : "")}{string.Join(".", [Kind.Name, .. Options])}:" +
        string.Join(";", Values.Select(QueryParser.Escape));
}
