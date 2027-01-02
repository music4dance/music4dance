using System.Text;

using DanceLibrary;

namespace m4dModels;

/// <summary>
/// One clause of a filter's User cell: <c>(+|-){user}|{modifier}[:{argument}]</c>. The user and
/// modifier are lowercased; the argument is kept as written, with <c>;</c> and <c>\</c> escaped by
/// a backslash in <see cref="Query"/> (the cell separates clauses with <c>;</c>, see
/// <see cref="UserFilter"/>). Modifiers: <c>l</c> favorites, <c>h</c> blocked, <c>a</c> touched the
/// song, <c>d</c>/<c>x</c> voted for/against (argument: dance ids, comma-separated; none means the
/// filter's own dances), <c>t</c> holds a tag and <c>r</c> removed a tag (argument: one tag,
/// optionally where on the song, see <see cref="UserFilter.ParseTagArgument"/>).
/// See architecture/search/song-filter.md.
/// </summary>
public class UserQuery
{
    public const string IdentityUser = "me";
    public const char ArgumentSeparator = ':';

    public UserQuery(string query = null)
    {
        Query = Normalize(query);
    }

    public UserQuery(string userName, bool include, char? modifier, string argument = null)
    {
        var qs = Normalize(userName);
        if (!string.IsNullOrEmpty(qs) && !string.IsNullOrWhiteSpace(qs) && qs != "null")
        {
            if (!include)
            {
                qs = "-" + qs[1..];
            }

            if (modifier.HasValue)
            {
                qs += char.ToLowerInvariant(modifier.Value);
                if (!string.IsNullOrEmpty(argument))
                {
                    qs += ArgumentSeparator + EscapeArgument(argument);
                }
            }
        }

        Query = qs;
    }

    public UserQuery(string userName, bool include, bool? like = null)
        : this(userName, include, like.HasValue ? (like.Value ? 'l' : 'h') : 'a')
    {
    }

    public UserQuery(UserQuery query, string userName)
        : this(userName, query.IsInclude, query.Modifier, query.Argument)
    {
    }

    private bool? NullableLike => IsLike ? true : IsHate ? false : null;

    public string Query { get; }
    public bool IsNull => string.Equals(Query, "null", StringComparison.OrdinalIgnoreCase);
    public bool IsEmpty => string.IsNullOrWhiteSpace(Query) || IsNull;
    public bool IsInclude => !IsEmpty && Query[0] == '+';
    public bool IsExclude => !IsEmpty && Query[0] == '-';
    public bool HasOpinion => !IsEmpty && IsLike || IsHate || IsAny;
    public bool IsLike => Modifier == 'l';
    public bool IsHate => Modifier == 'h';
    public bool IsAny => Modifier == 'a' || IsVoted || IsTagClause;
    public bool IsUpVoted => Modifier == 'd';
    public bool IsDownVoted => Modifier == 'x';
    public bool IsVoted => IsDownVoted || IsUpVoted;

    /// <summary>The user holds the tag in <see cref="Argument"/> (<c>t</c>)</summary>
    public bool IsTagged => Modifier == 't';

    /// <summary>The user's last action on the tag in <see cref="Argument"/> removed it (<c>r</c>)</summary>
    public bool IsUntagged => Modifier == 'r';

    public bool IsTagClause => IsTagged || IsUntagged;

    /// <summary>Favorites or blocked: a list clause, not an activity clause</summary>
    public bool IsList => IsLike || IsHate;

    public string UserName => IsEmpty ? null : Query[1..Query.IndexOf('|')];

    /// <summary>The argument after the modifier, unescaped; null when there is none</summary>
    public string Argument
    {
        get
        {
            if (IsEmpty)
            {
                return null;
            }

            var bar = Query.IndexOf('|');
            var colon = Query.IndexOf(ArgumentSeparator, bar + 1);
            return colon < 0 || colon == Query.Length - 1
                ? null
                : UnescapeArgument(Query[(colon + 1)..]);
        }
    }

    /// <summary>
    /// The dances a vote clause names in its argument, groups kept as groups; empty when it has
    /// no argument (it then takes the filter's dances) or isn't a vote clause.
    /// </summary>
    public IReadOnlyList<DanceObject> ArgumentDances =>
        !IsVoted || string.IsNullOrWhiteSpace(Argument)
            ? []
            : [.. Argument.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(id => Dances.Instance.DanceFromId(id.ToUpperInvariant()))
                .Where(d => d != null)];

    public bool IsIdentity =>
        string.Equals(IdentityUser, UserName, StringComparison.OrdinalIgnoreCase);

    public bool IsDefault(string user) =>
        IsEmpty || ((IsIdentity || string.Equals(
            user, UserName, StringComparison.OrdinalIgnoreCase)) && IsHate);

    public bool IsAnonymous =>
        !string.IsNullOrEmpty(UserName) && UserName.Length == 36 && UserName.Contains('-');

    private static readonly Dictionary<string, string> SystemUserNames = new()
    {
        ["batch"] = "Anonymous Import",
        ["batch-s"] = "Spotify",
        ["batch-a"] = "Amazon Music",
        ["batch-i"] = "iTunes",
        ["batch-x"] = "Xbox Music",
        ["batch-e"] = "EchoNest",
        ["tempo-bot"] = "Tempo Bot",
        ["artist-bot"] = "Artist Bot",
    };

    /// <summary>
    /// The user as a description names them: "Anonymous" for an anonymized name, a service or
    /// bot by its name ("Spotify", "Tempo Bot"), anyone else as written. Mirrors
    /// <c>displayName</c> in UserQuery.ts.
    /// </summary>
    public string DisplayName =>
        UserName == "*unavailable*" ? "UNAVAILABLE"
        : IsAnonymous ? "Anonymous"
        : UserName != null && SystemUserNames.TryGetValue(UserName, out var name) ? name
        : UserName;

    public string ActionDescription
    {
        get
        {
            if (IsNull)
            {
                return "Don't filter on user activity";
            }

            var start = IsInclude ? "Include only" : "Exclude all";
            var i = IsIdentity ? "I" : UserName;
            var end = Modifier switch
            {
                'l' => $"{i} marked LIKE",
                'h' => $"{i} marked DON'T LIKE",
                'd' => $"{i} voted FOR",
                'x' => $"{i} voted AGAINST",
                't' => $"{i} tagged {Argument}",
                'r' => $"{i} removed the tag {Argument}",
                _ => $"{i} tagged",
            };
            return $"{start} songs {end}";
        }
    }

    /// <summary>
    /// The clause as OData on the Users field: exact for <c>l</c>, <c>h</c> and <c>a</c>. For any
    /// other include clause it is "the user touched the song", which a vote or tag clause implies
    /// (the push-down, see <see cref="UserFilter"/>). Null for an empty or unresolved (<c>me</c>)
    /// clause.
    /// </summary>
    public string ODataFilter
    {
        get
        {
            if (IsEmpty || IsIdentity)
            {
                return null;
            }

            var inc = "any";
            var cmp = "eq";
            if (IsExclude)
            {
                inc = "all";
                cmp = "ne";
            }

            var like = NullableLike;
            var userName = UserName.ToLower();

            if (like.HasValue)
            {
                return MakeOneOdata(userName, inc, cmp, NullableLike);
            }

            var a = MakeOneOdata(userName, inc, cmp, null);
            var b = MakeOneOdata(userName, inc, cmp, true);
            var c = MakeOneOdata(userName, inc, cmp, false);

            // For the include case, explicitly drop the false case
            return IsInclude
                ? IsAny ? $"({a} or {b} or {c})"
                : $"({a} or {b})"
                : $"({a} and {b} and {c})";
        }
    }

    private static string Normalize(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        if (string.Equals(query.Trim(), "null", StringComparison.OrdinalIgnoreCase))
        {
            return "null";
        }

        query = query.Trim();

        // The user and modifier are lowercased; an argument keeps its case
        var bar = query.IndexOf('|');
        var colon = bar < 0 ? -1 : query.IndexOf(ArgumentSeparator, bar + 1);
        query = colon < 0
            ? query.ToLowerInvariant()
            : query[..colon].ToLowerInvariant() + query[colon..];

        if (query[0] is not '+' and not '-')
        {
            query = "+" + query;
        }

        if (!query.Contains('|'))
        {
            query += '|';
        }

        return query;
    }

    /// <summary>
    /// Escapes <c>\</c> and <c>;</c> so an argument can't end its clause. A trailing backslash is
    /// dropped: escaped, it would end the cell in <c>\</c>, which the filter's own <c>\-</c> escape
    /// would join to the next cell.
    /// </summary>
    public static string EscapeArgument(string argument) =>
        argument?.TrimEnd('\\').Replace(@"\", @"\\").Replace(";", @"\;");

    public static string UnescapeArgument(string argument)
    {
        if (string.IsNullOrEmpty(argument) || !argument.Contains('\\'))
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length);
        for (var i = 0; i < argument.Length; i++)
        {
            if (argument[i] == '\\' && i + 1 < argument.Length)
            {
                i += 1;
            }

            _ = sb.Append(argument[i]);
        }

        return sb.ToString();
    }

    private static string MakeOneOdata(string userName, string inc, string cmp, bool? like)
    {
        var vote = string.Empty;
        if (like.HasValue)
        {
            vote = like.Value ? "|l" : "|h";
        }

        return $"Users/{inc}(t: t {cmp} '{userName.Replace("'", "''")}{vote}')";
    }

    public char? Modifier
    {
        get
        {
            if (IsEmpty)
            {
                return null;
            }

            var bar = Query.IndexOf('|');
            var colon = Query.IndexOf(ArgumentSeparator, bar + 1);
            var end = colon < 0 ? Query.Length : colon;
            return end - bar == 2 ? char.ToLowerInvariant(Query[bar + 1]) : null;
        }
    }

    /// <summary>The clause alone, worded as <see cref="UserFilter.Description"/> words it</summary>
    public string Description(bool trivial = false) =>
        IsEmpty ? string.Empty : UserFilter.Describe([this], trivial);

    /// <summary>
    /// What the clause says about a song, to follow "songs": "in my favorites", "user1 voted for
    /// Salsa". Users are named by <see cref="DisplayName"/> and dance ids the site doesn't know
    /// are left out. Mirrors <c>phrase</c> in UserQuery.ts; user-filter-descriptions.json holds
    /// the cases both sides test.
    /// </summary>
    public string Phrase => PhraseFor(false);

    /// <summary>
    /// <see cref="Phrase"/>, or with <paramref name="negated"/> its opposite: "not in my
    /// favorites", "user1 didn't vote for Salsa". Whether the clause is an include or an exclude
    /// doesn't come into it.
    /// </summary>
    public string PhraseFor(bool negated)
    {
        if (IsEmpty)
        {
            return string.Empty;
        }

        var user = IsIdentity ? "I" : DisplayName;
        var my = IsIdentity ? "my" : $"{DisplayName}'s";

        var dances = ArgumentDances;
        var danceNames = dances.Count == 0
            ? string.Empty
            : " " + string.Join(" or ", dances.Select(d => d.Name));

        string Did(string did, string didNot) => $"{user} {(negated ? $"didn't {didNot}" : did)}";

        return Modifier switch
        {
            'l' => $"{(negated ? "not " : "")}in {my} favorites",
            'h' => $"{(negated ? "not " : "")}in {my} blocked list",
            'd' => $"{Did("voted", "vote")} for{danceNames}",
            'x' => $"{Did("voted", "vote")} against{danceNames}",
            't' => $"{Did("tagged", "tag")} {TagLabel}{TagScopeLabel}",
            'r' => $"{Did("took", "take")} the tag {TagLabel} off{TagScopeLabel}",
            _ => Did("edited", "edit"),
        };
    }

    private string TagScopeLabel
    {
        get
        {
            var argument = UserFilter.ParseTagArgument(Argument);
            if (argument == null)
            {
                return string.Empty;
            }

            if (argument.SongOnly)
            {
                return " on the song itself";
            }

            if (argument.DanceIds == null)
            {
                return string.Empty;
            }

            var names = argument.DanceIds
                .Select(id => Dances.Instance.DanceFromId(id)?.Name)
                .Where(n => n != null)
                .ToList();
            // A scope of unknown dances matches nothing, so it mustn't read like no scope
            return names.Count > 0 ? $" for {string.Join(" or ", names)}" : " for an unknown dance";
        }
    }

    private string TagLabel
    {
        get
        {
            var argument = Argument;
            if (string.IsNullOrWhiteSpace(argument))
            {
                return string.Empty;
            }

            var colon = argument.IndexOf(':');
            return colon < 0 ? argument : argument[..colon];
        }
    }

    public override string ToString()
    {
        return Description();
    }
}
