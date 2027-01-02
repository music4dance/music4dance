using DanceLibrary;

namespace m4dModels;

/// <summary>
/// Between a v2 filter and a <see cref="SongQuery"/>. v2 stays the spelling of every search it can
/// say, so that a search has one spelling and existing links never change; <see cref="Spelling"/>
/// is where that's decided. Mirrors SongQueryConverter.ts, and song-queries.json holds the cases
/// both sides test.
/// </summary>
public static class SongQueryConverter
{
    private static readonly (string Option, string Field)[] s_fields =
        [("title", "Title"), ("artist", "Artist"), ("album", "Albums")];

    /// <summary>The filter string to use for a search: v2 when it can say it, or else v3</summary>
    public static string Spelling(SongQuery query) =>
        ToFilter(query)?.ToString() ?? query.Normalize().ToString();

    /// <summary>
    /// A v1 or v2 filter as a query; null for one that rows can't show (a raw search, a dance or a
    /// tag that v3 would refuse, more rows than it takes). It's the same search, with one
    /// exception: a tempo range and a <c>*</c> on one of several dances becomes that dance's own
    /// tempo, which no longer limits the others. So keep the filter until the user changes something.
    /// </summary>
    public static SongQuery FromFilter(SongFilter filter)
    {
        if (filter.IsRaw || filter.IsNewerVersion || !filter.DanceQuery.IsValid)
        {
            return null;
        }

        try
        {
            return Read(filter);
        }
        catch (QueryFormatException)
        {
            return null;
        }
    }

    /// <summary>The v2 filter for a query, or null when only v3 can say it.</summary>
    public static SongFilter ToFilter(SongQuery query)
    {
        query = query.Normalize();
        var rows = Rows(query.Where);
        var filter = rows == null ? null : Write(query, rows);
        if (filter == null)
        {
            return null;
        }

        // v2 has corners that a value can fall into (a search for ".", a dance tag with a comma in
        // it), so it has to read back as the same search
        var back = FromFilter(SongFilter.Create(false, filter.ToString()));
        return back != null && Key(back, Rows(back.Where)) == Key(query, rows) ? filter : null;
    }

    #region From v2

    private static SongQuery Read(SongFilter filter)
    {
        var tempo = new QueryRange(filter.TempoMin, filter.TempoMax);
        var length = new QueryRange(filter.LengthMin, filter.LengthMax);

        // v2's one tempo range is the tempo of its one dance, or of the one it marks
        var danceQuery = filter.DanceQuery;
        var dances = danceQuery.Items.ToList();
        var marked = filter.IsSingleDance ? null : danceQuery.PrimaryDanceId;
        var tempoDance = tempo.IsEmpty ? null : filter.IsSingleDance ? dances[0].Id : marked;
        if (tempoDance != null && dances.All(d => d.Id != tempoDance))
        {
            // Marked within a group, whose tempo can't be one member's
            return null;
        }

        var values = dances.Select(d => new DanceValue(d.Id, d.Threshold, d.Id == tempoDance ? tempo : null,
            [.. QualifiedTags(d.TagQuery)]).ToString()).ToList();

        var hide = false;
        var rows = new List<QueryNode>();
        rows.AddRange(values.Count == 0 ? []
            : danceQuery.IsExclusive ? values.Select(v => new QueryCondition(ConditionKind.Dance, v))
            : [new QueryCondition(ConditionKind.Dance, values)]);
        rows.AddRange(ReadWords(filter.KeywordQuery));
        rows.AddRange(ReadTags(filter.TagQuery));
        if (!tempo.IsEmpty && tempoDance == null)
        {
            rows.Add(new QueryCondition(ConditionKind.Tempo, tempo.ToString()));
        }

        if (!length.IsEmpty)
        {
            rows.Add(new QueryCondition(ConditionKind.Length, length.ToString()));
        }

        var (include, exclude) = filter.SplitPurchase();
        rows.AddRange(ReadServices(include, false));
        rows.AddRange(ReadServices(exclude, true));

        foreach (var clause in filter.UserFilter.Clauses.Where(c => !c.IsNull))
        {
            if (clause is { IsExclude: true, IsIdentity: true, IsHate: true })
            {
                hide = true;
            }
            else
            {
                rows.AddRange(ReadUser(clause, dances));
            }
        }

        var query = new SongQuery(new QueryGroup(GroupMode.All, rows))
        {
            Action = SongQuery.CanonicalAction(filter.Action),
            Sort = ReadSort(filter, marked),
            Level = (filter.Level ?? 0) & (int)CruftFilter.AllCruft,
            HideBlocked = hide,
            Page = Math.Max(filter.Page ?? 1, 1),
        };
        return query.Where.IsWithinLimits ? query : null;
    }

    // A sort that v2 doesn't know is the default, as it is for v2, and so is the closest match
    private static QuerySort ReadSort(SongFilter filter, string marked)
    {
        var order = (filter.SortOrder ?? "").Replace("_asc", "", StringComparison.OrdinalIgnoreCase);
        var sort = order.Contains('@') ? null : QuerySort.Parse(order);
        var id = sort is null or { Id: SongSort.Closest }
            ? filter.TextSearch ? SongSort.Closest : SongSort.Dances
            : sort.Id;
        return marked != null && QuerySort.TakesDance(id)
            ? new QuerySort(id, marked, sort?.Descending ?? false)
            : sort;
    }

    private static IEnumerable<QueryCondition> ReadWords(KeywordQuery keywords) =>
        keywords.Clauses.Select(c => keywords.IsLucene
            ? new QueryCondition(ConditionKind.Words,
                [WordsKind.AllWords, .. s_fields.Where(f => f.Field == c.Field).Select(f => f.Option)], [c.Value])
            : new QueryCondition(ConditionKind.Words, c.Value));

    private static IEnumerable<QueryCondition> ReadTags(TagQuery tags)
    {
        // Only a dance has styles, so v2 looks for those on the dances even with a ^
        IReadOnlyList<string> Options(string tag) =>
            tags.ExcludeDanceTags && !TagKind.IsIn(tag, TagKind.Style) ? [TagKind.SongOnly] : [];

        List<string> Signed(char sign) => [.. QualifiedTags(tags)
            .Where(t => t[0] == sign).Select(t => TagKind.CanonicalTag(t[1..]) ?? throw new QueryFormatException("Unknown tag"))];

        // Every tag is wanted, and none of the excluded ones are
        return Signed('+').Select(t => new QueryCondition(ConditionKind.Tag, Options(t), [t]))
            .Concat(Signed('-').GroupBy(t => Options(t).Count).OrderByDescending(g => g.Key)
                .Select(g => new QueryCondition(ConditionKind.Tag, Options(g.First()), [.. g]) { Negated = true }));
    }

    // With a sign on any of the tags, the ones without are ignored
    private static List<string> QualifiedTags(TagQuery tags)
    {
        var signed = tags.WrittenTags.Where(t => t[0] is '+' or '-').ToList();
        return signed.Count > 0 ? signed : [.. tags.WrittenTags.Select(t => "+" + t)];
    }

    private static IEnumerable<QueryCondition> ReadServices(string services, bool negated) =>
        string.IsNullOrWhiteSpace(services) ? []
            : [new QueryCondition(ConditionKind.Service, [.. services.Select(c => c.ToString())]) { Negated = negated }];

    private static IEnumerable<QueryCondition> ReadUser(UserQuery clause, List<DanceQueryItem> dances)
    {
        QueryCondition Row(char modifier, string argument, bool negated) =>
            new(ConditionKind.User, UserKind.Value(new UserQuery("+" + clause.UserName, true, modifier, argument)))
            {
                Negated = negated
            };

        if (clause.IsVoted)
        {
            // A vote without dances is for the filter's own, and without those it's any edit
            var ids = (clause.ArgumentDances.Count > 0 ? clause.ArgumentDances.Select(d => d.Id) : dances.Select(d => d.Id))
                .ToList();
            return ids.Count > 0
                ? [Row(clause.Modifier.Value, string.Join(",", ids), clause.IsExclude)]
                : [Row('a', null, clause.IsExclude)];
        }

        if (clause.IsTagClause || clause.IsList)
        {
            return [Row(clause.Modifier.Value, clause.IsList ? null : clause.Argument, clause.IsExclude)];
        }

        // Including a user with no modifier leaves out what they blocked
        return clause.IsInclude && clause.Modifier != 'a'
            ? [Row('a', null, false), Row('h', null, true)]
            : [Row('a', null, clause.IsExclude)];
    }

    #endregion

    #region To v2

    /// <summary>
    /// The search as rows that all have to match, or null when it takes groups. "Any of (Salsa;
    /// Cha Cha)" is one row with two dances, and "not Pop, not Rock" is one that says not either.
    /// </summary>
    private static List<QueryCondition> Rows(QueryGroup where)
    {
        var tree = where.PushNegation();
        if (tree.Mode == GroupMode.Any)
        {
            tree = new QueryGroup(GroupMode.All, tree);
        }

        var rows = tree.Children
            .Select(c => c is QueryGroup group ? Merge(group.Children, false) : [c])
            .ToList();
        // Left with more than one, a group is a real "or"
        return rows.Any(r => r.Count != 1 || r[0] is QueryGroup)
            ? null
            : [.. Merge(rows.Select(r => r[0]), true).Cast<QueryCondition>().SelectMany(Split).Distinct()];
    }

    // Conditions that differ only in their values, as one
    private static List<QueryNode> Merge(IEnumerable<QueryNode> nodes, bool negated) =>
        [.. nodes
            .GroupBy(n => n is QueryCondition c && c.Negated == negated && c.Kind.TakesAlternatives
                ? $"{c.Kind}.{string.Join(".", c.Options)}"
                : $"({n})")
            .Select(g => g.First() is QueryCondition { Kind.TakesAlternatives: true } first
                ? new QueryCondition(first.Kind, first.Options,
                    [.. g.Cast<QueryCondition>().SelectMany(c => c.Values)]) { Negated = first.Negated }
                : g.First())];

    // v2 has a clause for each thing a user did
    private static IEnumerable<QueryCondition> Split(QueryCondition row) =>
        row.Negated && row.Kind == ConditionKind.User
            ? row.Values.Select(v => new QueryCondition(row.Kind, v) { Negated = true })
            : [row];

    private static SongFilter Write(SongQuery query, List<QueryCondition> rows)
    {
        List<QueryCondition> Of(ConditionKind kind, bool negated = false) =>
            [.. rows.Where(r => r.Kind == kind && r.Negated == negated)];

        var tempos = Of(ConditionKind.Tempo);
        var lengths = Of(ConditionKind.Length);
        // v2 can only leave out tags, services and what a user did, and has one range of each kind
        if (rows.Any(r => r.Negated && r.Kind != ConditionKind.Tag && r.Kind != ConditionKind.Service && r.Kind != ConditionKind.User) ||
            tempos.Count > 1 || lengths.Count > 1 || Of(ConditionKind.Service).Count > 1)
        {
            return null;
        }

        var filter = SongFilter.Create(false);
        filter.Version = 2;
        filter.Action = query.Action;
        filter.SortOrder = WriteSort(query);
        filter.Level = query.Level == 0 ? null : query.Level;
        filter.Page = query.Page <= 1 ? null : query.Page;
        filter.Purchase = WriteServices(Of(ConditionKind.Service), Of(ConditionKind.Service, true));

        var tempo = tempos.Count == 0 ? null : RangeKind.Range(tempos[0]);
        var length = lengths.Count == 0 ? null : RangeKind.Range(lengths[0]);
        if (HasZero(tempo) || HasZero(length))
        {
            return null;
        }

        filter.LengthMin = (int?)length?.Min;
        filter.LengthMax = (int?)length?.Max;

        return WriteDances(filter, query, Of(ConditionKind.Dance), tempo) &&
            WriteWords(filter, Of(ConditionKind.Words)) &&
            WriteTags(filter, Of(ConditionKind.Tag), Of(ConditionKind.Tag, true)) &&
            WriteUsers(filter, query, [.. rows.Where(r => r.Kind == ConditionKind.User)])
                ? filter
                : null;
    }

    // A mark makes the default sort that dance's, and the search form leaves out the default
    private static string WriteSort(SongQuery query)
    {
        var byDefault = query.Sort is { Id: SongSort.Dances, DanceId: not null, Descending: false } &&
            (query with { Sort = null }).EffectiveSort.Id == SongSort.Dances;
        return query.Sort == null || byDefault ? null : (query.Sort with { DanceId = null }).ToString();
    }

    // The client's v2 takes a 0 for no limit
    private static bool HasZero(QueryRange range) => range != null && (range.Min == 0 || range.Max == 0);

    private static bool WriteDances(SongFilter filter, SongQuery query, List<QueryCondition> rows, QueryRange tempo)
    {
        var exclusive = rows.Count > 1;
        if (exclusive && rows.Any(r => r.Values.Count > 1))
        {
            return false;
        }

        var dances = rows.SelectMany(r => ConditionKind.Dance.Dances(r)).ToList();
        var single = dances.Count == 1 && dances[0].Dance is not DanceGroup;
        var timed = dances.Where(d => d.Tempo != null).ToList();
        var marked = query.Sort?.DanceId;
        if (timed.Count > 0)
        {
            // v2's range has to be for every result, and it's the marked dance's if there's more
            // than one. A mark also changes what a dance or tempo sort goes by
            if (timed.Count > 1 || tempo != null || HasZero(timed[0].Tempo) || timed[0].Dance is DanceGroup || !(single || exclusive) ||
                (exclusive && (marked ?? timed[0].DanceId) != timed[0].DanceId) ||
                (exclusive && marked == null && QuerySort.TakesDance(query.EffectiveSort.Id)))
            {
                return false;
            }

            tempo = timed[0].Tempo;
            marked = single ? marked : timed[0].DanceId;
        }
        else if (tempo != null && (single || marked != null))
        {
            return false;
        }

        filter.TempoMin = tempo?.Min;
        filter.TempoMax = tempo?.Max;

        var items = dances.Select(d => new DanceQueryItem
        {
            Id = d.DanceId,
            Threshold = d.Threshold,
            TagQuery = new TagQuery(null)
        }).ToList();
        if (marked != null)
        {
            var item = items.FirstOrDefault(i => i.Id == marked);
            var group = items.FirstOrDefault(i => i.Dance is DanceGroup g && g.Members.Any(m => m.Id == marked));
            if (item == null && group == null)
            {
                return false;
            }

            (item ?? group).IsPrimary = true;
            (item ?? group).PrimaryTargetId = item == null ? marked : null;
        }

        // With the tags in their own order, which an item would sort another way than the client does.
        // Not valid when a tag has a comma in it
        var danceQuery = new DanceQuery(string.Join(",",
            items.Zip(dances, (item, dance) => string.Join("|", dance.Tags.Prepend(item.ToString())))));
        if (!danceQuery.IsValid)
        {
            return false;
        }

        filter.Dances = danceQuery.All ? null : (exclusive ? danceQuery.MakeExclusive() : danceQuery).Query;
        return true;
    }

    private static bool WriteWords(SongFilter filter, List<QueryCondition> rows)
    {
        if (rows.Any(r => r.Values.Count > 1))
        {
            return false;
        }

        if (rows.Count == 1 && rows[0].Options.Count == 0)
        {
            filter.SearchString = rows[0].Values[0];
            return true;
        }

        // Otherwise it's all of the words, in one field or in any
        var fields = rows.Select(r => s_fields
            .Where(f => r.Options.Contains(f.Option)).Select(f => f.Field).DefaultIfEmpty(KeywordQuery.Everywhere).ToList()).ToList();
        if (rows.Any(r => !r.Options.Contains(WordsKind.AllWords)) || fields.Any(f => f.Count > 1) ||
            fields.Count(f => f[0] == KeywordQuery.Everywhere) > 1)
        {
            return false;
        }

        filter.SearchString = rows.Count == 0 ? null
            : KeywordQuery.AllWords(rows.Select((r, i) => (fields[i][0], r.Values[0]))).Query;
        return true;
    }

    private static bool WriteTags(SongFilter filter, List<QueryCondition> include, List<QueryCondition> exclude)
    {
        var tags = include.Concat(exclude).SelectMany(r => r.Values.Select(v =>
            (Text: (r.Negated ? "-" : "+") + v, SongOnly: r.Options.Count > 0))).ToList();
        var songOnly = tags.Any(t => t.SongOnly);
        // One ^ is for every tag but the styles, which it makes no difference to
        if (include.Any(r => r.Values.Count > 1) ||
            tags.Any(t => t.SongOnly != songOnly && !TagKind.IsIn(t.Text, TagKind.Style)))
        {
            return false;
        }

        filter.Tags = tags.Count == 0 ? null : (songOnly ? "^" : "") + string.Join("|", tags.Select(t => t.Text));
        return true;
    }

    private static string WriteServices(List<QueryCondition> include, List<QueryCondition> exclude)
    {
        static string Letters(List<QueryCondition> rows) => string.Concat(rows.SelectMany(r => r.Values));
        return SongFilter.JoinPurchase(Letters(include), Letters(exclude));
    }

    private static bool WriteUsers(SongFilter filter, SongQuery query, List<QueryCondition> rows)
    {
        if (rows.Any(r => r.Values.Count > 1))
        {
            return false;
        }

        var clauses = rows.Select(r => UserKind.Clause(r.Values[0], !r.Negated));
        var users = UserFilter.FromClauses(
            (query.HideBlocked ? clauses.Prepend(new UserQuery(UserQuery.IdentityUser, false, 'h')) : clauses)
            .DistinctBy(c => c.Query));
        filter.User = users.IsEmpty ? null : users.ToString();
        // It drops what's over its limits, which would change the search
        return users.Ignored.Count == 0;
    }

    // What a search says, whatever order its rows and values are in
    private static string Key(SongQuery query, List<QueryCondition> rows)
    {
        var hidden = $"{UserQuery.IdentityUser}|h";
        var hide = query.HideBlocked || rows.Any(IsHidden);
        var parts = rows.Where(r => !IsHidden(r)).Select(r =>
            new QueryCondition(r.Kind, r.Options, [.. r.Values.Order(StringComparer.Ordinal)]) { Negated = r.Negated }.ToString());
        return string.Join("\n", [query.Sort?.ToString(), query.Level, hide, query.Page, .. parts.Order(StringComparer.Ordinal)]);

        bool IsHidden(QueryCondition row) =>
            row.Kind == ConditionKind.User && row.Negated && row.Values.Count == 1 && row.Values[0] == hidden;
    }

    #endregion
}
