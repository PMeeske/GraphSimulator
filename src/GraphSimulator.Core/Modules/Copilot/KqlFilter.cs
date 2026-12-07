using System.Globalization;
using System.Text;
using GraphSimulator.Core.Dsl;

namespace GraphSimulator.Core.Modules.Copilot;

/// <summary>
/// KQL subset used by the Copilot Retrieval API <c>filterExpression</c>:
/// <c>Author:"Megan Bowen" AND (FileExtension:docx OR FileExtension:pptx) NOT Path:"https://contoso.sharepoint.com/sites/HR*"</c>,
/// <c>LastModifiedTime&gt;=2026-01-01</c>. Operators <c>:</c> (contains, or prefix with trailing <c>*</c>), <c>=</c>, <c>&lt;&gt;</c>,
/// <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>; <c>AND</c>/<c>OR</c>/<c>NOT</c>/<c>-</c>, implicit AND, parentheses.
/// Bare terms match the item's full text.
/// </summary>
public sealed class KqlFilter
{
    private readonly Node _root;

    private KqlFilter(Node root) => _root = root;

    /// <param name="property">Resolves a KQL property (or <c>null</c> for free text) to the item's value, or null.</param>
    public bool Matches(Func<string?, string?> property) => _root.Eval(property);

    public static KqlFilter Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(Tokenize(text));
        var root = parser.ParseOr();
        if (!parser.AtEnd)
        {
            throw new DslException($"Unexpected '{parser.Current}' in KQL filter '{text}'.");
        }

        return new KqlFilter(root);
    }

    private abstract record Node
    {
        public abstract bool Eval(Func<string?, string?> property);
    }

    private sealed record And(Node Left, Node Right) : Node
    {
        public override bool Eval(Func<string?, string?> property) => Left.Eval(property) && Right.Eval(property);
    }

    private sealed record Or(Node Left, Node Right) : Node
    {
        public override bool Eval(Func<string?, string?> property) => Left.Eval(property) || Right.Eval(property);
    }

    private sealed record Not(Node Operand) : Node
    {
        public override bool Eval(Func<string?, string?> property) => !Operand.Eval(property);
    }

    private sealed record Restriction(string? Property, string Op, string Value) : Node
    {
        public override bool Eval(Func<string?, string?> property)
        {
            var actual = property(Property);
            if (actual is null)
            {
                return Op == "<>";
            }

            switch (Op)
            {
                case ":":
                    return Value.EndsWith('*')
                        ? actual.StartsWith(Value[..^1], StringComparison.OrdinalIgnoreCase) ||
                          actual.Split(' ', '/', '-', '_', '.').Any(w => w.StartsWith(Value[..^1], StringComparison.OrdinalIgnoreCase))
                        : actual.Contains(Value, StringComparison.OrdinalIgnoreCase);
                case "=":
                    return actual.Equals(Value, StringComparison.OrdinalIgnoreCase);
                case "<>":
                    return !actual.Equals(Value, StringComparison.OrdinalIgnoreCase);
            }

            var comparison = Compare(actual, Value);
            return Op switch
            {
                ">" => comparison > 0,
                ">=" => comparison >= 0,
                "<" => comparison < 0,
                _ => comparison <= 0,
            };
        }

        private static int Compare(string a, string b)
        {
            if (DateTimeOffset.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var da) &&
                DateTimeOffset.TryParse(b, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var db))
            {
                return da.CompareTo(db);
            }

            if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var na) &&
                double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var nb))
            {
                return na.CompareTo(nb);
            }

            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '(' or ')')
            {
                tokens.Add(c.ToString());
                i++;
            }
            else if (c == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0)
                {
                    throw new DslException($"Unterminated quote in KQL filter '{text}'.");
                }

                tokens.Add(text[i..(end + 1)]);
                i = end + 1;
            }
            else if (c is ':' or '=' or '<' or '>')
            {
                var op = i + 1 < text.Length && (text[i + 1] == '=' || (c == '<' && text[i + 1] == '>')) ? text.Substring(i, 2) : c.ToString();
                tokens.Add(op);
                i += op.Length;
            }
            else
            {
                var builder = new StringBuilder();
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')' or ':' or '=' or '<' or '>' or '"'))
                {
                    builder.Append(text[i++]);
                }

                tokens.Add(builder.ToString());
            }
        }

        return tokens;
    }

    private sealed class Parser(List<string> tokens)
    {
        private static readonly HashSet<string> Operators = [":", "=", "<>", ">", ">=", "<", "<="];
        private int _position;

        public bool AtEnd => _position >= tokens.Count;

        public string Current => AtEnd ? "<end>" : tokens[_position];

        public Node ParseOr()
        {
            var left = ParseAnd();
            while (!AtEnd && Current.Equals("OR", StringComparison.Ordinal))
            {
                _position++;
                left = new Or(left, ParseAnd());
            }

            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseNot();
            while (!AtEnd && Current is not ")" && !Current.Equals("OR", StringComparison.Ordinal))
            {
                if (Current.Equals("AND", StringComparison.Ordinal))
                {
                    _position++;
                }

                left = new And(left, ParseNot());
            }

            return left;
        }

        private Node ParseNot()
        {
            if (!AtEnd && Current.Equals("NOT", StringComparison.Ordinal))
            {
                _position++;
                return new Not(ParseNot());
            }

            if (!AtEnd && Current.StartsWith('-') && Current.Length > 1)
            {
                tokens[_position] = Current[1..];
                return new Not(ParsePrimary());
            }

            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            if (AtEnd)
            {
                throw new DslException("Unexpected end of KQL filter.");
            }

            if (Current == "(")
            {
                _position++;
                var inner = ParseOr();
                if (Current != ")")
                {
                    throw new DslException("Missing ')' in KQL filter.");
                }

                _position++;
                return inner;
            }

            var word = tokens[_position++];
            if (!AtEnd && Operators.Contains(Current))
            {
                var op = tokens[_position++];
                if (AtEnd)
                {
                    throw new DslException($"Missing value after '{word}{op}' in KQL filter.");
                }

                return new Restriction(word, op, Unquote(tokens[_position++]));
            }

            return new Restriction(null, ":", Unquote(word));
        }

        private static string Unquote(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
    }
}
