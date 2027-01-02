using System.Text.RegularExpressions;

using DanceLibrary;

namespace m4dModels;

/// <summary>
/// What a user has done with the song: a <see cref="UserQuery"/> without its sign, such as
/// <c>user:me|l</c> or <c>user:me|t:Flop:Other:CHA\,RMB</c>. Unlike v2's clause, a vote always
/// names its dances, and one the site doesn't know is refused.
/// </summary>
public sealed partial class UserKind : ConditionKind
{
    public override string Name => "user";

    public override string Canonical(string value)
    {
        var match = ClauseRegex().Match(value.Trim());
        if (!match.Success)
        {
            return null;
        }

        var user = match.Groups[1].Value.Trim().ToLowerInvariant();
        var modifier = match.Groups[2].Value.ToLowerInvariant();
        var argument = match.Groups[3].Success ? match.Groups[3].Value : null;
        var canonical = modifier switch
        {
            "d" or "x" => VoteArgument(argument),
            "t" or "r" => TagArgument(argument),
            _ => argument == null ? "" : null,
        };

        return user.Length == 0 || canonical == null ? null
            : $"{user}|{modifier}{(canonical.Length == 0 ? "" : ":")}{canonical}";
    }

    /// <summary>A value as the clause it is</summary>
    public static UserQuery Clause(string value, bool include = true)
    {
        var match = ClauseRegex().Match(value);
        return new UserQuery("+" + match.Groups[1].Value, include, match.Groups[2].Value[0],
            match.Groups[3].Success ? match.Groups[3].Value : null);
    }

    /// <summary>The value for a clause, leaving out whether it's included or excluded</summary>
    public static string Value(UserQuery clause) =>
        $"{clause.UserName}|{clause.Modifier}{(clause.Argument == null ? "" : $":{clause.Argument}")}";

    // "Not A or B" would leave it open whether the "not" covers B, so each says its own
    public override string Phrase(QueryCondition condition) =>
        string.Join(condition.Negated ? " and " : " or ", condition.Values.Select(v =>
        {
            var clause = Clause(v);
            return (clause.IsList ? "" : "that ") + clause.PhraseFor(condition.Negated);
        }));

    private static string VoteArgument(string argument)
    {
        var ids = (argument ?? "").Split(',', StringSplitOptions.TrimEntries)
            .Select(id => Dances.Instance.DanceFromId(id)?.Id)
            .ToList();
        return ids.Contains(null) ? null : string.Join(",", ids.Distinct());
    }

    // A dance the site doesn't know is fine here: nothing matches it, as in v2
    private static string TagArgument(string argument)
    {
        var tag = UserFilter.ParseTagArgument(argument);
        return tag == null ? null
            : tag.SongOnly ? $"{tag.Tag}:{UserFilter.SongScope}"
            : tag.DanceIds == null ? tag.Tag
            : $"{tag.Tag}:{string.Join(",", tag.DanceIds.Distinct())}";
    }

    [GeneratedRegex(@"^([^|]+)\|([lhadxtr])(?::(.+))?\z", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ClauseRegex();
}
