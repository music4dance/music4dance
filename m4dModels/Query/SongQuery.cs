using System.Globalization;
using System.Text.RegularExpressions;

using DanceLibrary;

namespace m4dModels;

/// <summary>
/// A whole search as a v3 filter has it: the tree (<see cref="Where"/>) and what applies to all of
/// it.
/// <code>"v3-" action "-" sort "-" level "-" flags "-" page "-" where</code>
/// A part that isn't set is <c>.</c>, and <c>where</c> is last so that it can hold hyphens.
/// <see cref="SongQueryConverter"/> goes to and from v2, which stays the spelling of any search it
/// can say. Nothing searches with a SongQuery yet, and <see cref="SongFilter"/> still takes a v3
/// string as one from a newer version: see architecture/plans/search-builder.md.
/// </summary>
public sealed partial record SongQuery(QueryGroup Where)
{
    private const int AllBonusContent = (int)CruftFilter.AllCruft;

    public const string DefaultAction = "Advanced";

    public string Action { get; init; } = DefaultAction;

    /// <summary>Null for the default: closest match when there are words to match, or else dance rating</summary>
    public QuerySort Sort { get; init; }

    /// <summary>The bonus content to add, as <see cref="CruftFilter"/> bits</summary>
    public int Level { get; init; }

    /// <summary>Leave out the songs that the user has blocked</summary>
    public bool HideBlocked { get; init; }

    public int Page { get; init; } = 1;

    /// <summary>Reads a v3 filter; anything else throws <see cref="QueryFormatException"/>.</summary>
    public static SongQuery Parse(string text)
    {
        var match = HeaderRegex().Match(text ?? "");
        if (!match.Success)
        {
            throw new QueryFormatException("Not a v3 search");
        }

        var (sort, level, page) = (match.Groups[2].Value, match.Groups[3].Value, match.Groups[5].Value);
        var query = new SongQuery(QueryGroup.Parse(text[match.Length..]))
        {
            Action = CanonicalAction(match.Groups[1].Value),
            Sort = sort == "." ? null : QuerySort.Parse(sort) ?? throw new QueryFormatException("Unknown sort"),
            Level = level == "." ? 0 : int.Parse(level, CultureInfo.InvariantCulture),
            HideBlocked = match.Groups[4].Value != ".",
            Page = page == "." ? 1 : int.Parse(page, CultureInfo.InvariantCulture),
        };
        return query.Level <= AllBonusContent ? query : throw new QueryFormatException("Unknown level");
    }

    /// <summary>The same search with its tree simplified, and no dance in the sort that the tree already gives it</summary>
    public SongQuery Normalize()
    {
        var where = Where.Simplify();
        return this with
        {
            Where = where,
            Sort = Sort?.DanceId != null && Sort.DanceId == SingleDance(where) ? Sort with { DanceId = null } : Sort,
        };
    }

    /// <summary>
    /// The dance that every result is sure to be, or null: the outer "all" has one row that says what
    /// a song is danced as, and it names one dance. A like on a page of one dance's songs is also a
    /// vote for that dance, so a wrong answer would record votes that nobody cast.
    /// </summary>
    public string SingleDanceId => SingleDance(Where);

    /// <summary>The sort with the default filled in. Without words, there's nothing to be closest to</summary>
    public QuerySort EffectiveSort =>
        Sort is null or { Id: SongSort.Closest }
            ? new QuerySort(HasWords(Where.PushNegation()) ? SongSort.Closest : SongSort.Dances)
            : Sort;

    public string Description
    {
        get
        {
            var sort = EffectiveSort;
            return Describe(Where.Simplify()) +
                (HideBlocked ? ", hiding the ones I've blocked" : "") +
                (sort.Id == SongSort.Comments ? ", including only songs with comments" : "") +
                $". {sort.Description}";
        }
    }

    /// <summary>The v3 filter. <see cref="SongQueryConverter.Spelling"/> gives the one to use in a link</summary>
    public override string ToString() =>
        $"v3-{Action}-{Sort?.ToString() ?? "."}-{Number(Level, 0)}-{(HideBlocked ? "h" : ".")}-{Number(Page, 1)}-{Where}";

    private static string Number(int value, int unset) =>
        value <= unset ? "." : value.ToString(CultureInfo.InvariantCulture);

    /// <summary>One spelling for the two that mean the same page; raw searches have no tree</summary>
    internal static string CanonicalAction(string action) => action.ToLowerInvariant() switch
    {
        "advanced" => "Advanced",
        "index" => "Index",
        "customsearch" => throw new QueryFormatException("Not an action for a v3 search"),
        _ => action.All(char.IsAsciiLetter) ? action : throw new QueryFormatException("Unknown action"),
    };

    private static string SingleDance(QueryGroup where)
    {
        var all = where.PushNegation();
        var rows = all.Mode != GroupMode.All ? [] : all.Children
            .OfType<QueryCondition>()
            .Where(c => c.Kind == ConditionKind.Dance && !c.Negated)
            .ToList();
        var dance = rows.Count == 1 && rows[0].Values.Count == 1 ? DanceValue.Parse(rows[0].Values[0]).Dance : null;
        return dance is DanceGroup ? null : dance?.Id;
    }

    private static bool HasWords(QueryNode node) => node switch
    {
        QueryGroup group => group.Children.Any(HasWords),
        QueryCondition condition => condition.Kind == ConditionKind.Words && !condition.Negated,
        _ => false,
    };

    private static string Describe(QueryGroup where) =>
        where.Children.Count == 0 ? "All songs"
        : where.Mode == GroupMode.All ? $"Songs {string.Join(", ", where.Children.Select(Lead))}"
        : $"Songs {Lead(where)}";

    private static string Lead(QueryNode node) => node is QueryGroup ? $"matching {Inner(node)}" : Inner(node);

    private static string Inner(QueryNode node) => node is QueryGroup group
        ? $"{group.Mode.ToString().ToLowerInvariant()} of ({string.Join("; ", group.Children.Select(Inner))})"
        : ((QueryCondition)node).Phrase;

    [GeneratedRegex(@"^v3-([a-z]+)-([a-z0-9@_]+|\.)-([1-9]|\.)-(h|\.)-([1-9][0-9]{0,5}|\.)-", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderRegex();
}
