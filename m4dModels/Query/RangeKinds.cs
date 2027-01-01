namespace m4dModels;

/// <summary>A range of one of the song's own numbers</summary>
public abstract class RangeKind : ConditionKind
{
    public override bool TakesAlternatives => false;

    public override string Canonical(string value) => QueryRange.Parse(value)?.ToString();

    public static QueryRange Range(QueryCondition condition) => QueryRange.Parse(condition.Values[0]);
}

/// <summary>The song's tempo in beats per minute: <c>tempo:100..120</c></summary>
public sealed class TempoKind : RangeKind
{
    public override string Name => "tempo";

    public override string Phrase(QueryCondition condition)
    {
        var range = Range(condition);
        if (!condition.Negated)
        {
            return $"at {Describe(range)}";
        }

        // Not "not at", which would sound like it includes songs without a tempo
        return !range.Max.HasValue ? $"slower than {QueryRange.Number(range.Min)} BPM"
            : !range.Min.HasValue ? $"faster than {QueryRange.Number(range.Max)} BPM"
            : $"with a tempo {(range.Min == range.Max ? "other than" : "outside")} {Describe(range)}";
    }

    /// <summary>"84 to 90 BPM", "100 BPM or faster"</summary>
    public static string Describe(QueryRange range) =>
        range.Min.HasValue && range.Max.HasValue
            ? range.Describe(n => QueryRange.Number(n), "", "") + " BPM"
            : range.Describe(n => $"{QueryRange.Number(n)} BPM", "or faster", "or slower");
}

/// <summary>The song's length in whole seconds: <c>length:..240</c></summary>
public sealed class LengthKind : RangeKind
{
    public override string Name => "length";

    public override string Canonical(string value)
    {
        var range = QueryRange.Parse(value);
        return range == null || range.Min % 1 > 0 || range.Max % 1 > 0 ? null : range.ToString();
    }

    public override string Phrase(QueryCondition condition)
    {
        var range = Range(condition);
        var text = range.Describe(Clock, "or longer", "or shorter");
        return !condition.Negated ? $"lasting {text}"
            : !range.Max.HasValue ? $"lasting less than {Clock(range.Min.Value)}"
            : !range.Min.HasValue ? $"lasting more than {Clock(range.Max.Value)}"
            : $"with a length {(range.Min == range.Max ? "other than" : "outside")} {text}";
    }

    private static string Clock(decimal seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";
}
