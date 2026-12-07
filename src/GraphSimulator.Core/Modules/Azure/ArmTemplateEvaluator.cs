using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Azure;

/// <summary>
/// Evaluates ARM template language expressions (<c>"[concat(parameters('prefix'), uniqueString(resourceGroup().id))]"</c>).
/// Supports literals, nested calls, member access and indexing, and the commonly used functions:
/// parameters, variables, resourceGroup, subscription, deployment, concat, format, uniqueString, guid, toLower, toUpper,
/// resourceId, subscriptionResourceId, reference, if, equals, not, and, or, empty, length, replace, substring, string,
/// int, bool, base64, utcNow, union, createObject, createArray, contains, startsWith, endsWith, first, last, split, trim.
/// </summary>
public sealed class ArmTemplateEvaluator(
    JsonObject parameters,
    JsonObject variables,
    JsonObject resourceGroup,
    JsonObject subscription,
    JsonObject deployment,
    Func<string, JsonObject?> reference,
    DateTimeOffset now)
{
    private int _depth;

    /// <summary>Recursively evaluates every <c>[expression]</c> string inside a template node.</summary>
    public JsonNode? Evaluate(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Evaluate(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Evaluate)]),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => EvaluateString(value.GetValue<string>()),
        _ => node?.DeepClone(),
    };

    private JsonNode? EvaluateString(string text)
    {
        if (text.StartsWith("[[", StringComparison.Ordinal))
        {
            return JsonValue.Create(text[1..]); // escaped literal
        }

        if (text.Length < 2 || text[0] != '[' || text[^1] != ']')
        {
            return JsonValue.Create(text);
        }

        if (++_depth > 64)
        {
            throw new DslException("ARM template expression nesting too deep.");
        }

        try
        {
            var parser = new Parser(text[1..^1], this);
            var result = parser.ParseExpression();
            parser.ExpectEnd();
            return result;
        }
        finally
        {
            _depth--;
        }
    }

    private JsonNode? Call(string name, List<JsonNode?> a)
    {
        string S(int i) => GraphJson.ToText(a.ElementAtOrDefault(i));
        switch (name.ToLowerInvariant())
        {
            case "parameters":
                var parameter = parameters[S(0)];
                return parameter is JsonObject p && p.ContainsKey("value") ? p["value"]?.DeepClone() : parameter?.DeepClone();
            case "variables":
                return Evaluate(variables[S(0)]);
            case "resourcegroup":
                return resourceGroup.DeepClone();
            case "subscription":
                return subscription.DeepClone();
            case "deployment":
                return deployment.DeepClone();
            case "concat":
                return a.All(x => x is JsonArray)
                    ? new JsonArray([.. a.SelectMany(x => ((JsonArray)x!).Select(i => i?.DeepClone()))])
                    : JsonValue.Create(string.Concat(a.Select(GraphJson.ToText)));
            case "format":
                return JsonValue.Create(string.Format(CultureInfo.InvariantCulture, S(0), [.. a.Skip(1).Select(GraphJson.ToText)]));
            case "uniquestring":
                return JsonValue.Create(UniqueString(a.Select(GraphJson.ToText)));
            case "guid":
                var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("-", a.Select(GraphJson.ToText))));
                return JsonValue.Create(new Guid(hash.AsSpan(0, 16)).ToString());
            case "newguid":
                return JsonValue.Create(Guid.NewGuid().ToString());
            case "tolower":
                return JsonValue.Create(S(0).ToLowerInvariant());
            case "toupper":
                return JsonValue.Create(S(0).ToUpperInvariant());
            case "trim":
                return JsonValue.Create(S(0).Trim());
            case "replace":
                return JsonValue.Create(S(0).Replace(S(1), S(2), StringComparison.Ordinal));
            case "substring":
                var start = (int)(GraphJson.AsNumber(a.ElementAtOrDefault(1)) ?? 0);
                var length = a.Count > 2 ? (int)(GraphJson.AsNumber(a[2]) ?? 0) : S(0).Length - start;
                return JsonValue.Create(S(0).Substring(start, length));
            case "string":
                return JsonValue.Create(GraphJson.ToText(a.ElementAtOrDefault(0)));
            case "int":
                return JsonValue.Create((long)(GraphJson.AsNumber(a.ElementAtOrDefault(0)) ?? double.Parse(S(0), CultureInfo.InvariantCulture)));
            case "bool":
                return JsonValue.Create(GraphJson.IsTruthy(a.ElementAtOrDefault(0)) && !string.Equals(S(0), "false", StringComparison.OrdinalIgnoreCase));
            case "true":
                return JsonValue.Create(true);
            case "false":
                return JsonValue.Create(false);
            case "base64":
                return JsonValue.Create(Convert.ToBase64String(Encoding.UTF8.GetBytes(S(0))));
            case "utcnow":
                return JsonValue.Create(now.UtcDateTime.ToString(a.Count > 0 ? S(0) : "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
            case "if":
                return (GraphJson.IsTruthy(a.ElementAtOrDefault(0)) ? a.ElementAtOrDefault(1) : a.ElementAtOrDefault(2))?.DeepClone();
            case "equals":
                return JsonValue.Create(JsonNode.DeepEquals(a.ElementAtOrDefault(0), a.ElementAtOrDefault(1)));
            case "not":
                return JsonValue.Create(!GraphJson.IsTruthy(a.ElementAtOrDefault(0)));
            case "and":
                return JsonValue.Create(a.All(GraphJson.IsTruthy));
            case "or":
                return JsonValue.Create(a.Any(GraphJson.IsTruthy));
            case "empty":
                return JsonValue.Create(a.ElementAtOrDefault(0) switch
                {
                    null => true,
                    JsonArray array => array.Count == 0,
                    JsonObject obj => obj.Count == 0,
                    var v => GraphJson.ToText(v).Length == 0,
                });
            case "length":
                return JsonValue.Create(a.ElementAtOrDefault(0) switch { JsonArray x => x.Count, JsonObject o => o.Count, var v => GraphJson.ToText(v).Length });
            case "contains":
                return JsonValue.Create(a.ElementAtOrDefault(0) switch
                {
                    JsonArray x => x.Any(i => JsonNode.DeepEquals(i, a.ElementAtOrDefault(1))),
                    JsonObject o => o.ContainsKey(S(1)),
                    var v => GraphJson.ToText(v).Contains(S(1), StringComparison.OrdinalIgnoreCase),
                });
            case "startswith":
                return JsonValue.Create(S(0).StartsWith(S(1), StringComparison.OrdinalIgnoreCase));
            case "endswith":
                return JsonValue.Create(S(0).EndsWith(S(1), StringComparison.OrdinalIgnoreCase));
            case "split":
                return new JsonArray([.. S(0).Split(S(1)).Select(x => (JsonNode?)x)]);
            case "first":
                return a.ElementAtOrDefault(0) is JsonArray f ? f.FirstOrDefault()?.DeepClone() : JsonValue.Create(S(0)[..1]);
            case "last":
                return a.ElementAtOrDefault(0) is JsonArray l ? l.LastOrDefault()?.DeepClone() : JsonValue.Create(S(0)[^1..]);
            case "union":
                var union = new JsonObject();
                foreach (var obj in a.OfType<JsonObject>())
                {
                    GraphJson.DeepMerge(union, obj);
                }

                return union;
            case "createobject":
                var created = new JsonObject();
                for (var i = 0; i + 1 < a.Count; i += 2)
                {
                    created[S(i)] = a[i + 1]?.DeepClone();
                }

                return created;
            case "createarray":
                return new JsonArray([.. a.Select(x => x?.DeepClone())]);
            case "resourceid":
                return JsonValue.Create(ResourceId(GraphJson.ToText(resourceGroup["id"]), a.Select(GraphJson.ToText).ToList()));
            case "subscriptionresourceid":
                return JsonValue.Create(ResourceId(GraphJson.ToText(subscription["id"]), a.Select(GraphJson.ToText).ToList()));
            case "extensionresourceid":
                return JsonValue.Create(ResourceId(S(0), a.Skip(1).Select(GraphJson.ToText).ToList()));
            case "reference":
                var referenced = reference(S(0));
                return a.Count > 2 && string.Equals(S(2), "Full", StringComparison.OrdinalIgnoreCase)
                    ? referenced?.DeepClone()
                    : referenced?["properties"]?.DeepClone() ?? new JsonObject();
            case "list" or "listkeys":
                return new JsonObject();
            default:
                throw new DslException($"Unsupported ARM template function '{name}'.");
        }
    }

    public static string UniqueString(IEnumerable<string> values)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("-", values)));
        const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        return new string([.. bytes.Take(13).Select(b => Alphabet[b % 32])]);
    }

    /// <summary><c>resourceId([subscriptionId], [resourceGroup], type, name1, name2...)</c> relative to a scope.</summary>
    private static string ResourceId(string scope, List<string> args)
    {
        var typeIndex = args.FindIndex(x => x.Contains('/', StringComparison.Ordinal));
        if (typeIndex < 0)
        {
            throw new DslException("resourceId() needs a resource type like 'Microsoft.Storage/storageAccounts'.");
        }

        if (typeIndex == 1)
        {
            scope = scope.Split("/resourceGroups/")[0] + "/resourceGroups/" + args[0];
        }
        else if (typeIndex == 2)
        {
            scope = $"/subscriptions/{args[0]}/resourceGroups/{args[1]}";
        }

        var typeParts = args[typeIndex].Split('/');
        var names = args.Skip(typeIndex + 1).ToList();
        return $"{scope}/providers/{typeParts[0]}/{ArmPath.Interleave(typeParts.Skip(1), names)}";
    }

    private sealed class Parser(string text, ArmTemplateEvaluator owner)
    {
        private int _i;

        public void ExpectEnd()
        {
            Skip();
            if (_i != text.Length)
            {
                throw new DslException($"Unexpected '{text[_i..]}' in ARM expression '{text}'.");
            }
        }

        public JsonNode? ParseExpression()
        {
            Skip();
            JsonNode? value;
            if (Peek() == '\'')
            {
                value = JsonValue.Create(ReadString());
            }
            else if (char.IsAsciiDigit(Peek()) || Peek() == '-')
            {
                var start = _i++;
                while (_i < text.Length && (char.IsAsciiDigit(text[_i]) || text[_i] == '.'))
                {
                    _i++;
                }

                value = JsonValue.Create(double.Parse(text[start.._i], CultureInfo.InvariantCulture));
            }
            else
            {
                var start = _i;
                while (_i < text.Length && (char.IsLetterOrDigit(text[_i]) || text[_i] == '_'))
                {
                    _i++;
                }

                var name = text[start.._i];
                if (name.Length == 0)
                {
                    throw new DslException($"Expected a function name at {_i} in ARM expression '{text}'.");
                }

                Expect('(');
                var arguments = new List<JsonNode?>();
                Skip();
                if (Peek() != ')')
                {
                    arguments.Add(ParseExpression());
                    Skip();
                    while (Peek() == ',')
                    {
                        _i++;
                        arguments.Add(ParseExpression());
                        Skip();
                    }
                }

                Expect(')');
                value = owner.Call(name, arguments);
            }

            // member access and indexing
            while (true)
            {
                Skip();
                if (Peek() == '.')
                {
                    _i++;
                    var start = _i;
                    while (_i < text.Length && (char.IsLetterOrDigit(text[_i]) || text[_i] == '_'))
                    {
                        _i++;
                    }

                    var member = text[start.._i];
                    value = value is JsonObject obj && obj.TryGetPropertyIgnoreCase(member, out var found, out _) ? found?.DeepClone() : null;
                }
                else if (Peek() == '[')
                {
                    _i++;
                    var index = ParseExpression();
                    Skip();
                    Expect(']');
                    value = value switch
                    {
                        JsonArray array when GraphJson.AsNumber(index) is { } n => array.ElementAtOrDefault((int)n)?.DeepClone(),
                        JsonObject obj when obj.TryGetPropertyIgnoreCase(GraphJson.ToText(index), out var found, out _) => found?.DeepClone(),
                        _ => null,
                    };
                }
                else
                {
                    return value;
                }
            }
        }

        private char Peek() => _i < text.Length ? text[_i] : '\0';

        private void Skip()
        {
            while (_i < text.Length && char.IsWhiteSpace(text[_i]))
            {
                _i++;
            }
        }

        private void Expect(char c)
        {
            Skip();
            if (Peek() != c)
            {
                throw new DslException($"Expected '{c}' at {_i} in ARM expression '{text}'.");
            }

            _i++;
        }

        private string ReadString()
        {
            var builder = new StringBuilder();
            _i++;
            while (_i < text.Length)
            {
                if (text[_i] == '\'')
                {
                    if (_i + 1 < text.Length && text[_i + 1] == '\'')
                    {
                        builder.Append('\'');
                        _i += 2;
                        continue;
                    }

                    _i++;
                    return builder.ToString();
                }

                builder.Append(text[_i++]);
            }

            throw new DslException($"Unterminated string in ARM expression '{text}'.");
        }
    }
}
