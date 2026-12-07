using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Dsl;

/// <summary>Raised for invalid DSL expressions, templates or steps.</summary>
public sealed class DslException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Lexically scoped variables for expression evaluation.</summary>
public sealed class Scope
{
    private readonly Dictionary<string, JsonNode?> _variables = new(StringComparer.Ordinal);

    public Scope(Scope? parent = null) => Parent = parent;

    public Scope? Parent { get; }

    public Scope Set(string name, JsonNode? value)
    {
        _variables[name] = value;
        return this;
    }

    public bool TryGet(string name, out JsonNode? value)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            if (scope._variables.TryGetValue(name, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }

    public JsonNode? Get(string name) => TryGet(name, out var value) ? value : null;

    /// <summary>Updates the nearest scope that defines <paramref name="name"/> (defines it here when none does).</summary>
    public Scope Assign(string name, JsonNode? value)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            if (scope._variables.ContainsKey(name))
            {
                scope._variables[name] = value;
                return this;
            }
        }

        return Set(name, value);
    }

    public Scope Child() => new(this);
}

/// <summary>Everything an expression can see: variables, implicit root (<c>$it</c>), functions, host services.</summary>
public sealed class EvalContext
{
    public required Scope Scope { get; init; }

    /// <summary>Implicit root for unqualified property paths (the item in <c>$filter</c>).</summary>
    public JsonNode? It { get; init; }

    public required FunctionRegistry Functions { get; init; }

    /// <summary>Host services (store access, clock, ids). Null in pure contexts.</summary>
    public IExpressionHost? Host { get; init; }

    public EvalContext With(Scope scope, JsonNode? it = null) => new() { Scope = scope, It = it ?? It, Functions = Functions, Host = Host };
}

/// <summary>Engine services exposed to expression functions.</summary>
public interface IExpressionHost
{
    DateTimeOffset Now { get; }

    /// <summary>The operation being evaluated (engine, caller, service) — for module-provided functions.</summary>
    OperationContext Operation { get; }

    string NewId(string kind);

    /// <summary>Entities of the collection addressed by an API path, e.g. <c>/users/{id}/messages</c>.</summary>
    IReadOnlyList<JsonObject> Query(string apiPath, Scope scope);

    /// <summary>Single entity addressed by an API path, or null.</summary>
    JsonObject? Get(string apiPath, Scope scope);
}

/// <summary>
/// The DSL expression language — a superset of the OData <c>$filter</c> syntax so the same parser serves
/// both query options and business rules.
/// <list type="bullet">
/// <item>operators: <c>eq ne gt ge lt le</c>, <c>and or not</c>, <c>add sub mul div mod</c>, parentheses</item>
/// <item>literals: <c>'text'</c> (<c>''</c> escapes), numbers, <c>true false null</c>, unquoted ISO dates</item>
/// <item>paths: <c>item.body.content</c> or <c>from/emailAddress/address</c> — first segment may be a variable</item>
/// <item>calls: <c>concat(a, b)</c>, <c>now()</c>, <c>lookup('/users', 'mail', x)</c> (see <see cref="FunctionRegistry"/>)</item>
/// <item>lambdas: <c>toRecipients/any(r: r/emailAddress/address eq 'x')</c>, <c>all</c></item>
/// </list>
/// String comparisons are case-insensitive, like Microsoft Graph.
/// </summary>
public sealed class Expr
{
    private readonly Node _root;

    private Expr(string text, Node root, IReadOnlySet<string> functionNames, IReadOnlySet<string> rootMembers, IReadOnlyList<string> lambdaSources)
    {
        Text = text;
        _root = root;
        FunctionNames = functionNames;
        RootMembers = rootMembers;
        LambdaSources = lambdaSources;
    }

    /// <summary>Literal expression strings passed to <c>filter</c>/<c>mapitems</c> (validated at load time).</summary>
    public IReadOnlyList<string> LambdaSources { get; }

    public string Text { get; }

    /// <summary>Names of all functions called by the expression (lower case), for load-time validation.</summary>
    public IReadOnlySet<string> FunctionNames { get; }

    /// <summary>
    /// First segments of the member paths the expression reads from its implicit root or variables (lambda range
    /// variables excluded): for an OData <c>$filter</c>, the properties of the filtered entity it refers to.
    /// </summary>
    public IReadOnlySet<string> RootMembers { get; }

    public static Expr Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            var parser = new Parser(Lexer.Tokenize(text));
            var root = parser.ParseExpression();
            parser.ExpectEnd();
            return new Expr(text, root, parser.FunctionNames, parser.RootMembers, parser.LambdaSources);
        }
        catch (FormatException ex)
        {
            throw new DslException($"Invalid expression '{text}': {ex.Message}", ex);
        }
    }

    public static bool TryParse(string text, [NotNullWhen(true)] out Expr? expr, [NotNullWhen(false)] out string? error)
    {
        try
        {
            expr = Parse(text);
            error = null;
            return true;
        }
        catch (DslException ex)
        {
            expr = null;
            error = ex.InnerException?.Message ?? ex.Message;
            return false;
        }
    }

    public JsonNode? Evaluate(EvalContext context) => _root.Evaluate(context);

    /// <summary>Strict boolean (OData <c>$filter</c> semantics: only <c>true</c> matches).</summary>
    public bool IsTrue(EvalContext context) => GraphJson.AsBool(Evaluate(context)) == true;

    public override string ToString() => Text;

    // ------------------------------------------------------------------ AST

    private abstract class Node
    {
        public abstract JsonNode? Evaluate(EvalContext context);
    }

    private sealed class LiteralNode(JsonNode? value) : Node
    {
        public JsonNode? Value => value;

        public override JsonNode? Evaluate(EvalContext context) => value?.DeepClone();
    }

    private sealed class PathNode(string[] path) : Node
    {
        public override JsonNode? Evaluate(EvalContext context) => Resolve(context, path);

        public static JsonNode? Resolve(EvalContext context, string[] path)
        {
            if (context.Scope.TryGet(path[0], out var variable))
            {
                return ODataValues.Resolve(variable, path, start: 1);
            }

            return ODataValues.Resolve(context.It, path);
        }
    }

    /// <summary>Postfix member access on any expression: <c>lookup(...).id</c>, <c>(a).b/c</c>.</summary>
    private sealed class MemberNode(Node target, string[] path) : Node
    {
        public override JsonNode? Evaluate(EvalContext context) => ODataValues.Resolve(target.Evaluate(context), path);
    }

    private sealed class NotNode(Node operand) : Node
    {
        public override JsonNode? Evaluate(EvalContext context) => !GraphJson.IsTruthy(operand.Evaluate(context));
    }

    private sealed class LogicalNode(bool isAnd, Node left, Node right) : Node
    {
        public override JsonNode? Evaluate(EvalContext context) => isAnd
            ? GraphJson.IsTruthy(left.Evaluate(context)) && GraphJson.IsTruthy(right.Evaluate(context))
            : GraphJson.IsTruthy(left.Evaluate(context)) || GraphJson.IsTruthy(right.Evaluate(context));
    }

    private sealed class ArithmeticNode(string op, Node left, Node right) : Node
    {
        public override JsonNode? Evaluate(EvalContext context)
        {
            var l = left.Evaluate(context);
            var r = right.Evaluate(context);
            if (op == "add" && (GraphJson.AsString(l) is not null || GraphJson.AsString(r) is not null))
            {
                return GraphJson.ToText(l) + GraphJson.ToText(r);
            }

            var a = GraphJson.AsNumber(l) ?? 0;
            var b = GraphJson.AsNumber(r) ?? 0;
            return op switch
            {
                "add" => a + b,
                "sub" => a - b,
                "mul" => a * b,
                "div" => b == 0 ? null : a / b,
                _ => b == 0 ? null : a % b,
            };
        }
    }

    private sealed class ComparisonNode(string op, Node left, Node right) : Node
    {
        public override JsonNode? Evaluate(EvalContext context)
        {
            var l = ODataValues.ToScalar(left.Evaluate(context));
            var r = ODataValues.ToScalar(right.Evaluate(context));
            if (l is null || r is null)
            {
                var bothNull = l is null && r is null;
                return op switch
                {
                    "eq" => bothNull,
                    "ne" => !bothNull,
                    _ => false,
                };
            }

            if (l is JsonNode ln && r is JsonNode rn)
            {
                var equal = JsonNode.DeepEquals(ln, rn);
                return op switch
                {
                    "eq" => equal,
                    "ne" => !equal,
                    _ => false,
                };
            }

            if (ODataValues.Compare(l, r) is not { } c)
            {
                return op == "ne";
            }

            return op switch
            {
                "eq" => c == 0,
                "ne" => c != 0,
                "gt" => c > 0,
                "ge" => c >= 0,
                "lt" => c < 0,
                _ => c <= 0,
            };
        }
    }

    private sealed class CallNode(string name, Node[] arguments) : Node
    {
        public override JsonNode? Evaluate(EvalContext context)
        {
            var values = new JsonNode?[arguments.Length];
            for (var i = 0; i < arguments.Length; i++)
            {
                values[i] = arguments[i].Evaluate(context);
            }

            return context.Functions.Invoke(name, context, values);
        }
    }

    private sealed class LambdaNode(string[] collectionPath, bool isAll, string? variable, Node? body) : Node
    {
        public override JsonNode? Evaluate(EvalContext context)
        {
            if (PathNode.Resolve(context, collectionPath) is not JsonArray items)
            {
                return false;
            }

            if (variable is null || body is null)
            {
                return isAll || items.Count > 0;
            }

            bool Matches(JsonNode? item) =>
                GraphJson.IsTruthy(body.Evaluate(context.With(context.Scope.Child().Set(variable, item))));

            return isAll ? items.All(Matches) : items.Any(Matches);
        }
    }

    // ------------------------------------------------------------------ lexer

    private enum TokenKind
    {
        Identifier,
        Literal,
        OpenParen,
        CloseParen,
        Comma,
        Colon,
        Member,
        End,
    }

    private readonly record struct Token(TokenKind Kind, string Text, JsonNode? Value, int Position);

    private static class Lexer
    {
        public static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                switch (c)
                {
                    case '(':
                        tokens.Add(new Token(TokenKind.OpenParen, "(", null, i++));
                        continue;
                    case ')':
                        tokens.Add(new Token(TokenKind.CloseParen, ")", null, i++));
                        continue;
                    case ',':
                        tokens.Add(new Token(TokenKind.Comma, ",", null, i++));
                        continue;
                    case ':':
                        tokens.Add(new Token(TokenKind.Colon, ":", null, i++));
                        continue;
                    case '\'':
                        tokens.Add(ReadString(text, ref i));
                        continue;
                    case '.' when tokens.Count > 0 && tokens[^1].Kind == TokenKind.CloseParen:
                        var memberStart = ++i;
                        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '/' or '.' or '@' or '$'))
                        {
                            i++;
                        }

                        if (i == memberStart)
                        {
                            throw new FormatException($"member name expected after '.' at position {memberStart}");
                        }

                        tokens.Add(new Token(TokenKind.Member, text[memberStart..i], null, memberStart - 1));
                        continue;
                }

                // OData Edm.Guid literal, unquoted (Dataverse: `_parentbotid_value eq 88b9908a-dc27-...`): a lower-case
                // string. Checked before numbers and identifiers, since a GUID may start with a digit or a letter.
                if (GuidLength(text, i) is > 0 and var guidLength)
                {
                    var raw = text.Substring(i, guidLength);
                    tokens.Add(new Token(TokenKind.Literal, raw, JsonValue.Create(raw.ToLowerInvariant()), i));
                    i += guidLength;
                    continue;
                }

                if (char.IsAsciiDigit(c) || (c == '-' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
                {
                    tokens.Add(ReadNumberOrDate(text, ref i));
                    continue;
                }

                if (char.IsLetter(c) || c is '_' or '@' or '$')
                {
                    var start = i;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '/' or '.' or '@' or '$'))
                    {
                        i++;
                    }

                    tokens.Add(new Token(TokenKind.Identifier, text[start..i], null, start));
                    continue;
                }

                throw new FormatException($"unexpected character '{c}' at position {i}");
            }

            tokens.Add(new Token(TokenKind.End, string.Empty, null, text.Length));
            return tokens;
        }

        /// <summary>36 when a GUID (8-4-4-4-12 hex) starts at <paramref name="i"/> and is not part of a longer word.</summary>
        private static int GuidLength(string text, int i)
        {
            const int length = 36;
            if (i + length > text.Length || (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '.' or '/')))
            {
                return 0;
            }

            for (var k = 0; k < length; k++)
            {
                var ch = text[i + k];
                var ok = k is 8 or 13 or 18 or 23 ? ch == '-' : char.IsAsciiHexDigit(ch);
                if (!ok)
                {
                    return 0;
                }
            }

            var end = i + length;
            return end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-' or '.') ? 0 : length;
        }

        private static Token ReadString(string text, ref int i)
        {
            var start = i++;
            var buffer = new StringBuilder();
            while (i < text.Length)
            {
                if (text[i] == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        buffer.Append('\'');
                        i += 2;
                        continue;
                    }

                    i++;
                    return new Token(TokenKind.Literal, text[start..i], JsonValue.Create(buffer.ToString()), start);
                }

                buffer.Append(text[i++]);
            }

            throw new FormatException($"unterminated string literal at position {start}");
        }

        private static Token ReadNumberOrDate(string text, ref int i)
        {
            var start = i;
            i++;
            while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '.' or ':' or '-' or '+'))
            {
                i++;
            }

            var raw = text[start..i];
            if (!raw.Contains('T', StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                return new Token(TokenKind.Literal, raw, JsonValue.Create(number), start);
            }

            if (ODataValues.TryParseDate(raw, out var date))
            {
                var iso = date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
                return new Token(TokenKind.Literal, raw, JsonValue.Create(iso), start);
            }

            throw new FormatException($"invalid literal '{raw}' at position {start}");
        }
    }

    // ------------------------------------------------------------------ parser

    private sealed class Parser(List<Token> tokens)
    {
        private static readonly HashSet<string> Comparisons = new(StringComparer.OrdinalIgnoreCase) { "eq", "ne", "gt", "ge", "lt", "le" };
        private static readonly HashSet<string> Additive = new(StringComparer.OrdinalIgnoreCase) { "add", "sub" };
        private static readonly HashSet<string> Multiplicative = new(StringComparer.OrdinalIgnoreCase) { "mul", "div", "mod" };
        private readonly HashSet<string> _functionNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> _rootMembers = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _rangeVariables = [];
        private readonly List<string> _lambdaSources = [];
        private int _position;

        private Token Current => tokens[_position];

        public IReadOnlySet<string> FunctionNames => _functionNames;

        public IReadOnlySet<string> RootMembers => _rootMembers;

        public IReadOnlyList<string> LambdaSources => _lambdaSources;

        private string[] RootPath(string[] path)
        {
            if (!_rangeVariables.Contains(path[0], StringComparer.Ordinal))
            {
                _rootMembers.Add(path[0]);
            }

            return path;
        }

        public Node ParseExpression() => ParseOr();

        public void ExpectEnd()
        {
            if (Current.Kind != TokenKind.End)
            {
                throw new FormatException($"unexpected token '{Current.Text}' at position {Current.Position}");
            }
        }

        private Node ParseOr()
        {
            var left = ParseAnd();
            while (IsKeyword("or"))
            {
                _position++;
                left = new LogicalNode(isAnd: false, left, ParseAnd());
            }

            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseNot();
            while (IsKeyword("and"))
            {
                _position++;
                left = new LogicalNode(isAnd: true, left, ParseNot());
            }

            return left;
        }

        private Node ParseNot()
        {
            if (IsKeyword("not"))
            {
                _position++;
                return new NotNode(ParseNot());
            }

            var left = ParseAdditive();
            if (Current.Kind == TokenKind.Identifier && Comparisons.Contains(Current.Text))
            {
                var op = Current.Text.ToLowerInvariant();
                _position++;
                return new ComparisonNode(op, left, ParseAdditive());
            }

            return left;
        }

        private Node ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (Current.Kind == TokenKind.Identifier && Additive.Contains(Current.Text))
            {
                var op = Current.Text.ToLowerInvariant();
                _position++;
                left = new ArithmeticNode(op, left, ParseMultiplicative());
            }

            return left;
        }

        private Node ParseMultiplicative()
        {
            var left = ParsePrimary();
            while (Current.Kind == TokenKind.Identifier && Multiplicative.Contains(Current.Text))
            {
                var op = Current.Text.ToLowerInvariant();
                _position++;
                left = new ArithmeticNode(op, left, ParsePrimary());
            }

            return left;
        }

        private Node ParsePrimary()
        {
            var token = Current;
            switch (token.Kind)
            {
                case TokenKind.OpenParen:
                    _position++;
                    var inner = ParseOr();
                    Expect(TokenKind.CloseParen);
                    return ParsePostfix(inner);
                case TokenKind.Literal:
                    _position++;
                    return new LiteralNode(token.Value);
                case TokenKind.Identifier:
                    _position++;
                    return ParsePostfix(ParseIdentifier(token));
                default:
                    throw new FormatException($"unexpected token '{token.Text}' at position {token.Position}");
            }
        }

        private Node ParsePostfix(Node node)
        {
            while (Current.Kind == TokenKind.Member)
            {
                node = new MemberNode(node, SplitPath(Current));
                _position++;
            }

            return node;
        }

        private Node ParseIdentifier(Token token)
        {
            switch (token.Text.ToLowerInvariant())
            {
                case "true":
                    return new LiteralNode(JsonValue.Create(true));
                case "false":
                    return new LiteralNode(JsonValue.Create(false));
                case "null":
                    return new LiteralNode(null);
            }

            if (Current.Kind != TokenKind.OpenParen)
            {
                return new PathNode(RootPath(SplitPath(token)));
            }

            var path = SplitPath(token);
            var last = path[^1];
            var isAny = string.Equals(last, "any", StringComparison.OrdinalIgnoreCase);
            if (path.Length > 1 && (isAny || string.Equals(last, "all", StringComparison.OrdinalIgnoreCase)))
            {
                _position++;
                var collection = RootPath(path[..^1]);
                if (Current.Kind == TokenKind.CloseParen)
                {
                    _position++;
                    return new LambdaNode(collection, isAll: !isAny, variable: null, body: null);
                }

                var variable = Expect(TokenKind.Identifier).Text;
                Expect(TokenKind.Colon);
                _rangeVariables.Add(variable);
                var body = ParseOr();
                _rangeVariables.RemoveAt(_rangeVariables.Count - 1);
                Expect(TokenKind.CloseParen);
                return new LambdaNode(collection, isAll: !isAny, variable, body);
            }

            if (path.Length != 1)
            {
                throw new FormatException($"'{token.Text}' is not a function name (position {token.Position})");
            }

            _position++;
            var arguments = new List<Node>();
            if (Current.Kind != TokenKind.CloseParen)
            {
                arguments.Add(ParseOr());
                while (Current.Kind == TokenKind.Comma)
                {
                    _position++;
                    arguments.Add(ParseOr());
                }
            }

            Expect(TokenKind.CloseParen);
            var name = token.Text.ToLowerInvariant();
            _functionNames.Add(name);

            // filter(items, 'expr') / mapitems(items, 'expr'): the literal expression string is itself DSL, parsed at
            // run time; recorded so load-time validation can check it too.
            if (name is "filter" or "mapitems" && arguments.Count >= 2 && arguments[1] is LiteralNode { Value: JsonValue literal } &&
                literal.GetValueKind() == JsonValueKind.String)
            {
                _lambdaSources.Add(literal.GetValue<string>());
            }

            return new CallNode(name, [.. arguments]);
        }

        private static string[] SplitPath(Token token)
        {
            var path = GraphJson.SplitPath(token.Text);
            if (path.Length == 0)
            {
                throw new FormatException($"invalid property path '{token.Text}' at position {token.Position}");
            }

            return path;
        }

        private Token Expect(TokenKind kind)
        {
            var token = Current;
            if (token.Kind != kind)
            {
                throw new FormatException($"expected {kind} but found '{token.Text}' at position {token.Position}");
            }

            _position++;
            return token;
        }

        private bool IsKeyword(string keyword) =>
            Current.Kind == TokenKind.Identifier && string.Equals(Current.Text, keyword, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Strict-boolean OData <c>$filter</c> wrapper over <see cref="Expr"/>.</summary>
public sealed class ODataFilter
{
    private readonly Expr _expr;

    private ODataFilter(Expr expr) => _expr = expr;

    public string Text => _expr.Text;

    public static bool TryParse(string text, [NotNullWhen(true)] out ODataFilter? filter, [NotNullWhen(false)] out string? error)
    {
        if (Expr.TryParse(text, out var expr, out var parseError))
        {
            filter = new ODataFilter(expr);
            error = null;
            return true;
        }

        filter = null;
        error = $"Invalid filter clause: {parseError}";
        return false;
    }

    public bool Evaluate(JsonObject item, FunctionRegistry functions) =>
        _expr.IsTrue(new EvalContext { Scope = new Scope(), It = item, Functions = functions });

    /// <summary>Properties of the filtered entity the clause refers to (first path segments).</summary>
    public IReadOnlySet<string> RootMembers => _expr.RootMembers;
}

internal static class JsonValueKindExtensions
{
    public static bool IsScalar(this JsonValueKind kind) =>
        kind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;
}
