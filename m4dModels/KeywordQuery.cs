using System.Text.RegularExpressions;

namespace m4dModels;


public class KeywordQuery(string s = "")
{
    /// <summary>The part of a search that isn't for one field</summary>
    public const string Everywhere = "Everywhere";

    private readonly string data = s ?? "";

    /// <summary>
    /// The query for these parts: a simple one, which matches any of its words, when there's only
    /// <see cref="Everywhere"/>, or else <see cref="AllWords"/>.
    /// </summary>
    public static KeywordQuery FromParts(Dictionary<string, string> parts) =>
        parts.Any(p => !string.IsNullOrWhiteSpace(p.Value) && p.Key != Everywhere)
            ? AllWords(parts.Select(p => (p.Key, p.Value)))
            : new KeywordQuery(parts.GetValueOrDefault(Everywhere));

    /// <summary>The query for songs that have all the words of every part where it looks for them</summary>
    public static KeywordQuery AllWords(IEnumerable<(string Field, string Value)> parts) =>
        new("`" + string.Join(" ", parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .OrderBy(p => p.Field == Everywhere)
            .Select(p => p.Field == Everywhere ? p.Value : $"{p.Field}:({EscapeGrouping(p.Value)})")));

    /// <summary>
    /// The text by the field it's for, <see cref="Everywhere"/> last. Unlike GetField, a repeated
    /// field (`Artist:(Ricky) Artist:(Martin)) keeps every clause.
    /// </summary>
    public IReadOnlyList<(string Field, string Value)> Clauses
    {
        get
        {
            var fields = !IsLucene ? [] : _regex.Matches(Keywords)
                .Select(m => (Field: m.Groups["field"].Value, Value: Unescape(m.Groups["search"].Value).Trim()));
            var everywhere = (IsLucene ? _regex.Replace(Keywords, "") : data).Trim();
            return [.. fields.Append((Field: Everywhere, Value: everywhere)).Where(c => c.Value.Length > 0)];
        }
    }

    public bool IsLucene => data.StartsWith('`');

    public string Keywords
    {
        get { return IsLucene ? data[1..] : data; }
    }

    public string Query
    {
        get { return data; }
    }

    /// <summary>
    /// The search text to send to Azure Search. A Lucene (field) query is rebuilt from its parts
    /// with every value escaped, so user text is always searched literally: an artist like
    /// "IAMSU!", "AC/DC" or "OR" otherwise makes Azure reject the whole query with a 400. The
    /// field syntax itself is the only Lucene the user gets. Simple queries pass through.
    /// </summary>
    public string AzureSearch
    {
        get
        {
            if (!IsLucene)
            {
                return data;
            }

            // An empty group is invalid Lucene, and Clauses has no blank ones
            return string.Join(" ", Clauses.Select(c => c.Field == Everywhere
                ? EscapeLucene(c.Value)
                : $"{c.Field}:({EscapeLucene(c.Value)})"));
        }
    }

    /// <summary>
    /// Escapes every Lucene special character and lowercases the operator words AND, OR and NOT
    /// (escaping one turns it into a term that matches nothing).
    /// </summary>
    public static string EscapeLucene(string value) =>
        _operatorWords.Replace(
            _luceneSpecial.Replace(value, @"\$0"),
            m => m.Value.ToLowerInvariant());

    // Inside a field's parentheses only \, ( and ) are structural; escaping them lets a value
    // like "Earth, Wind & Fire (Remix)" round-trip through the query string.
    private static string EscapeGrouping(string value) => _grouping.Replace(value, @"\$0");

    private static string Unescape(string value) => _escaped.Replace(value, "$1");

    public KeywordQuery Update(string part, string value)
    {
        var parts = Fields;
        if (!string.IsNullOrWhiteSpace(value))
        {
            parts[part] = value;
        }
        else
        {
            _ = parts.Remove(part);
        }
        return FromParts(parts);
    }

    public string Description
    {
        get
        {
            if (string.IsNullOrEmpty(data))
            {
                return "";
            }

            if (!IsLucene)
            {
                return $"containing the text \"{data}\"";
            }

            var fields = Fields;
            var all = fields.TryGetValue("Everywhere", out var value) ? value : "";
            _ = fields.Remove("Everywhere");

            if (!string.IsNullOrEmpty(all) && fields.Count == 0)
            {
                return $"containing the text \"{all}\"";
            }

            var result = "where";
            var first = true;
            if (!string.IsNullOrEmpty(all))
            {
                result = $"containing the text \"{all}\" anywhere";
                first = false;
            }

            foreach (var @field in fields)
            {
                if (!first)
                {
                    result += " and";
                }
                result += $" {@field.Key.ToLower()} contains \"{@field.Value}\"";
                first = false;
            }

            return result;
        }
    }

    public string ShortDescription
    {
        get
        {
            if (string.IsNullOrEmpty(data))
            {
                return "";
            }

            if (!IsLucene)
            {
                return $"\"{data}\"";
            }

            var fields = Fields;
            var all = fields.TryGetValue("Everywhere", out var value) ? value : "";
            _ = fields.Remove("Everywhere");

            if (!string.IsNullOrEmpty(all) && fields.Count == 0)
            {
                return $"\"{all}\"";
            }

            var result = "";
            var first = true;
            if (!string.IsNullOrEmpty(all))
            {
                result = $"\"{all}\" anywhere";
                first = false;
            }

            foreach (var @field in fields)
            {
                if (!first)
                {
                    result += " and ";
                }
                result += $"\"{@field.Value}\" in {@field.Key.ToLower()}";
                first = false;
            }

            return result;
        }
    }

    public string GetField(string field)
    {
        return Fields.TryGetValue(field, out var value) ? value : "";
    }

    private Dictionary<string, string> Fields
    {
        get
        {
            var search = Keywords;
            var matches = _regex.Matches(search);
            var result = new Dictionary<string, string>();
            foreach (Match match in matches)
            {
                result[match.Groups["field"].Value] = Unescape(match.Groups["search"].Value);
            }
            // Only field values are escaped (FromParts), so the rest is taken as written
            var all = _regex.Replace(search, "").Trim();
            if (!string.IsNullOrEmpty(all))
            {
                result["Everywhere"] = all;
            }
            return result;
        }
    }

    // A field's value runs to the first unescaped ")"
    private static readonly Regex _regex = new(
        @"(?<field>Artist|Title|Albums):\((?<search>(?:\\.|[^\\)])*)\)", RegexOptions.Compiled);

    private static readonly Regex _escaped = new(@"\\(.)", RegexOptions.Compiled);
    private static readonly Regex _grouping = new(@"[\\()]", RegexOptions.Compiled);
    private static readonly Regex _luceneSpecial = new(@"[+\-&|!(){}\[\]^""~*?:\\/]", RegexOptions.Compiled);
    private static readonly Regex _operatorWords = new(@"\b(?:AND|OR|NOT)\b", RegexOptions.Compiled);
}
