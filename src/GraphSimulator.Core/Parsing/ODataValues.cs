using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Parsing;

/// <summary>Value access and comparison semantics shared by <c>$filter</c>, <c>$orderby</c> and <c>$search</c>.</summary>
internal static class ODataValues
{
    /// <summary>Walks a property path (<c>from/emailAddress/address</c>) with case-insensitive lookup.</summary>
    public static JsonNode? Resolve(JsonNode? node, IReadOnlyList<string> path, int start = 0)
    {
        var current = node;
        for (var i = start; i < path.Count && current is not null; i++)
        {
            current = current is JsonObject obj && obj.TryGetPropertyIgnoreCase(path[i], out var next, out _) ? next : null;
        }

        return current;
    }

    /// <summary>Converts a JSON node into a comparable CLR scalar (string, double, bool) or returns the container.</summary>
    public static object? ToScalar(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return node;
        }

        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => GraphJson.AsNumber(value) ?? double.NaN,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    /// <summary>Total order used for sorting: nulls first, then type-aware comparison.</summary>
    public static int CompareForSort(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null ? (right is null ? 0 : -1) : 1;
        }

        return Compare(left, right) ?? 0;
    }

    /// <summary>Type-aware comparison; <c>null</c> when the operands are not comparable.</summary>
    public static int? Compare(object left, object right) => (left, right) switch
    {
        (double a, double b) => (int?)a.CompareTo(b),
        (bool a, bool b) => a.CompareTo(b),
        (DateTimeOffset a, DateTimeOffset b) => a.CompareTo(b),
        (DateTimeOffset a, string b) => TryParseDate(b, out var bd) ? a.CompareTo(bd) : null,
        (string a, DateTimeOffset b) => TryParseDate(a, out var ad) ? ad.CompareTo(b) : null,
        (string a, string b) => TryParseDate(a, out var da) && TryParseDate(b, out var db)
            ? da.CompareTo(db)
            : string.Compare(a, b, StringComparison.OrdinalIgnoreCase),
        _ => null,
    };

    public static bool TryParseDate(string text, out DateTimeOffset value)
    {
        // Only ISO 8601 shaped strings (yyyy-MM-dd...) are treated as dates.
        if (text.Length >= 10 && char.IsAsciiDigit(text[0]) && text[4] == '-' && text[7] == '-')
        {
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
        }

        value = default;
        return false;
    }

    /// <summary>
    /// <c>$search</c>: Graph directory syntax — <c>"property:value"</c> clauses combined with <c>AND</c>/<c>OR</c> (upper
    /// case, OR binds weakest), each matching when every word of the value prefixes a word of that property (word
    /// tokenization, as directory search does) — or plain text, matching when any string leaf contains it.
    /// </summary>
    public static bool SearchMatches(JsonObject row, string search)
    {
        ArgumentNullException.ThrowIfNull(search);
        return SplitOutsideQuotes(search, " OR ").Any(alternative =>
            SplitOutsideQuotes(alternative, " AND ").All(clause => ClauseMatches(row, clause.Trim().Trim('"'))));
    }

    private static bool ClauseMatches(JsonObject row, string clause)
    {
        var colon = clause.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !clause[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.'))
        {
            return ContainsText(row, clause);
        }

        var wanted = Words(clause[(colon + 1)..]);
        var present = Strings(Resolve(row, clause[..colon].Split('/', '.'))).SelectMany(Words).ToList();
        return wanted.Count > 0 && wanted.All(w => present.Any(p => p.StartsWith(w, StringComparison.OrdinalIgnoreCase)));
    }

    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var letter = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (letter && start < 0)
            {
                start = i;
            }
            else if (!letter && start >= 0)
            {
                words.Add(text[start..i]);
                start = -1;
            }
        }

        return words;
    }

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonArray array => array.SelectMany(Strings),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => [value.GetValue<string>()],
        _ => [],
    };

    private static List<string> SplitOutsideQuotes(string text, string separator)
    {
        var parts = new List<string>();
        var quoted = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && string.CompareOrdinal(text, i, separator, 0, separator.Length) == 0)
            {
                parts.Add(text[start..i]);
                start = i + separator.Length;
                i = start - 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>Simple full-text match used for <c>$search</c>: any string leaf contains the term.</summary>
    public static bool ContainsText(JsonNode? node, string term) => node switch
    {
        JsonObject obj => obj.Any(p => ContainsText(p.Value, term)),
        JsonArray array => array.Any(item => ContainsText(item, term)),
        JsonValue value when value.GetValueKind() == JsonValueKind.String =>
            value.GetValue<string>().Contains(term, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
}
