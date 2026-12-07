using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Dsl;

/// <summary>
/// Renders YAML/JSON templates. Any string value may contain <c>${expr}</c>:
/// <list type="bullet">
/// <item>a string that is exactly one <c>${expr}</c> yields the expression's typed value (object, array, bool, ...)</item>
/// <item>otherwise each <c>${expr}</c> is interpolated as text</item>
/// <item><c>$${</c> escapes a literal <c>${</c></item>
/// </list>
/// Objects and arrays are rendered recursively; a property whose rendered value is the sentinel
/// <c>${omit()}</c>-style null is kept as JSON null.
/// </summary>
public static class Template
{
    private static readonly ConcurrentDictionary<string, Expr> Cache = new(StringComparer.Ordinal);

    public static JsonNode? Render(JsonNode? template, EvalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        switch (template)
        {
            case null:
                return null;
            case JsonObject obj:
                var result = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    result[key] = Render(value, context);
                }

                return result;
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array)
                {
                    items.Add(Render(item, context));
                }

                return items;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return RenderString(value.GetValue<string>(), context);
            default:
                return template.DeepClone();
        }
    }

    /// <summary>Renders a string template and returns text.</summary>
    public static string RenderText(string template, EvalContext context) => GraphJson.ToText(RenderString(template, context));

    /// <summary>Evaluates a bare expression (no <c>${}</c> needed); cached by text.</summary>
    public static JsonNode? Evaluate(string expression, EvalContext context) =>
        Cache.GetOrAdd(expression, static e => Expr.Parse(e)).Evaluate(context);

    public static bool IsTrue(string expression, EvalContext context) => GraphJson.IsTruthy(Evaluate(expression, context));

    /// <summary>The <c>${...}</c> expression texts embedded in <paramref name="text"/> (for load-time validation).</summary>
    public static IEnumerable<string> Expressions(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains("${", StringComparison.Ordinal)
            ? Split(text).Where(static s => s.IsExpression).Select(static s => s.Text)
            : [];
    }

    /// <summary>Parses (and caches) an expression without evaluating it.</summary>
    public static Expr Compile(string expression) => Cache.GetOrAdd(expression, static e => Expr.Parse(e));

    private static JsonNode? RenderString(string text, EvalContext context)
    {
        if (!text.Contains("${", StringComparison.Ordinal))
        {
            return JsonValue.Create(text);
        }

        var segments = Split(text);
        if (segments.Count == 1 && segments[0].IsExpression)
        {
            return Evaluate(segments[0].Text, context)?.DeepClone();
        }

        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            builder.Append(segment.IsExpression ? GraphJson.ToText(Evaluate(segment.Text, context)) : segment.Text);
        }

        return JsonValue.Create(builder.ToString());
    }

    private readonly record struct Segment(string Text, bool IsExpression);

    private static List<Segment> Split(string text)
    {
        var segments = new List<Segment>();
        var literal = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '$' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '{')
            {
                literal.Append("${");
                i += 3;
                continue;
            }

            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '{')
            {
                var end = FindClose(text, i + 2);
                if (literal.Length > 0)
                {
                    segments.Add(new Segment(literal.ToString(), false));
                    literal.Clear();
                }

                segments.Add(new Segment(text[(i + 2)..end].Trim(), true));
                i = end + 1;
                continue;
            }

            literal.Append(text[i++]);
        }

        if (literal.Length > 0)
        {
            segments.Add(new Segment(literal.ToString(), false));
        }

        return segments;
    }

    /// <summary>Finds the closing brace, skipping braces inside single-quoted literals.</summary>
    private static int FindClose(string text, int start)
    {
        var inString = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                inString = !inString;
            }
            else if (c == '}' && !inString)
            {
                return i;
            }
        }

        throw new DslException($"Unterminated '${{' in template '{text}'.");
    }
}
