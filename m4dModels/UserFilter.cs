using System.Text;

using DanceLibrary;

namespace m4dModels;

/// <summary>
/// The predicate a user filter needs in memory: the clauses OData can't decide. <see cref="Key"/>
/// names what it tests (a cache can't key a lambda); <see cref="Users"/> are the users the filter
/// names, lowercased, whose own edits change the result.
/// </summary>
public sealed record UserFilterPredicate(string Key, Func<Song, bool> Test, IReadOnlySet<string> Users);

/// <summary>
/// A tag clause's argument taken apart: the tag, and where on the song it has to be.
/// <see cref="DanceIds"/> are the dance and group ids as named (null when it names none), and
/// <see cref="SongOnly"/> is the <c>^</c> scope. With neither, the tag may be anywhere on the song.
/// </summary>
public sealed record TagClauseArgument(string Tag, bool SongOnly, IReadOnlyList<string> DanceIds);

/// <summary>
/// A filter's User cell: a list of <see cref="UserQuery"/> clauses separated by <c>;</c> (an
/// argument escapes its own <c>;</c>). A cell with one clause and no argument is exactly the
/// single clause it has always been. List clauses (<c>l</c>, <c>h</c>) come first, then activity
/// clauses as entered; at most <see cref="MaxListClauses"/> and <see cref="MaxActivityClauses"/>
/// are kept and the rest are in <see cref="Ignored"/>.
///
/// The planner (<see cref="GetODataFilter"/>, <see cref="PostPredicate"/>): <c>l</c>, <c>h</c> and
/// <c>a</c> are exact OData on <c>Users</c>. A vote clause (<c>d</c>, <c>x</c>) is exact OData on
/// <c>UserVotes</c> when the index can be read for it; otherwise it and every tag clause
/// (<c>t</c>, <c>r</c>) need the in-memory predicate, and an include clause also pushes down
/// "the user touched the song" (and for <c>t</c>, the tag) so Azure returns a superset.
/// See architecture/search/song-filter.md.
/// </summary>
public sealed class UserFilter
{
    public const int MaxListClauses = 2;
    public const int MaxActivityClauses = 4;
    public const char ClauseSeparator = ';';

    public static readonly UserFilter Empty = new([], []);

    private UserFilter(IReadOnlyList<UserQuery> clauses, IReadOnlyList<UserQuery> ignored)
    {
        Clauses = clauses;
        Ignored = ignored;
    }

    public static UserFilter Parse(string cell)
    {
        if (string.IsNullOrWhiteSpace(cell))
        {
            return Empty;
        }

        var all = SplitClauses(cell)
            .Select(c => new UserQuery(c))
            .Where(q => !string.IsNullOrWhiteSpace(q.Query))
            .ToList();

        // "null" (don't filter) only means something on its own
        if (all.Count == 1 && all[0].IsNull)
        {
            return new UserFilter(all, []);
        }

        all.RemoveAll(q => q.IsNull);
        return FromClauses(all);
    }

    public static UserFilter FromClauses(IEnumerable<UserQuery> clauses)
    {
        var all = clauses.Where(c => c != null && !c.IsEmpty).ToList();

        // A tag clause without a usable tag can't be planned: it's ignored, not run as "nothing"
        var invalid = all.Where(c => c.IsTagClause && ParseTagArgument(c.Argument) == null).ToList();
        all = [.. all.Except(invalid)];

        var lists = all.Where(c => c.IsList).ToList();
        var activities = all.Where(c => !c.IsList).ToList();
        return new UserFilter(
            [.. lists.Take(MaxListClauses), .. activities.Take(MaxActivityClauses)],
            [.. lists.Skip(MaxListClauses), .. activities.Skip(MaxActivityClauses), .. invalid]);
    }

    /// <summary>The scope that limits a tag clause to the song itself, as in the tag cell</summary>
    public const string SongScope = "^";

    /// <summary>
    /// A tag clause's argument, <c>Value</c>, <c>Value:Category</c> or
    /// <c>Value:Category:scope</c>, where the scope is dance ids (comma-separated) or
    /// <see cref="SongScope"/>; null for anything else. A leading <c>+</c>, <c>-</c> or <c>^</c>, a
    /// <c>|</c> (all of which a tag list reads as syntax) and a backslash aren't allowed. Mirrors
    /// <c>tagArgument</c> in UserQuery.ts.
    /// </summary>
    public static TagClauseArgument ParseTagArgument(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return null;
        }

        var tag = argument.Trim();
        if (tag[0] is '+' or '-' or '^' || tag.Contains('|') || tag.Contains('\\'))
        {
            return null;
        }

        var parts = tag.Split(':');
        if (parts.Length > 3 || parts.Any(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        if (parts.Length < 3)
        {
            return new TagClauseArgument(tag, false, null);
        }

        tag = $"{parts[0]}:{parts[1]}";
        if (parts[2].Trim() == SongScope)
        {
            return new TagClauseArgument(tag, true, null);
        }

        var ids = parts[2]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => id.ToUpperInvariant())
            .ToList();
        return ids.Count == 0 ? null : new TagClauseArgument(tag, false, ids);
    }

    /// <summary>
    /// The service's tag manager, or null when it has none loaded (a test service): tags are
    /// then compared as written. The OData and the predicate must resolve tags the same way.
    /// </summary>
    public static TagManager SafeTagManager(DanceMusicCoreService dms)
    {
        try
        {
            return dms?.TagManager;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The clauses, list clauses first</summary>
    public IReadOnlyList<UserQuery> Clauses { get; }

    /// <summary>The clauses past the limits, which nothing reads</summary>
    public IReadOnlyList<UserQuery> Ignored { get; }

    public bool IsEmpty => Clauses.All(c => c.IsEmpty);

    /// <summary>The first clause, or an empty one: for callers that only make sense for one user</summary>
    public UserQuery First => Clauses.Count > 0 ? Clauses[0] : new UserQuery();

    public bool IsSingle => Clauses.Count <= 1;

    public int ActivityCount => Clauses.Count(c => !c.IsEmpty && !c.IsList);

    public bool HasIdentity => Clauses.Any(c => c.IsIdentity);

    /// <summary>Nothing, or only the default "hide my blocked list"</summary>
    public bool IsDefault(string user) =>
        IsEmpty || (Clauses.Count == 1 && Clauses[0].IsDefault(user));

    public override string ToString() =>
        string.Join(ClauseSeparator, Clauses.Select(c => c.Query));

    /// <summary>
    /// The same clauses with each user name passed through <paramref name="map"/>, which gets the
    /// name as the clause has it. Clause by clause, so one name never changes another that
    /// contains it.
    /// </summary>
    public UserFilter MapUsers(Func<string, string> map) =>
        new([.. Clauses.Select(c => MapUser(c, map))], Ignored);

    private static UserQuery MapUser(UserQuery clause, Func<string, string> map)
    {
        if (clause.IsEmpty || clause.UserName == null)
        {
            return clause;
        }

        var mapped = map(clause.UserName);
        return string.IsNullOrWhiteSpace(mapped) || mapped == clause.UserName
            ? clause
            : new UserQuery(clause, mapped);
    }

    /// <summary>
    /// The clauses as one phrase, with a leading space: " excluding songs in my favorites,
    /// including songs user1 voted for Salsa and that user2 tagged Holiday". A run of include
    /// clauses is joined with "and" (a song has to match every one), a run of exclude clauses
    /// with "or" (matching any drops it). <paramref name="trivial"/> is for a filter with nothing
    /// else to say, which reads "All songs in my favorites" rather than "All songs including
    /// songs in my favorites". Mirrors <c>description</c> in UserFilter.ts;
    /// user-filter-descriptions.json holds the cases both sides test.
    /// </summary>
    public string Description(bool trivial = false) => Describe(Clauses, trivial);

    internal static string Describe(IEnumerable<UserQuery> clauses, bool trivial)
    {
        var list = clauses.Where(c => !c.IsEmpty && !c.IsNull).ToList();
        var sb = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];
            var lead = c.IsInclude ? "including songs " : "excluding songs ";
            if (i == 0)
            {
                if (trivial)
                {
                    lead = c.IsInclude ? string.Empty : "except those ";
                }
                _ = sb.Append(' ').Append(lead).Append(c.Phrase);
            }
            else if (list[i - 1].IsInclude != c.IsInclude)
            {
                _ = sb.Append(", ").Append(lead).Append(c.Phrase);
            }
            else
            {
                _ = sb.Append(c.IsInclude ? " and " : " or ")
                    .Append(c.IsList ? string.Empty : "that ")
                    .Append(c.Phrase);
            }
        }
        return sb.ToString();
    }

    #region Planner
    /// <summary>
    /// The OData for every clause: exact where the index can decide the clause, and the
    /// push-down (a necessary condition) for an include clause that needs the predicate.
    /// <paramref name="filterDances"/> are the filter's own dances, which a vote clause with no
    /// argument takes. <paramref name="read"/> says which optional fields the index can be read
    /// for (null: none).
    /// </summary>
    public string GetODataFilter(DanceMusicCoreService dms, IEnumerable<DanceObject> filterDances,
        IndexCapabilities read = null)
    {
        var dances = filterDances?.ToList() ?? [];
        var tagManager = SafeTagManager(dms);
        var parts = Clauses
            .Select(c => ClauseOData(c, tagManager, dances, read ?? IndexCapabilities.None))
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .ToList();
        return parts.Count == 0 ? null : string.Join(" and ", parts);
    }

    /// <summary>True when some clause needs <see cref="PostPredicate"/>.</summary>
    public bool NeedsPredicate(IEnumerable<DanceObject> filterDances, IndexCapabilities read = null)
    {
        var dances = filterDances?.ToList() ?? [];
        return Clauses.Any(c => NeedsPredicate(c, dances, read ?? IndexCapabilities.None));
    }

    /// <summary>
    /// The clauses that need an in-memory test, ANDed; null when OData decides every clause. Read
    /// with the same <paramref name="filterDances"/> and <paramref name="read"/> as
    /// <see cref="GetODataFilter"/>. A clause naming <c>me</c> must be resolved first.
    /// </summary>
    public UserFilterPredicate PostPredicate(TagManager tagManager,
        IEnumerable<DanceObject> filterDances, IndexCapabilities read = null)
    {
        var dances = filterDances?.ToList() ?? [];
        read ??= IndexCapabilities.None;
        var tests = Clauses
            .Where(c => NeedsPredicate(c, dances, read))
            .Select(c => (Key: ClauseKey(c, dances, tagManager), Test: ClauseTest(c, dances, tagManager)))
            .ToList();
        if (tests.Count == 0)
        {
            return null;
        }

        var users = Clauses
            .Where(c => !c.IsEmpty && !string.IsNullOrWhiteSpace(c.UserName))
            .Select(c => c.UserName.ToLowerInvariant())
            .ToHashSet();

        return new UserFilterPredicate(
            "user:" + string.Join(";", tests.Select(t => t.Key)),
            song =>
            {
                UserActivity activity = null;
                UserActivity Activity() => activity ??= UserActivity.Replay(song, tagManager);
                return tests.All(t => t.Test(song, Activity));
            },
            users);
    }

    /// <summary>
    /// Every clause evaluated in memory, the exact ones included: for an index that can't run
    /// OData (the sandbox's SongIndexLocal).
    /// </summary>
    public bool Matches(Song song, TagManager tagManager, IEnumerable<DanceObject> filterDances)
    {
        var dances = filterDances?.ToList() ?? [];
        UserActivity activity = null;
        UserActivity Activity() => activity ??= UserActivity.Replay(song, tagManager);
        return Clauses.All(c => ExactTest(c, song, dances, tagManager, Activity));
    }

    private static bool IsResolved(UserQuery c) => !c.IsEmpty && !c.IsIdentity;

    private static bool IsLegacyTouched(UserQuery c, List<DanceObject> filterDances) =>
        c.IsVoted && VoteDances(c, filterDances).Count == 0;

    private static bool NeedsPredicate(UserQuery c, List<DanceObject> filterDances, IndexCapabilities read)
    {
        if (!IsResolved(c))
        {
            return false;
        }

        if (c.IsVoted)
        {
            return !IsLegacyTouched(c, filterDances) && !read.UserVotes;
        }

        return c.IsTagClause;
    }

    private static string ClauseOData(UserQuery c, TagManager tagManager,
        List<DanceObject> filterDances, IndexCapabilities read)
    {
        if (!IsResolved(c))
        {
            return null;
        }

        if (c.IsVoted && !IsLegacyTouched(c, filterDances) && read.UserVotes)
        {
            return UserVotesOData(c, filterDances);
        }

        if (!NeedsPredicate(c, filterDances, read))
        {
            // l, h, a, and a vote clause with no dances at all (which has always meant "touched")
            return c.ODataFilter;
        }

        if (c.IsExclude)
        {
            // Nothing Azure knows is necessary for "didn't": the predicate does it all
            return null;
        }

        var touched = c.ODataFilter;
        if (c.IsTagged)
        {
            var tagOData = TagPushDown(TagArgument(c, tagManager), ParseTagArgument(c.Argument));
            if (tagOData != null)
            {
                return $"{touched} and {tagOData}";
            }
        }

        return touched;
    }

    /// <summary>
    /// The index holds <paramref name="tag"/> (a primary, <c>Value:Category</c>) where
    /// <see cref="UserTagActivity.Holds"/> looks for it: Music on the song, Style on a dance, Tempo
    /// and Other on either, narrowed by the clause's scope. Null for a category the index has no
    /// field for there.
    /// </summary>
    private static string TagPushDown(string tag, TagClauseArgument argument)
    {
        if (tag == null)
        {
            return null;
        }

        var (value, category) = UserTagActivity.Split(tag);
        value = value.Replace("'", "''");

        if (argument.DanceIds != null)
        {
            if (category is not ("Style" or "Tempo" or "Other"))
            {
                return null;
            }

            var fields = ScopeDances(argument)
                .Select(id => $"dance_{id}/{category}Tags/any(t: t eq '{value}')")
                .ToList();
            return fields.Count switch
            {
                0 => null,
                1 => fields[0],
                _ => $"({string.Join(" or ", fields)})",
            };
        }

        if (argument.SongOnly)
        {
            return category switch
            {
                "Music" => $"GenreTags/any(t: t eq '{value}')",
                "Tempo" or "Other" => $"{category}Tags/any(t: t eq '{value}')",
                _ => null,
            };
        }

        return category switch
        {
            "Music" => $"GenreTags/any(t: t eq '{value}')",
            "Style" => $"dance_ALL/StyleTags/any(t: t eq '{value}')",
            "Tempo" or "Other" =>
                $"({category}Tags/any(t: t eq '{value}') or dance_ALL/{category}Tags/any(t: t eq '{value}'))",
            _ => null,
        };
    }

    /// <summary>The vote clause on the UserVotes field: any (or, excluding, none) of its dances.</summary>
    private static string UserVotesOData(UserQuery c, List<DanceObject> filterDances)
    {
        var user = c.UserName.ToLowerInvariant();
        var sign = c.IsUpVoted ? '+' : '-';
        var entries = Dances.Instance.ExpandGroups(VoteDances(c, filterDances))
            .Where(d => d is not DanceGroup)
            .Select(d => d.Id)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .Select(id => $"{user}|{id}|{sign}".Replace("'", "''"))
            .ToList();

        if (entries.Count == 1)
        {
            return c.IsInclude
                ? $"{SongIndex.UserVotesField}/any(t: t eq '{entries[0]}')"
                : $"{SongIndex.UserVotesField}/all(t: t ne '{entries[0]}')";
        }

        var list = string.Join(",", entries);
        return c.IsInclude
            ? $"{SongIndex.UserVotesField}/any(t: search.in(t, '{list}', ','))"
            : $"{SongIndex.UserVotesField}/all(t: not search.in(t, '{list}', ','))";
    }

    private static string ClauseKey(UserQuery c, List<DanceObject> filterDances, TagManager tagManager)
    {
        var sign = c.IsInclude ? '+' : '-';
        var user = c.UserName.ToLowerInvariant();
        var argument = c.IsVoted
            ? string.Join(",", ExpandedVoteDances(c, filterDances).Select(d => d.Id).Order(StringComparer.Ordinal))
            : c.IsTagClause ? TagKey(c, tagManager) : null;
        return $"{sign}{user}|{c.Modifier}:{argument}";
    }

    private static Func<Song, Func<UserActivity>, bool> ClauseTest(UserQuery c,
        List<DanceObject> filterDances, TagManager tagManager)
    {
        var user = c.UserName;
        Func<Song, Func<UserActivity>, bool> test;
        if (c.IsVoted)
        {
            var vote = c.IsUpVoted ? 1 : -1;
            var dances = ExpandedVoteDances(c, filterDances);
            test = (s, _) => dances.Any(d => s.NormalizedUserDanceRating(user, d.Id) == vote);
        }
        else
        {
            var tag = TagArgument(c, tagManager);
            var levels = tag == null ? null : ScopeLevels(ParseTagArgument(c.Argument));
            test = tag == null
                ? (_, _) => false
                : c.IsTagged
                    ? (_, activity) => activity().For(user).Holds(tag, levels)
                    : (_, activity) => activity().For(user).Removed(tag, levels);
        }

        return c.IsInclude ? test : (s, a) => !test(s, a);
    }

    private static bool ExactTest(UserQuery c, Song song, List<DanceObject> filterDances,
        TagManager tagManager, Func<UserActivity> activity)
    {
        if (!IsResolved(c))
        {
            return true;
        }

        if ((c.IsVoted && !IsLegacyTouched(c, filterDances)) || c.IsTagClause)
        {
            return ClauseTest(c, filterDances, tagManager)(song, activity);
        }

        var mr = song.ModifiedBy.FirstOrDefault(
            m => string.Equals(m.UserName, c.UserName, StringComparison.OrdinalIgnoreCase));
        bool matches;
        if (c.IsLike)
        {
            matches = mr?.Like == true;
        }
        else if (c.IsHate)
        {
            matches = mr?.Like == false;
        }
        else
        {
            // a (and a vote clause with no dances) is "touched"; no modifier at all leaves out
            // the blocked list, as ODataFilter does
            matches = mr != null && (c.IsAny || mr.Like != false);
        }

        return c.IsInclude ? matches : !matches;
    }

    // A vote clause's dances: its argument, or the filter's own dances when it has none
    private static IReadOnlyList<DanceObject> VoteDances(UserQuery c, List<DanceObject> filterDances)
    {
        var own = c.ArgumentDances;
        return own.Count > 0 ? own : filterDances;
    }

    // As the vote search has always tested them: groups expanded to their members
    private static List<DanceObject> ExpandedVoteDances(UserQuery c, List<DanceObject> filterDances) =>
        [.. Dances.Instance.ExpandGroups(VoteDances(c, filterDances))
            .GroupBy(d => d.Id)
            .Select(g => g.First())];

    // A tag clause's tag, as the index has it: normalized and resolved to its primary
    private static string TagArgument(UserQuery c, TagManager tagManager)
    {
        var argument = ParseTagArgument(c.Argument);
        return argument == null ? null : UserActivity.Primary(argument.Tag, tagManager);
    }

    // The dances a scoped tag clause names, groups expanded to their members; unknown ids are
    // left out, so a scope with no known dance matches nothing rather than anything
    private static IReadOnlyList<string> ScopeDances(TagClauseArgument argument) =>
        [.. Dances.Instance
            .ExpandGroups(argument.DanceIds
                .Select(id => Dances.Instance.DanceFromId(id))
                .Where(d => d != null)
                .ToList())
            .Where(d => d is not DanceGroup)
            .Select(d => d.Id)
            .Distinct()
            .Order(StringComparer.Ordinal)];

    // The levels of a song a tag clause looks at (see UserTagActivity); null for all of them
    private static IReadOnlyList<string> ScopeLevels(TagClauseArgument argument) =>
        argument.SongOnly ? [UserTagActivity.SongLevel]
        : argument.DanceIds != null ? ScopeDances(argument)
        : null;

    // What a tag clause tests, for the cache key: two scopes are two different searches
    private static string TagKey(UserQuery c, TagManager tagManager)
    {
        var argument = ParseTagArgument(c.Argument);
        if (argument == null)
        {
            return null;
        }

        var tag = TagArgument(c, tagManager);
        var levels = ScopeLevels(argument);
        return levels == null ? tag
            : argument.SongOnly ? $"{tag}:{SongScope}"
            : $"{tag}:{string.Join(",", levels)}";
    }
    #endregion

    /// <summary>Splits a cell on <c>;</c>, skipping any an argument escaped.</summary>
    private static IEnumerable<string> SplitClauses(string cell)
    {
        var current = new StringBuilder();
        for (var i = 0; i < cell.Length; i++)
        {
            var ch = cell[i];
            if (ch == '\\' && i + 1 < cell.Length)
            {
                _ = current.Append(ch).Append(cell[i + 1]);
                i += 1;
            }
            else if (ch == ClauseSeparator)
            {
                yield return current.ToString();
                _ = current.Clear();
            }
            else
            {
                _ = current.Append(ch);
            }
        }

        yield return current.ToString();
    }
}
