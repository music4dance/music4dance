using System.Text;

namespace m4dModels;

/// <summary>
/// Reads the text of a search tree:
/// <code>
/// group     = ("all" | "any" | "none") "(" [ node *( "," node ) ] ")"
/// node      = group | condition
/// condition = [ "!" ] kind *( "." option ) ":" value *( ";" value )
/// </code>
/// A backslash escapes <c>\ , ; ( )</c> in a value. Strict, so that nothing in a search is ever
/// ignored, and total: any string gives a tree or a <see cref="QueryFormatException"/>.
/// </summary>
internal sealed class QueryParser
{
    private const string Escaped = @"\,;()";

    private readonly string _text;
    private int _position;
    private int _conditions;

    private QueryParser(string text)
    {
        _text = text ?? string.Empty;
    }

    public static QueryGroup Parse(string text)
    {
        var parser = new QueryParser(text);
        var root = parser.ReadNode(1) as QueryGroup ?? throw parser.Error("Expected a group");
        return parser._position == parser._text.Length ? root : throw parser.Error("Unexpected text");
    }

    public static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            _ = Escaped.Contains(c) ? sb.Append('\\').Append(c) : sb.Append(c);
        }

        return sb.ToString();
    }

    // Past the end reads as a character no search needs: nothing accepts it
    private char Current => _position < _text.Length ? _text[_position] : '\0';

    private bool AtEnd => _position >= _text.Length;

    private QueryFormatException Error(string message) => new($"{message} at {_position}");

    private bool Accept(char c)
    {
        if (AtEnd || Current != c)
        {
            return false;
        }

        _position += 1;
        return true;
    }

    private string ReadWord()
    {
        var start = _position;
        while (char.IsAsciiLetter(Current))
        {
            _position += 1;
        }

        return _text[start.._position].ToLowerInvariant();
    }

    private QueryNode ReadNode(int depth)
    {
        var negated = Accept('!');
        var word = ReadWord();
        return !negated && Accept('(') ? ReadGroup(word, depth) : ReadCondition(word, negated);
    }

    private QueryGroup ReadGroup(string word, int depth)
    {
        var mode = word switch
        {
            "all" => GroupMode.All,
            "any" => GroupMode.Any,
            "none" => GroupMode.None,
            _ => throw Error("Unknown group"),
        };

        if (depth > QueryNode.MaxDepth)
        {
            throw Error("Too many levels of groups");
        }

        var children = new List<QueryNode>();
        if (Accept(')'))
        {
            return new QueryGroup(mode, children);
        }

        do
        {
            children.Add(ReadNode(depth + 1));
        } while (Accept(','));

        return Accept(')') ? new QueryGroup(mode, children) : throw Error("Expected , or )");
    }

    private QueryCondition ReadCondition(string word, bool negated)
    {
        var kind = ConditionKind.Find(word) ?? throw Error("Unknown condition");

        _conditions += 1;
        if (_conditions > QueryNode.MaxConditions)
        {
            throw Error("Too many conditions");
        }

        var options = new List<string>();
        while (Accept('.'))
        {
            options.Add(ReadWord());
        }

        if (!Accept(':'))
        {
            throw Error("Expected :");
        }

        var values = new List<string>();
        do
        {
            values.Add(ReadValue());
        } while (Accept(';'));

        QueryCondition condition;
        try
        {
            condition = new QueryCondition(kind, options, values) { Negated = negated };
        }
        catch (QueryFormatException e)
        {
            throw Error(e.Message);
        }

        // Once each and in order, so a condition has one spelling
        return condition.Options.SequenceEqual(options) ? condition : throw Error("Options out of order");
    }

    private string ReadValue()
    {
        var sb = new StringBuilder();
        while (!AtEnd && Current is not (',' or ';' or ')'))
        {
            if (Current == '(')
            {
                throw Error("Unexpected (");
            }

            if (Current == '\\')
            {
                _position += 1;
                if (AtEnd)
                {
                    break;
                }
            }

            _ = sb.Append(Current);
            _position += 1;
        }

        // A value is always followed by something, if only the group's )
        return AtEnd ? throw Error("Unexpected end") : sb.ToString();
    }
}
