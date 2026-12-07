using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GraphSimulator.Core.Functional;

namespace GraphSimulator.Core.Dsl;

/// <summary>
/// Parses pipe-form business logic into mapping-form steps (the same <see cref="StepSpec"/> the YAML list form produces):
/// <code>
/// validate(input.subject ne null, status=400, message='subject is required')
///   | create(in='/users/${owner.id}/messages', value=merge(input, object('isDraft', false)), as='sent')
///   | return(sent)
/// </code>
/// <list type="bullet">
/// <item>stages are separated by <c>|</c> outside quotes, parentheses, brackets and braces</item>
/// <item><c>name</c> or <c>name(args)</c>; args are expressions, optionally named (<c>key=expr</c>)</item>
/// <item>one positional arg becomes the step argument; named args become the argument mapping, except
///   step modifiers (<c>when</c>, <c>as</c>, <c>status</c>, <c>code</c>, <c>message</c>, <c>on</c>, ...) which stay on the step</item>
/// <item>literal args (<c>'text'</c>, numbers, <c>true</c>/<c>false</c>/<c>null</c>) stay literals — quoted text may still
///   contain <c>${...}</c> templates; any other arg becomes a typed <c>${expr}</c> template</item>
/// </list>
/// Unknown names are rejected by the compiler (never silently ignored).
/// </summary>
public static partial class PipeParser
{
    public static Validation<IReadOnlyList<JsonObject>> Parse(string text, string path)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Split(text, '|', path).Bind(stages =>
        {
            if (stages.Count == 0)
            {
                return Validation<IReadOnlyList<string>>.Invalid(path, "Empty pipe.");
            }

            var empty = stages.Select((s, i) => (s, i)).Where(x => x.s.Length == 0).Select(x => new DslError($"{path}|{x.i}", "Empty pipe stage.")).ToList();
            return empty.Count == 0 ? Validation.Valid(stages) : Validation<IReadOnlyList<string>>.Invalid(empty);
        }).Bind(stages => Validation.All(stages.Select((stage, index) => ParseStage(stage, $"{path}|{index}"))));
    }

    private static Validation<JsonObject> ParseStage(string stage, string path)
    {
        var match = StagePattern().Match(stage);
        if (!match.Success)
        {
            return Validation<JsonObject>.Invalid(path, $"Invalid pipe stage '{stage}': expected name or name(args).");
        }

        var name = match.Groups["name"].Value;
        var step = new JsonObject();
        if (!match.Groups["args"].Success || string.IsNullOrWhiteSpace(match.Groups["args"].Value))
        {
            step[name] = null;
            return Validation.Valid(step);
        }

        return Split(match.Groups["args"].Value, ',', path).Bind(args =>
        {
            JsonNode? positional = null;
            var positionalCount = 0;
            var named = new JsonObject();
            foreach (var arg in args)
            {
                if (arg.Length == 0)
                {
                    return Validation<JsonObject>.Invalid(path, $"Empty argument in '{stage}'.");
                }

                var namedMatch = NamedArgPattern().Match(arg);
                if (!namedMatch.Success)
                {
                    positional = ToValue(arg);
                    positionalCount++;
                    continue;
                }

                var key = namedMatch.Groups["key"].Value;
                var value = ToValue(namedMatch.Groups["value"].Value.Trim());
                if (StepRegistry.Modifiers.Contains(key))
                {
                    if (step.ContainsKey(key))
                    {
                        return Validation<JsonObject>.Invalid(path, $"Duplicate argument '{key}'.");
                    }

                    step[key] = value;
                }
                else if (!named.TryAdd(key, value))
                {
                    return Validation<JsonObject>.Invalid(path, $"Duplicate argument '{key}'.");
                }
            }

            if (positionalCount > 1)
            {
                return Validation<JsonObject>.Invalid(path, $"'{name}' takes at most one positional argument; name the others (key=value).");
            }

            if (positionalCount == 1 && named.Count > 0)
            {
                return Validation<JsonObject>.Invalid(path, $"'{name}' mixes a positional argument with named arguments ({string.Join(", ", named.Select(p => p.Key))}).");
            }

            step[name] = positionalCount == 1 ? positional : named.Count > 0 ? named : null;
            return Validation.Valid(step);
        });
    }

    /// <summary>Literal text stays literal; anything else becomes a typed <c>${expr}</c> template.</summary>
    private static JsonNode? ToValue(string text)
    {
        if (text.Length >= 2 && text[0] == '\'' && text[^1] == '\'' && QuotedLiteral().IsMatch(text))
        {
            return JsonValue.Create(text[1..^1].Replace("''", "'", StringComparison.Ordinal));
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && !text.Contains('T', StringComparison.OrdinalIgnoreCase))
        {
            return text.Contains('.', StringComparison.Ordinal) || text.Contains('e', StringComparison.OrdinalIgnoreCase)
                ? JsonValue.Create(number)
                : JsonValue.Create((long)number);
        }

        return text switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            "null" => null,
            _ => JsonValue.Create("${" + text + "}"),
        };
    }

    /// <summary>Splits on <paramref name="separator"/> at nesting depth 0, outside quotes. Errors on unbalanced input.</summary>
    internal static Validation<IReadOnlyList<string>> Split(string text, char separator, string path)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle; // '' toggles twice: escaped quote stays inside the literal
            }
            else if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (!inSingle && !inDouble)
            {
                if (c is '(' or '[' or '{')
                {
                    depth++;
                }
                else if (c is ')' or ']' or '}')
                {
                    if (--depth < 0)
                    {
                        return Validation<IReadOnlyList<string>>.Invalid(path, $"Unbalanced '{c}' at position {i} in '{text}'.");
                    }
                }
                else if (c == separator && depth == 0)
                {
                    parts.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }
            }

            current.Append(c);
        }

        if (inSingle || inDouble)
        {
            return Validation<IReadOnlyList<string>>.Invalid(path, $"Unterminated quote in '{text}'.");
        }

        if (depth != 0)
        {
            return Validation<IReadOnlyList<string>>.Invalid(path, $"Unbalanced brackets in '{text}'.");
        }

        parts.Add(current.ToString().Trim());
        return Validation.Valid<IReadOnlyList<string>>(parts);
    }

    [GeneratedRegex(@"^(?<name>[A-Za-z_][\w.]*)\s*(?:\((?<args>.*)\))?$", RegexOptions.Singleline)]
    private static partial Regex StagePattern();

    [GeneratedRegex(@"^(?<key>[A-Za-z_@$][\w.@$]*)\s*=(?<value>.+)$", RegexOptions.Singleline)]
    private static partial Regex NamedArgPattern();

    [GeneratedRegex(@"^'(?:[^']|'')*'$", RegexOptions.Singleline)]
    private static partial Regex QuotedLiteral();
}
