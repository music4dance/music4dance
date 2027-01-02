using DanceLibrary;

using System.Diagnostics;

namespace m4dModels;

public class DanceQuery
{
    private const string AllRef = "ALL"; // Special 'All dances' value
    private const string And = "AND"; // Exclusive + Explicit
    private const string AndX = "ADX"; // Exclusive + Inferred (legacy)
    private const string OneOfX = "OOX"; // Inclusive + Inferred (legacy)

    public DanceQuery(string query = null)
    {
        Query = NormalizeQuery(query ?? string.Empty);
        if (string.Equals(AllRef, Query, StringComparison.InvariantCultureIgnoreCase))
        {
            Query = string.Empty;
        }
    }

    // Normalize the query to map inferred operators to explicit ones
    private static string NormalizeQuery(string query)
    {
        if (query.StartsWith(AndX + ",", StringComparison.InvariantCultureIgnoreCase))
            return string.Concat(And, ",", query.AsSpan(AndX.Length + 1));
        if (query.StartsWith(OneOfX + ",", StringComparison.InvariantCultureIgnoreCase))
            return query[(OneOfX.Length + 1)..]; // Remove OOX, treat as inclusive (no prefix)
        return query;
    }

    public string Query { get; }

    public bool All => string.IsNullOrEmpty(Query);

    public bool IsComplex
    {
        get
        {
            var dances = Items.ToList();
            return dances.Count > 1 ||
                dances.Count == 1 && dances.Any(d => !d.IsSimple);
        }
    }

    public IEnumerable<DanceQueryItem> Items => ItemValues.Select(DanceQueryItem.FromValue);

    // False when any item is malformed or names an unknown dance (Items would throw).
    public bool IsValid => ItemValues.All(DanceQueryItem.IsValidValue);

    private List<string> ItemValues
    {
        get
        {
            var items = Query
                .Split(',')
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();

            if (items.Count > 0 && string.Equals(items[0], And, StringComparison.OrdinalIgnoreCase))
            {
                items.RemoveAt(0);
            }

            return items;
        }
    }

    public IEnumerable<string> DanceIds => Items.Select(d => d.Id);
    public IEnumerable<DanceObject> Dances => Items.Select(d => d.Dance);

    // Explicit override for which dance's rating/tempo fields to use when more than one
    // dance is selected (see DanceQueryItem.IsPrimary). A marked plain dance is its own
    // target; a marked DanceGroup has no per-dance rating/tempo fields of its own, so it
    // only resolves when DanceQueryItem.PrimaryTargetId names one of the group's members
    // (this is how selecting a group's member dance in the scope chooser is represented,
    // even though that member was never itself a top-level selected item).
    public string PrimaryDanceId
    {
        get
        {
            foreach (var item in Items)
            {
                if (!item.IsPrimary)
                {
                    continue;
                }

                if (item.Dance is DanceLibrary.DanceGroup group)
                {
                    var targetId = item.PrimaryTargetId;
                    var member = targetId != null
                        ? group.Members.FirstOrDefault(m =>
                            string.Equals(m.Id, targetId, StringComparison.OrdinalIgnoreCase))
                        : null;
                    if (member != null)
                    {
                        // Return the canonical member id, not the raw (possibly differently
                        // cased) target from the filter string - downstream OData field paths
                        // like dance_{id}/Votes must match the indexed field name exactly.
                        return member.Id;
                    }
                    continue;
                }

                return item.Id;
            }

            return null;
        }
    }

    public bool IsExclusive
    {
        get
        {
            // Exclusive if starts with AND and more than one dance
            return StartsWith(And) && Query.IndexOf(',', And.Length + 1) != -1;
        }
    }

    // includeUnconfirmed opts a dance-scoped query back into unconfirmed-only matches for that
    // dance (CruftFilter.UnconfirmedDances) - see SongFilter.GetDanceODataFilter, the only caller
    // that passes true. It can't respect item.Threshold (the -1 sentinel carries no magnitude,
    // only "unconfirmed-only" - see SongIndex.DocumentFromSong), so opting in surfaces every
    // unconfirmed-only match for the dance regardless of the requested threshold.
    public virtual string GetODataFilter(DanceMusicCoreService dms, bool includeUnconfirmed = false)
    {
        var dances = DanceLibrary.Dances.Instance.ExpandGroups(Dances).ToList();
        if (dances.Count == 0)
        {
            return null;
        }

        var con = IsExclusive ? "and" : "or";
        var groupFilters = new List<string>();

        foreach (var item in Items)
        {
            // Dances belonging to the same selected item (e.g. all the sub-styles a
            // "Waltz" group expands into) are combined with 'or' - a song only needs to
            // match one of them. Separately selected items are combined with the query's
            // overall connector ('and' for exclusive/"all", 'or' for inclusive/"any").
            var matches = dances.Where(d =>
                d.Id == item.Id ||
                ((d as DanceType)?.Groups?.Any(g => g.Id == item.Id) ?? false)).ToList();

            if (matches.Count == 0)
            {
                Trace.WriteLine($"Invalid DanceQuery = {Query}, Dance = {item.Id}");
                continue;
            }

            var subFilters = matches.Select(d =>
            {
                var danceField = $"dance_{d.Id}";
                var voteClause =
                    $"{danceField}/Votes {(item.Threshold > 0 ? "ge" : "le")} {Math.Abs(item.Threshold)}";
                if (includeUnconfirmed)
                {
                    voteClause = $"({voteClause} or {danceField}/Votes eq -1)";
                }

                var filterParts = new List<string> { voteClause };

                // Use generalized TagQuery OData for this dance field (with tag ring expansion)
                if (item.TagQuery != null && item.TagQuery.TagList != null && !item.TagQuery.TagList.IsEmpty)
                {
                    var tagOData = item.TagQuery.GetODataFilterForDanceField(danceField, dms);
                    if (!string.IsNullOrEmpty(tagOData))
                    {
                        filterParts.Add(tagOData);
                    }
                }

                return $"({string.Join(" and ", filterParts)})";
            }).ToList();

            groupFilters.Add(subFilters.Count == 1 ? subFilters[0] : $"({string.Join(" or ", subFilters)})");
        }

        return $"({string.Join($" {con} ", groupFilters)})";
    }

    public virtual IList<string> ODataSort(string order)
    {
        if (PrimaryDanceId != null)
        {
            return [$"dance_{PrimaryDanceId}/Votes {order}"];
        }

        var dances = DanceLibrary.Dances.Instance.ExpandGroups(Dances).ToList();
        // Only sort by a single dance if there is one, otherwise sort by the overall votes for all dances
        if (dances.Count == 1)
        {
            return [$"dance_{dances[0].Id}/Votes {order}"];
        }
        return [$"dance_ALL/Votes {order}"];
    }
    public string ShortDescription => string.Join(", ", Items.Select(dt => dt.ShortDescription));

    public bool HasDance(string id)
    {
        return DanceIds.Contains(id, StringComparer.OrdinalIgnoreCase);
    }

    public DanceQuery AddDance(string dance)
    {
        var q = Query;
        q = string.IsNullOrWhiteSpace(q) ? dance : q + "," + dance;
        return new DanceQuery(q);
    }

    public DanceQuery MakeInclusive()
    {
        // If exclusive, remove AND prefix to make inclusive (no prefix)
        return IsExclusive
            ? new DanceQuery(RemoveQualifier())
            : this;
    }

    public DanceQuery MakeExclusive()
    {
        // If not exclusive and more than one dance, add AND prefix
        return !IsExclusive && DanceIds.Count() > 1
            ? new DanceQuery(And + "," + Query)
            : this;
    }

    public override string ToString()
    {
        var items = Items.ToList();
        var count = items.Count;
        var prefix = IsExclusive ? "all" : "any";
        var connector = IsExclusive ? "and" : "or";

        switch (count)
        {
            case 0:
                return "songs";
            case 1:
                return $"{items[0].Description} songs";
            case 2:
                return
                    $"songs danceable to {prefix} of {items[0].Description} {connector} {items[1].Description}";
            default:
                var last = items[count - 1];
                items.RemoveAt(count - 1);
                return
                    $"songs danceable to {prefix} of {string.Join(", ", items.Select(t => t.Description))} {connector} {last.Description}";
        }
    }

    private bool StartsWith(string qualifier)
    {
        // Only check for explicit AND
        return Query.StartsWith(qualifier + ",", StringComparison.InvariantCultureIgnoreCase);
    }

    private string RemoveQualifier()
    {
        // Remove AND prefix if present
        if (Query.StartsWith(And + ",", StringComparison.InvariantCultureIgnoreCase))
            return Query[(And.Length + 1)..];
        return Query;
    }
}
