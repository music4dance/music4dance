using DanceLibrary;

namespace m4dModels;

/// <summary>
/// One dance or dance group in a dance condition: a <see cref="DanceQueryItem"/> (the dance and its
/// votes), the tempo it's danced at on the song, and the tags that dance has to have
/// (<c>+Traditional:Style</c>) or not have (<c>-Modern:Style</c>). Written
/// <c>SLS+2@180..200|+Traditional:Style</c>.
/// </summary>
public sealed record DanceValue(string DanceId, int Threshold = 1, QueryRange Tempo = null,
    params IReadOnlyList<string> Tags)
{
    public DanceObject Dance => Dances.Instance.DanceFromId(DanceId);

    /// <summary>Null when it isn't one, or names a dance the site doesn't know</summary>
    public static DanceValue Parse(string value)
    {
        value = value.Trim();
        var bar = value.IndexOf('|');
        var head = bar < 0 ? value : value[..bar];
        var at = head.IndexOf('@');
        var item = at < 0 ? head : head[..at];

        if (!DanceQueryItem.IsValidValue(item))
        {
            return null;
        }

        var tempo = at < 0 ? null : QueryRange.Parse(head[(at + 1)..]);
        var tags = bar < 0 ? [] : value[(bar + 1)..].Split('|').Select(CanonicalTag).ToList();
        // The * marker is v2's: a tempo or a sort here names its dance instead. An item takes
        // anything left over as tags
        var parsed = DanceQueryItem.FromValue(item);
        if ((at >= 0 && tempo == null) || tags.Contains(null) || parsed.IsPrimary || !parsed.TagQuery.IsEmpty)
        {
            return null;
        }

        return new DanceValue(parsed.Id, parsed.Threshold, tempo,
            [.. tags.Distinct().Order(StringComparer.Ordinal)]);
    }

    public override string ToString()
    {
        var item = new DanceQueryItem { Id = DanceId, Threshold = Threshold, TagQuery = new TagQuery(null) };
        return item + (Tempo == null ? "" : $"@{Tempo}") + string.Concat(Tags.Select(t => "|" + t));
    }

    // The index has no musical genres for a dance, so that isn't something to search for
    private static string CanonicalTag(string tag)
    {
        var canonical = tag.Length > 0 && tag[0] is '+' or '-' ? TagKind.CanonicalTag(tag[1..]) : null;
        return canonical == null || TagKind.IsIn(canonical, TagKind.Music) ? null : tag[0] + canonical;
    }
}

/// <summary>Danced as any of these dances or dance groups: <c>dance:SLS;CHA</c></summary>
public sealed class DanceKind : ConditionKind
{
    public override string Name => "dance";

    public override string Canonical(string value) => DanceValue.Parse(value)?.ToString();

    public IReadOnlyList<DanceValue> Dances(QueryCondition condition) =>
        [.. condition.Values.Select(DanceValue.Parse)];

    public override string Phrase(QueryCondition condition)
    {
        var dances = Dances(condition);
        // One tempo or vote can follow a dance on its own. Anything else needs the brackets, to tell
        // it from the next dance and the next row
        return (condition.Negated ? "not danced as " : "danced as ") + Or(dances.Select(d =>
        {
            var limits = Limits(d).ToList();
            return d.Dance.Name + limits.Count switch
            {
                0 => "",
                1 when dances.Count == 1 && d.Tags.Count == 0 => $" {limits[0]}",
                _ => $" ({string.Join(", ", limits)})",
            };
        }));
    }

    private static IEnumerable<string> Limits(DanceValue dance)
    {
        if (dance.Tempo != null)
        {
            yield return $"at {TempoKind.Describe(dance.Tempo)}";
        }

        if (dance.Threshold != 1)
        {
            var votes = Math.Abs(dance.Threshold);
            yield return $"with at {(dance.Threshold > 0 ? "least" : "most")} {votes} {(votes == 1 ? "vote" : "votes")}";
        }

        foreach (var tag in dance.Tags)
        {
            yield return $"{(tag[0] == '-' ? "not " : "")}tagged {TagKind.Label(tag[1..])}";
        }
    }
}
