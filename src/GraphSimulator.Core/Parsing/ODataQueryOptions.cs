using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using GraphSimulator.Core.Dsl;

namespace GraphSimulator.Core.Parsing;

public sealed record OrderByClause(string[] Path, bool Descending)
{
    public static OrderByClause Parse(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new OrderByClause(parts[0].Split('/', '.'), parts.Length > 1 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Parsed OData system query options. Accepts <c>$select</c> and dollar-less <c>select</c>
/// (Graph beta behaviour), and percent-encoded keys such as <c>%24select</c> sent by the Graph SDKs.
/// </summary>
public sealed class ODataQueryOptions
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "format", "skiptoken", "deltatoken", "api-version",
    };

    public static ODataQueryOptions Empty { get; } = new();

    public IReadOnlyList<string> Select { get; private init; } = [];

    public ODataFilter? Filter { get; private init; }

    public IReadOnlyList<OrderByClause> OrderBy { get; private init; } = [];

    public int? Top { get; private init; }

    public int Skip { get; private init; }

    public bool Count { get; private init; }

    public string? Search { get; private init; }

    /// <summary>
    /// <c>$expand</c> navigation names (nested options such as <c>members($select=id)</c> and paths are reduced to the
    /// top-level name).
    /// </summary>
    public IReadOnlyList<string> Expand { get; private init; } = [];

    /// <summary>Nested <c>$select</c> of an expanded navigation (<c>attachments($select=name)</c>), by navigation name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ExpandSelect { get; private init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>All decoded query parameters in request order (function parameters, nextLink rebuilding).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Parameters { get; private init; } = [];

    public string? Get(string name) =>
        Parameters.LastOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    public static bool TryParse(string? query, [NotNullWhen(true)] out ODataQueryOptions? options, [NotNullWhen(false)] out string? error)
    {
        options = null;
        var parameters = new List<KeyValuePair<string, string>>();
        if (!string.IsNullOrEmpty(query))
        {
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = part.IndexOf('=', StringComparison.Ordinal);
                var key = Decode(separator < 0 ? part : part[..separator]);
                var value = separator < 0 ? string.Empty : Decode(part[(separator + 1)..]);
                parameters.Add(new KeyValuePair<string, string>(key, value));
            }
        }

        IReadOnlyList<string> select = [];
        ODataFilter? filter = null;
        var orderBy = new List<OrderByClause>();
        int? top = null;
        var skip = 0;
        var count = false;
        string? search = null;
        IReadOnlyList<string> expand = [];
        var expandSelect = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawKey, value) in parameters)
        {
            var hasDollar = rawKey.StartsWith('$');
            var key = hasDollar ? rawKey[1..] : rawKey;
            switch (key.ToLowerInvariant())
            {
                case "select":
                    select = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
                case "filter":
                    if (!ODataFilter.TryParse(value, out filter, out var filterError))
                    {
                        error = filterError;
                        return false;
                    }

                    break;
                case "orderby":
                    foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var parts = item.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 2 || (parts.Length == 2 && !parts[1].Equals("asc", StringComparison.OrdinalIgnoreCase) && !parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase)))
                        {
                            error = $"Invalid $orderby expression '{item}'.";
                            return false;
                        }

                        orderBy.Add(OrderByClause.Parse(item));
                    }

                    break;
                case "top":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedTop))
                    {
                        error = $"Invalid value '{value}' for $top query option found.";
                        return false;
                    }

                    top = parsedTop;
                    break;
                case "skip":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out skip))
                    {
                        error = $"Invalid value '{value}' for $skip query option found.";
                        return false;
                    }

                    break;
                case "count":
                    if (!bool.TryParse(value, out count))
                    {
                        error = $"Invalid value '{value}' for $count query option found.";
                        return false;
                    }

                    break;
                case "search":
                    // Kept as sent (quotes included): ODataValues.SearchMatches parses clauses and AND/OR.
                    search = value.Trim();
                    break;
                case "expand":
                    expand = ParseExpand(value, expandSelect);
                    break;
                default:
                    if (hasDollar && !Ignored.Contains(key))
                    {
                        error = $"The query parameter '{rawKey}' is not supported.";
                        return false;
                    }

                    break;
            }
        }

        options = new ODataQueryOptions
        {
            Select = select,
            Filter = filter,
            OrderBy = orderBy,
            Top = top,
            Skip = skip,
            Count = count,
            Search = string.IsNullOrEmpty(search) ? null : search,
            Expand = expand,
            ExpandSelect = expandSelect,
            Parameters = parameters,
        };
        error = null;
        return true;
    }

    /// <summary>
    /// Top-level names of an <c>$expand</c> list; commas inside nested options do not split. A nested <c>$select</c>
    /// (<c>name($select=a,b)</c>, options separated by <c>;</c>) is collected into <paramref name="nestedSelect"/>.
    /// </summary>
    private static List<string> ParseExpand(string value, Dictionary<string, IReadOnlyList<string>> nestedSelect)
    {
        var names = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && value[i] == '(')
            {
                depth++;
            }
            else if (i < value.Length && value[i] == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (i == value.Length || (value[i] == ',' && depth == 0))
            {
                var item = value[start..i];
                var cut = item.IndexOfAny(['(', '/', '$']);
                var name = (cut < 0 ? item : item[..cut]).Trim();
                if (name.Length > 0 && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }

                var open = item.IndexOf('(', StringComparison.Ordinal);
                var close = item.LastIndexOf(')');
                if (name.Length > 0 && open >= 0 && close > open)
                {
                    foreach (var option in item[(open + 1)..close].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var eq = option.IndexOf('=', StringComparison.Ordinal);
                        if (eq > 0 && option[..eq].Trim().TrimStart('$').Equals("select", StringComparison.OrdinalIgnoreCase))
                        {
                            nestedSelect[name] = option[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        }
                    }
                }

                start = i + 1;
            }
        }

        return names;
    }

    // '+' means space in query strings; a literal '+' must be sent as %2B.
    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}
