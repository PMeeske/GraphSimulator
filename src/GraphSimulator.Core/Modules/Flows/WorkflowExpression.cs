using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Flows;

/// <summary>An expression that does not parse, calls an unknown function or cannot be evaluated (InvalidTemplate).</summary>
public sealed class WorkflowExpressionException : Exception
{
    public WorkflowExpressionException()
    {
    }

    public WorkflowExpressionException(string message)
        : base(message)
    {
    }

    public WorkflowExpressionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What an expression can read from the flow run it belongs to.</summary>
public interface IWorkflowScope
{
    DateTimeOffset Now { get; }

    JsonNode? TriggerOutputs { get; }

    JsonNode? CurrentItem { get; }

    bool TryGetVariable(string name, out JsonNode? value);

    JsonNode? ActionOutputs(string name);

    JsonNode? Parameter(string name);

    Guid NewGuid();
}

/// <summary>
/// Workflow Definition Language expressions of Azure Logic Apps / Power Automate cloud flows
/// (learn.microsoft.com/azure/logic-apps/workflow-definition-language-functions-reference): <c>@expr</c> as a whole
/// value, <c>@{expr}</c> inside a string, <c>@@</c> for a literal at-sign; function calls, single-quoted strings
/// (<c>''</c> is a quote), numbers, <c>true/false/null</c>, <c>.name</c>, <c>['name']</c>, <c>[0]</c> and their
/// null-safe <c>?</c> forms. Only the functions listed in <see cref="FunctionNames"/> exist; anything else is an
/// invalid template, as on the service.
/// </summary>
public static class WorkflowExpression
{
    private static readonly Dictionary<string, Func<IWorkflowScope, JsonNode?[], JsonNode?>> Functions = BuildFunctions();

    public static IReadOnlyCollection<string> FunctionNames => Functions.Keys;

    /// <summary>Parses one expression (without the leading <c>@</c>); unknown functions are errors too.</summary>
    public static WorkflowNode Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new Parser(text).ParseAll();
    }

    /// <summary>Every expression inside a JSON template (action inputs, a loop condition), in document order.</summary>
    public static IEnumerable<string> ExpressionsIn(JsonNode? template) => template switch
    {
        JsonObject obj => obj.SelectMany(p => ExpressionsIn(p.Value)),
        JsonArray array => array.SelectMany(ExpressionsIn),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => Segments(value.GetValue<string>()).Where(s => s.IsExpression).Select(s => s.Text),
        _ => [],
    };

    /// <summary>Evaluates every expression of a JSON template; a string that is one <c>@expr</c> keeps the result's type.</summary>
    public static JsonNode? Render(JsonNode? template, IWorkflowScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        switch (template)
        {
            case JsonObject obj:
                var rendered = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    rendered[key] = Render(value, scope);
                }

                return rendered;
            case JsonArray array:
                return new JsonArray([.. array.Select(item => Render(item, scope))]);
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return RenderString(value.GetValue<string>(), scope);
            default:
                return template?.DeepClone();
        }
    }

    public static JsonNode? Evaluate(WorkflowNode node, IWorkflowScope scope)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(scope);
        switch (node)
        {
            case WorkflowLiteral literal:
                return literal.Value?.DeepClone();
            case WorkflowCall call:
                var arguments = new JsonNode?[call.Arguments.Count];
                for (var i = 0; i < arguments.Length; i++)
                {
                    arguments[i] = Evaluate(call.Arguments[i], scope);
                }

                return Functions[call.Name](scope, arguments);
            case WorkflowAccess access:
                return Select(Evaluate(access.Target, scope), Evaluate(access.Key, scope), access.Safe, access.Source);
            default:
                throw new WorkflowExpressionException("Unsupported expression node.");
        }
    }

    /// <summary>Text of a value as <c>string()</c> and string interpolation produce it.</summary>
    public static string Text(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>() ? "True" : "False",
        JsonValue v => v.ToJsonString(),
        _ => GraphJson.Serialize(value),
    };

    private static JsonNode? RenderString(string text, IWorkflowScope scope)
    {
        var segments = Segments(text).ToList();
        if (segments.Count == 1 && segments[0] is { IsExpression: true, Whole: true })
        {
            return Evaluate(Parse(segments[0].Text), scope);
        }

        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            builder.Append(segment.IsExpression ? Text(Evaluate(Parse(segment.Text), scope)) : segment.Text);
        }

        return JsonValue.Create(builder.ToString());
    }

    // "@expr" (whole value), "text @{expr} text" (interpolation), "@@" (a literal at-sign).
    private static IEnumerable<(string Text, bool IsExpression, bool Whole)> Segments(string text)
    {
        if (text.Length > 1 && text[0] == '@' && text[1] != '@' && text[1] != '{')
        {
            yield return (text[1..], true, true);
            yield break;
        }

        var literal = new StringBuilder();
        var index = 0;
        while (index < text.Length)
        {
            if (text[index] == '@' && index + 1 < text.Length && text[index + 1] == '@')
            {
                literal.Append('@');
                index += 2;
            }
            else if (text[index] == '@' && index + 1 < text.Length && text[index + 1] == '{')
            {
                if (literal.Length > 0)
                {
                    yield return (literal.ToString(), false, false);
                    literal.Clear();
                }

                var end = ExpressionEnd(text, index + 2);
                yield return (text[(index + 2)..end], true, false);
                index = Math.Min(text.Length, end + 1);
            }
            else
            {
                literal.Append(text[index++]);
            }
        }

        if (literal.Length > 0)
        {
            yield return (literal.ToString(), false, false);
        }
    }

    // The closing brace of "@{": the first one outside a single-quoted string ('' is a quote inside a string).
    private static int ExpressionEnd(string text, int start)
    {
        var quoted = false;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\'')
            {
                quoted = !quoted;
            }
            else if (text[i] == '}' && !quoted)
            {
                return i;
            }
        }

        return text.Length;
    }

    private static JsonNode? Select(JsonNode? target, JsonNode? key, bool safe, string source)
    {
        if (target is null)
        {
            return safe
                ? null
                : throw new WorkflowExpressionException($"The template language expression '{source}' cannot be evaluated because property '{Text(key)}' cannot be selected from a null value.");
        }

        if (target is JsonArray array)
        {
            var position = GraphJson.AsNumber(key);
            if (position is null || position != Math.Floor(position.Value))
            {
                throw new WorkflowExpressionException($"The template language expression '{source}' cannot be evaluated because an array is indexed with '{Text(key)}', which is not an integer.");
            }

            var at = (int)position.Value;
            return at >= 0 && at < array.Count
                ? array[at]?.DeepClone()
                : safe ? null : throw new WorkflowExpressionException($"The template language expression '{source}' cannot be evaluated because array index '{at}' is outside bounds (0, {array.Count - 1}) of the array.");
        }

        if (target is not JsonObject obj)
        {
            throw new WorkflowExpressionException($"The template language expression '{source}' cannot be evaluated because property '{Text(key)}' cannot be selected. Property selection is not supported on values of type '{TypeName(target)}'.");
        }

        var name = Text(key);
        if (obj.TryGetPropertyIgnoreCase(name, out var direct, out _))
        {
            return direct?.DeepClone();
        }

        // Power Automate writes nested selections of a connector's output as one path: outputs('Get_file')?['body/Id'].
        if (name.Contains('/', StringComparison.Ordinal))
        {
            JsonNode? current = obj;
            foreach (var part in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current = current is JsonObject inner && inner.TryGetPropertyIgnoreCase(part, out var next, out _) ? next : null;
                if (current is null)
                {
                    break;
                }
            }

            if (current is not null || safe)
            {
                return current?.DeepClone();
            }
        }

        return safe
            ? null
            : throw new WorkflowExpressionException(
                $"The template language expression '{source}' cannot be evaluated because property '{name}' doesn't exist, available properties are '{string.Join(", ", obj.Select(p => p.Key))}'.");
    }

    private static string TypeName(JsonNode? value) => value switch
    {
        null => "Null",
        JsonObject => "Object",
        JsonArray => "Array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "String",
            JsonValueKind.Number => v.TryGetValue<long>(out _) ? "Integer" : "Float",
            JsonValueKind.True or JsonValueKind.False => "Boolean",
            _ => "Null",
        },
        _ => "Object",
    };

    private static Dictionary<string, Func<IWorkflowScope, JsonNode?[], JsonNode?>> BuildFunctions()
    {
        var f = new Dictionary<string, Func<IWorkflowScope, JsonNode?[], JsonNode?>>(StringComparer.OrdinalIgnoreCase);
        static JsonNode? Arg(JsonNode?[] a, int i) => i < a.Length ? a[i] : null;
        static string Str(JsonNode?[] a, int i) => Text(Arg(a, i));
        static double Num(JsonNode?[] a, int i, string function) =>
            GraphJson.AsNumber(Arg(a, i)) ?? throw new WorkflowExpressionException($"The template language function '{function}' expects numeric parameters, but '{Text(Arg(a, i))}' is of type '{TypeName(Arg(a, i))}'.");
        static JsonNode? Number(double value) => value == Math.Floor(value) && Math.Abs(value) < 9e15 ? JsonValue.Create((long)value) : JsonValue.Create(value);
        static bool Truth(JsonNode? value, string function) => value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.True => true,
            JsonValue v when v.GetValueKind() == JsonValueKind.False => false,
            JsonValue v when v.GetValueKind() == JsonValueKind.String && bool.TryParse(v.GetValue<string>(), out var parsed) => parsed,
            _ => throw new WorkflowExpressionException($"The template language function '{function}' expects its parameter to be of type Boolean, but the provided value is of type '{TypeName(value)}'."),
        };
        static bool IsEmpty(JsonNode? value) => value switch
        {
            null => true,
            JsonObject o => o.Count == 0,
            JsonArray array => array.Count == 0,
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length == 0,
            _ => false,
        };
        static bool Same(JsonNode? left, JsonNode? right) =>
            left is null || right is null
                ? left is null && right is null
                : GraphJson.AsNumber(left) is { } l && GraphJson.AsNumber(right) is { } r && left.GetValueKind() == JsonValueKind.Number && right.GetValueKind() == JsonValueKind.Number
                    ? l.Equals(r)
                    : JsonNode.DeepEquals(left, right);
        static int Compare(JsonNode?[] a, string function) =>
            Arg(a, 0)?.GetValueKind() == JsonValueKind.String && Arg(a, 1)?.GetValueKind() == JsonValueKind.String
                ? string.CompareOrdinal(Str(a, 0), Str(a, 1))
                : Num(a, 0, function).CompareTo(Num(a, 1, function));
        static JsonNode? Outputs(IWorkflowScope scope, JsonNode?[] a, string function) =>
            scope.ActionOutputs(Str(a, 0)) ?? throw new WorkflowExpressionException(
                $"The template language expression '{function}('{Str(a, 0)}')' cannot be evaluated because the action '{Str(a, 0)}' is not defined in the current scope or has not run.");

        f["guid"] = (scope, _) => JsonValue.Create(scope.NewGuid().ToString("D"));
        f["utcNow"] = (scope, a) => JsonValue.Create(scope.Now.UtcDateTime.ToString(a.Length > 0 ? Str(a, 0) : "o", CultureInfo.InvariantCulture));
        f["variables"] = (scope, a) => scope.TryGetVariable(Str(a, 0), out var value)
            ? value?.DeepClone()
            : throw new WorkflowExpressionException($"The template language expression 'variables('{Str(a, 0)}')' cannot be evaluated because the workflow variable '{Str(a, 0)}' is not initialized.");
        f["parameters"] = (scope, a) => scope.Parameter(Str(a, 0))?.DeepClone();
        f["trigger"] = (scope, _) => new JsonObject { ["outputs"] = scope.TriggerOutputs?.DeepClone() };
        f["triggerOutputs"] = (scope, _) => scope.TriggerOutputs?.DeepClone();
        f["triggerBody"] = (scope, _) => scope.TriggerOutputs?["body"]?.DeepClone();
        f["outputs"] = (scope, a) => Outputs(scope, a, "outputs")?.DeepClone();
        f["actions"] = (scope, a) => new JsonObject { ["outputs"] = Outputs(scope, a, "actions")?.DeepClone() };
        f["body"] = (scope, a) => Outputs(scope, a, "body")?["body"]?.DeepClone();
        f["item"] = (scope, _) => scope.CurrentItem?.DeepClone();
        f["items"] = (scope, _) => scope.CurrentItem?.DeepClone();

        f["concat"] = (_, a) => a.Length > 0 && a.All(x => x is JsonArray)
            ? new JsonArray([.. a.SelectMany(x => (JsonArray)x!).Select(x => x?.DeepClone())])
            : JsonValue.Create(string.Concat(a.Select(Text)));
        f["string"] = (_, a) => JsonValue.Create(Text(Arg(a, 0)));
        f["json"] = (_, a) =>
        {
            if (Arg(a, 0) is not JsonValue raw || raw.GetValueKind() != JsonValueKind.String)
            {
                return Arg(a, 0)?.DeepClone();
            }

            try
            {
                return JsonNode.Parse(raw.GetValue<string>());
            }
            catch (JsonException ex)
            {
                throw new WorkflowExpressionException("The template language function 'json' parameter is not valid. The provided value cannot be parsed: " + ex.Message, ex);
            }
        };
        f["int"] = (_, a) => JsonValue.Create((long)Num(a, 0, "int"));
        f["float"] = (_, a) => JsonValue.Create(Num(a, 0, "float"));
        f["bool"] = (_, a) => JsonValue.Create(Truth(Arg(a, 0), "bool"));
        f["length"] = (_, a) => JsonValue.Create(Arg(a, 0) switch { JsonArray array => array.Count, JsonObject o => o.Count, var other => Text(other).Length });
        f["empty"] = (_, a) => JsonValue.Create(IsEmpty(Arg(a, 0)));
        f["not"] = (_, a) => JsonValue.Create(!Truth(Arg(a, 0), "not"));
        f["and"] = (_, a) => JsonValue.Create(a.All(x => Truth(x, "and")));
        f["or"] = (_, a) => JsonValue.Create(a.Any(x => Truth(x, "or")));
        f["equals"] = (_, a) => JsonValue.Create(Same(Arg(a, 0), Arg(a, 1)));
        f["greater"] = (_, a) => JsonValue.Create(Compare(a, "greater") > 0);
        f["greaterOrEquals"] = (_, a) => JsonValue.Create(Compare(a, "greaterOrEquals") >= 0);
        f["less"] = (_, a) => JsonValue.Create(Compare(a, "less") < 0);
        f["lessOrEquals"] = (_, a) => JsonValue.Create(Compare(a, "lessOrEquals") <= 0);
        f["if"] = (_, a) => Truth(Arg(a, 0), "if") ? Arg(a, 1)?.DeepClone() : Arg(a, 2)?.DeepClone();
        f["coalesce"] = (_, a) => a.FirstOrDefault(x => x is not null)?.DeepClone();
        f["contains"] = (_, a) => JsonValue.Create(Arg(a, 0) switch
        {
            JsonArray array => array.Any(x => Same(x, Arg(a, 1))),
            JsonObject o => o.ContainsKey(Str(a, 1)),
            var other => Text(other).Contains(Str(a, 1), StringComparison.Ordinal),
        });
        f["startsWith"] = (_, a) => JsonValue.Create(Str(a, 0).StartsWith(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        f["endsWith"] = (_, a) => JsonValue.Create(Str(a, 0).EndsWith(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        f["toLower"] = (_, a) => JsonValue.Create(Str(a, 0).ToLowerInvariant());
        f["toUpper"] = (_, a) => JsonValue.Create(Str(a, 0).ToUpperInvariant());
        f["trim"] = (_, a) => JsonValue.Create(Str(a, 0).Trim());
        f["replace"] = (_, a) => JsonValue.Create(Str(a, 1).Length == 0 ? Str(a, 0) : Str(a, 0).Replace(Str(a, 1), Str(a, 2), StringComparison.Ordinal));
        f["indexOf"] = (_, a) => JsonValue.Create(Str(a, 0).IndexOf(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        f["lastIndexOf"] = (_, a) => JsonValue.Create(Str(a, 0).LastIndexOf(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        f["substring"] = (_, a) =>
        {
            var text = Str(a, 0);
            var start = (int)Num(a, 1, "substring");
            var count = a.Length > 2 ? (int)Num(a, 2, "substring") : text.Length - start;
            return start < 0 || count < 0 || start + count > text.Length
                ? throw new WorkflowExpressionException($"The template language function 'substring' parameters are out of range: 'start index' and 'length' must be non-negative integers and their sum must be no larger than the length of the string.")
                : JsonValue.Create(text.Substring(start, count));
        };
        f["split"] = (_, a) => new JsonArray([.. Str(a, 0).Split(Str(a, 1)).Select(x => (JsonNode?)JsonValue.Create(x))]);
        f["join"] = (_, a) => JsonValue.Create(string.Join(Str(a, 1), (Arg(a, 0) as JsonArray ?? []).Select(Text)));
        f["first"] = (_, a) => Arg(a, 0) switch { JsonArray array => array.FirstOrDefault()?.DeepClone(), var other => Text(other) is { Length: > 0 } s ? JsonValue.Create(s[..1]) : JsonValue.Create(string.Empty) };
        f["last"] = (_, a) => Arg(a, 0) switch { JsonArray array => array.LastOrDefault()?.DeepClone(), var other => Text(other) is { Length: > 0 } s ? JsonValue.Create(s[^1..]) : JsonValue.Create(string.Empty) };
        f["createArray"] = (_, a) => new JsonArray([.. a.Select(x => x?.DeepClone())]);
        f["add"] = (_, a) => Number(Num(a, 0, "add") + Num(a, 1, "add"));
        f["sub"] = (_, a) => Number(Num(a, 0, "sub") - Num(a, 1, "sub"));
        f["mul"] = (_, a) => Number(Num(a, 0, "mul") * Num(a, 1, "mul"));
        f["div"] = (_, a) => Num(a, 1, "div") == 0
            ? throw new WorkflowExpressionException("The template language function 'div' cannot divide by zero.")
            : Arg(a, 0) is JsonValue x && x.TryGetValue<long>(out var li) && Arg(a, 1) is JsonValue y && y.TryGetValue<long>(out var ri) ? JsonValue.Create(li / ri) : Number(Num(a, 0, "div") / Num(a, 1, "div"));
        f["mod"] = (_, a) => Num(a, 1, "mod") == 0 ? throw new WorkflowExpressionException("The template language function 'mod' cannot divide by zero.") : Number(Num(a, 0, "mod") % Num(a, 1, "mod"));
        f["min"] = (_, a) => Number((a.Length == 1 && a[0] is JsonArray array ? array.ToArray() : a).Select((x, i) => GraphJson.AsNumber(x) ?? throw new WorkflowExpressionException("The template language function 'min' expects numbers.")).Min());
        f["max"] = (_, a) => Number((a.Length == 1 && a[0] is JsonArray array ? array.ToArray() : a).Select((x, i) => GraphJson.AsNumber(x) ?? throw new WorkflowExpressionException("The template language function 'max' expects numbers.")).Max());
        f["base64"] = (_, a) => JsonValue.Create(Convert.ToBase64String(Encoding.UTF8.GetBytes(Str(a, 0))));
        JsonNode? FromBase64(JsonNode?[] a, string function)
        {
            try
            {
                return JsonValue.Create(Encoding.UTF8.GetString(Convert.FromBase64String(Str(a, 0))));
            }
            catch (FormatException ex)
            {
                throw new WorkflowExpressionException($"The template language function '{function}' was invoked with a parameter that is not valid. The value cannot be decoded from base64 representation.", ex);
            }
        }

        f["decodeBase64"] = (_, a) => FromBase64(a, "decodeBase64");
        f["base64ToString"] = (_, a) => FromBase64(a, "base64ToString");
        f["encodeUriComponent"] = (_, a) => JsonValue.Create(Uri.EscapeDataString(Str(a, 0)));
        f["uriComponent"] = f["encodeUriComponent"];
        f["decodeUriComponent"] = (_, a) => JsonValue.Create(Uri.UnescapeDataString(Str(a, 0)));
        f["uriComponentToString"] = f["decodeUriComponent"];
        return f;
    }

    private enum Token
    {
        EndOfData,
        Identifier,
        StringLiteral,
        Number,
        LeftParenthesis,
        RightParenthesis,
        LeftSquareBracket,
        RightSquareBracket,
        Comma,
        Dot,
        QuestionMark,
        Unknown,
    }

    private sealed class Parser(string text)
    {
        private int _position;
        private Token _token;
        private string _value = string.Empty;

        public WorkflowNode ParseAll()
        {
            Next();
            var node = ParseExpression();
            return _token == Token.EndOfData ? node : throw Unexpected(Token.EndOfData);
        }

        private WorkflowNode ParseExpression()
        {
            var node = ParsePrimary();
            while (true)
            {
                var safe = false;
                if (_token == Token.QuestionMark)
                {
                    safe = true;
                    Next();
                    if (_token is not (Token.LeftSquareBracket or Token.Dot))
                    {
                        throw Unexpected(Token.LeftSquareBracket);
                    }
                }

                if (_token == Token.LeftSquareBracket)
                {
                    Next();
                    var key = ParseExpression();
                    Expect(Token.RightSquareBracket);
                    node = new WorkflowAccess(node, key, safe, text);
                }
                else if (_token == Token.Dot)
                {
                    Next();
                    if (_token != Token.Identifier)
                    {
                        throw Unexpected(Token.Identifier);
                    }

                    node = new WorkflowAccess(node, new WorkflowLiteral(JsonValue.Create(_value)), safe, text);
                    Next();
                }
                else
                {
                    return node;
                }
            }
        }

        private WorkflowNode ParsePrimary()
        {
            switch (_token)
            {
                case Token.StringLiteral:
                    var literal = new WorkflowLiteral(JsonValue.Create(_value));
                    Next();
                    return literal;
                case Token.Number:
                    var number = long.TryParse(_value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)
                        ? new WorkflowLiteral(JsonValue.Create(whole))
                        : new WorkflowLiteral(JsonValue.Create(double.Parse(_value, CultureInfo.InvariantCulture)));
                    Next();
                    return number;
                case Token.Identifier:
                    var name = _value;
                    Next();
                    if (_token != Token.LeftParenthesis)
                    {
                        return name switch
                        {
                            "true" => new WorkflowLiteral(JsonValue.Create(true)),
                            "false" => new WorkflowLiteral(JsonValue.Create(false)),
                            "null" => new WorkflowLiteral(null),
                            _ => throw Unexpected(Token.LeftParenthesis),
                        };
                    }

                    Next();
                    var arguments = new List<WorkflowNode>();
                    if (_token != Token.RightParenthesis)
                    {
                        arguments.Add(ParseExpression());
                        while (_token == Token.Comma)
                        {
                            Next();
                            arguments.Add(ParseExpression());
                        }
                    }

                    Expect(Token.RightParenthesis);
                    if (!Functions.TryGetValue(name, out _))
                    {
                        throw new WorkflowExpressionException($"The template function '{name}' is not defined or not valid.");
                    }

                    return new WorkflowCall(Functions.Keys.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)), arguments);
                default:
                    throw Unexpected(Token.Identifier);
            }
        }

        private void Expect(Token expected)
        {
            if (_token != expected)
            {
                throw Unexpected(expected);
            }

            Next();
        }

        private WorkflowExpressionException Unexpected(Token expected) =>
            new($"Unable to parse template language expression '{text}': expected token '{expected}' and actual '{_token}'.");

        private void Next()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position]))
            {
                _position++;
            }

            if (_position >= text.Length)
            {
                _token = Token.EndOfData;
                return;
            }

            var c = text[_position];
            if (c == '\'')
            {
                var builder = new StringBuilder();
                _position++;
                while (true)
                {
                    if (_position >= text.Length)
                    {
                        throw new WorkflowExpressionException($"Unable to parse template language expression '{text}': the string literal is not terminated.");
                    }

                    if (text[_position] == '\'')
                    {
                        if (_position + 1 < text.Length && text[_position + 1] == '\'')
                        {
                            builder.Append('\'');
                            _position += 2;
                            continue;
                        }

                        _position++;
                        break;
                    }

                    builder.Append(text[_position++]);
                }

                // What may follow a string: a separator, a bracket or the end. A letter, digit or quote means the
                // literal ended early (a single quote inside it that is not doubled).
                if (_position < text.Length && (char.IsLetterOrDigit(text[_position]) || text[_position] is '_' or '\''))
                {
                    throw new WorkflowExpressionException(
                        $"The template language expression '{text}' is not valid: the string character '{text[_position]}' at position '{_position}' is not expected.");
                }

                (_token, _value) = (Token.StringLiteral, builder.ToString());
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var start = _position;
                while (_position < text.Length && (char.IsLetterOrDigit(text[_position]) || text[_position] == '_'))
                {
                    _position++;
                }

                (_token, _value) = (Token.Identifier, text[start.._position]);
            }
            else if (char.IsDigit(c) || (c is '-' or '+' && _position + 1 < text.Length && char.IsDigit(text[_position + 1])))
            {
                var start = _position++;
                while (_position < text.Length && (char.IsDigit(text[_position]) || text[_position] == '.'))
                {
                    _position++;
                }

                (_token, _value) = (Token.Number, text[start.._position]);
            }
            else
            {
                _token = c switch
                {
                    '(' => Token.LeftParenthesis,
                    ')' => Token.RightParenthesis,
                    '[' => Token.LeftSquareBracket,
                    ']' => Token.RightSquareBracket,
                    ',' => Token.Comma,
                    '.' => Token.Dot,
                    '?' => Token.QuestionMark,
                    _ => Token.Unknown,
                };
                _value = c.ToString();
                _position++;
            }
        }
    }
}

/// <summary>A parsed Workflow Definition Language expression.</summary>
public abstract record WorkflowNode;

public sealed record WorkflowLiteral(JsonNode? Value) : WorkflowNode;

public sealed record WorkflowCall(string Name, IReadOnlyList<WorkflowNode> Arguments) : WorkflowNode;

public sealed record WorkflowAccess(WorkflowNode Target, WorkflowNode Key, bool Safe, string Source) : WorkflowNode;
