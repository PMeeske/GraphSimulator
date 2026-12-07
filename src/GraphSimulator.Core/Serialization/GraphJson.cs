using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GraphSimulator.Core.Serialization;

/// <summary>JSON helpers shared by the engine. Entities are plain <see cref="JsonObject"/> documents.</summary>
public static class GraphJson
{
    /// <summary>Property-name prefix for internal (never serialized) fields, e.g. <c>_path</c>, <c>_content</c>.</summary>
    public const char HiddenPrefix = '_';

    private static readonly JsonSerializerOptions WriterOptions = new()
    {
        // Graph returns HTML bodies unescaped; payloads are JSON and never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions IndentedOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static string Serialize(JsonNode? node, bool indented = false) =>
        node?.ToJsonString(indented ? IndentedOptions : WriterOptions) ?? string.Empty;

    public static bool IsHidden(string propertyName) => propertyName.Length > 0 && propertyName[0] == HiddenPrefix;

    /// <summary>Case-insensitive property lookup (Graph property names are case-insensitive in queries).</summary>
    public static bool TryGetPropertyIgnoreCase(this JsonObject obj, string name, out JsonNode? value, out string? actualName)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.TryGetPropertyValue(name, out value))
        {
            actualName = name;
            return true;
        }

        foreach (var (key, node) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = node;
                actualName = key;
                return true;
            }
        }

        value = null;
        actualName = null;
        return false;
    }

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    /// <summary>Deep copy without hidden (<c>_</c>-prefixed) properties at any depth — for anything returned to clients.</summary>
    public static JsonNode? StripHidden(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Where(p => !IsHidden(p.Key)).Select(p => KeyValuePair.Create(p.Key, StripHidden(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(StripHidden)]),
        _ => node?.DeepClone(),
    };

    /// <summary>Copy without hidden (<c>_</c>-prefixed) properties, recursively for nested objects.</summary>
    public static JsonObject PublicCopy(JsonObject source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var copy = new JsonObject();
        foreach (var (key, value) in source)
        {
            if (!IsHidden(key))
            {
                copy[key] = value?.DeepClone();
            }
        }

        return copy;
    }

    public static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    public static bool? AsBool(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? value.GetValue<bool>() : null;

    /// <summary>
    /// Numeric value of any JSON number, whatever its CLR backing (<c>long</c> from YAML, <c>double</c> from
    /// expressions, <c>JsonElement</c> from parsed payloads). <c>TryGetValue&lt;double&gt;</c> alone fails for
    /// non-double backings, which silently dropped YAML integers.
    /// </summary>
    public static double? AsNumber(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var d))
        {
            return d;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        return double.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)
            ? d
            : null;
    }

    /// <summary>Renders a scalar for string interpolation; containers are rendered as compact JSON.</summary>
    public static string ToText(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        _ => Serialize(node),
    };

    public static bool IsTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            JsonValueKind.Number => AsNumber(value) is { } d && d != 0,
            _ => false,
        },
        JsonArray array => array.Count > 0,
        _ => true,
    };

    /// <summary>Deep merge: objects merge recursively, everything else replaces.</summary>
    public static void DeepMerge(JsonObject target, JsonObject source)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (key, value) in source.ToList())
        {
            if (value is JsonObject sourceChild && target[key] is JsonObject targetChild)
            {
                DeepMerge(targetChild, sourceChild);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    /// <summary>Sets a value at a dotted/slashed path, creating intermediate objects.</summary>
    public static void SetPath(JsonObject target, string path, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        var parts = SplitPath(path);
        var current = target;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (current[parts[i]] is not JsonObject next)
            {
                next = new JsonObject();
                current[parts[i]] = next;
            }

            current = next;
        }

        current[parts[^1]] = value;
    }

    /// <summary>
    /// Splits <c>a.b/c</c> into segments. OData annotation names keep their dots: from the first token containing
    /// <c>@</c>, the rest of the dotted run is one segment (<c>body.@odata.id</c> → [body, @odata.id];
    /// <c>input.user@odata.bind</c> → [input, user@odata.bind]).
    /// </summary>
    public static string[] SplitPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.Contains('@', StringComparison.Ordinal))
        {
            return path.Split(['.', '/'], StringSplitOptions.RemoveEmptyEntries);
        }

        var result = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var tokens = part.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var annotation = Array.FindIndex(tokens, t => t.Contains('@', StringComparison.Ordinal));
            if (annotation < 0)
            {
                result.AddRange(tokens);
                continue;
            }

            result.AddRange(tokens.Take(annotation));
            result.Add(string.Join('.', tokens.Skip(annotation)));
        }

        return [.. result];
    }
}
