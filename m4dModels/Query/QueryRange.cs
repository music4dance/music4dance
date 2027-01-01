using System.Globalization;
using System.Text.RegularExpressions;

namespace m4dModels;

/// <summary>A range that may be open at either end: <c>84..90</c>, <c>100..</c>, <c>..240</c>.</summary>
public sealed partial record QueryRange(decimal? Min, decimal? Max)
{
    public bool IsEmpty => !Min.HasValue && !Max.HasValue;

    /// <summary>The range, or null when it isn't one (no ends, or the wrong way round)</summary>
    public static QueryRange Parse(string value)
    {
        var match = RangeRegex().Match(value.Trim());
        if (!match.Success)
        {
            return null;
        }

        // "0 to 90" is "90 or less", but "0 or more" does say something: that the number is known
        var (min, max) = (End(match.Groups[1]), End(match.Groups[2]));
        var range = new QueryRange(min == 0 && max.HasValue ? null : min, max);
        return range.IsEmpty || range.Min > range.Max ? null : range;
    }

    public override string ToString() => $"{Number(Min)}..{Number(Max)}";

    /// <summary>"84 to 90", "100 or more", "240 or less", with the ends written by <paramref name="format"/></summary>
    public string Describe(Func<decimal, string> format, string more, string less) =>
        !Max.HasValue ? $"{format(Min.Value)} {more}"
        : !Min.HasValue ? $"{format(Max.Value)} {less}"
        : Min == Max ? format(Min.Value)
        : $"{format(Min.Value)} to {format(Max.Value)}";

    public static string Number(decimal? value) =>
        value?.ToString("0.######", CultureInfo.InvariantCulture) ?? string.Empty;

    private static decimal? End(Group group) =>
        group.Success ? decimal.Parse(group.Value, CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"^([0-9]{1,6}(?:\.[0-9]{1,6})?)?\.\.([0-9]{1,6}(?:\.[0-9]{1,6})?)?\z")]
    private static partial Regex RangeRegex();
}
