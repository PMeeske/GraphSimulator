using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Dsl;

/// <summary>Signature of a DSL function. Arguments are already evaluated.</summary>
public delegate JsonNode? DslFunction(EvalContext context, JsonNode?[] arguments);

/// <summary>
/// Function table for the expression language. Modules extend it (e.g. Copilot registers text scoring helpers).
/// Names are case-insensitive.
/// </summary>
public sealed class FunctionRegistry
{
    private readonly Dictionary<string, DslFunction> _functions = new(StringComparer.OrdinalIgnoreCase);

    public FunctionRegistry() => BuiltInFunctions.Register(this);

    public IEnumerable<string> Names => _functions.Keys;

    public bool Contains(string name) => _functions.ContainsKey(name);

    public FunctionRegistry Register(string name, DslFunction function)
    {
        _functions[name] = function;
        return this;
    }

    public JsonNode? Invoke(string name, EvalContext context, JsonNode?[] arguments) =>
        _functions.TryGetValue(name, out var function)
            ? function(context, arguments)
            : throw new DslException($"Unknown function '{name}'.");
}

internal static class BuiltInFunctions
{
    private static bool IsUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>The arguments as one flat sequence: arrays are opened (at any depth), null is left out.</summary>
    private static IEnumerable<JsonNode> Flat(IEnumerable<JsonNode?> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is JsonArray array)
            {
                foreach (var inner in Flat(array))
                {
                    yield return inner;
                }
            }
            else if (node is not null)
            {
                yield return node;
            }
        }
    }

    private static JsonNode? Zip(JsonArray? entries)
    {
        const int maxEntries = 2000;
        const long maxTotal = 32L * 1024 * 1024;
        if (entries is null)
        {
            return null;
        }

        if (entries.Count > maxEntries)
        {
            throw new DslException($"zip: more than {maxEntries} entries.");
        }

        // The oldest time a zip entry can carry: the archive depends on its entries only, not on the clock.
        var written = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var node in entries)
            {
                if (node is not JsonObject entry || GraphJson.AsString(entry["name"]) is not { Length: > 0 } name)
                {
                    throw new DslException("zip: every entry needs a name.");
                }

                if (!names.Add(name))
                {
                    throw new DslException($"zip: the entry '{name}' is listed twice.");
                }

                byte[] content;
                if (GraphJson.AsString(entry["base64"]) is { } binary)
                {
                    try
                    {
                        content = Convert.FromBase64String(binary);
                    }
                    catch (FormatException)
                    {
                        throw new DslException($"zip: the base64 content of '{name}' is invalid.");
                    }
                }
                else
                {
                    // bom: true — the part starts with a UTF-8 byte order mark ([Content_Types].xml of a solution export).
                    content = new UTF8Encoding(GraphJson.AsBool(entry["bom"]) ?? false).GetPreamble()
                        .Concat(new UTF8Encoding(false).GetBytes(GraphJson.AsString(entry["text"]) ?? string.Empty)).ToArray();
                }

                total += content.Length;
                if (total > maxTotal)
                {
                    throw new DslException("zip: the archive is too large.");
                }

                var part = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
                part.LastWriteTime = written;
                using var stream = part.Open();
                stream.Write(content, 0, content.Length);
            }
        }

        return Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static JsonNode? Unzip(string base64)
    {
        const int maxEntries = 2000;
        const long maxTotal = 32L * 1024 * 1024;
        const long maxText = 4L * 1024 * 1024;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(bytes), System.IO.Compression.ZipArchiveMode.Read);
            if (archive.Entries.Count > maxEntries)
            {
                throw new DslException($"unzip: more than {maxEntries} entries.");
            }

            var result = new JsonArray();
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                total += entry.Length;
                if (total > maxTotal)
                {
                    throw new DslException("unzip: the archive is too large.");
                }

                string? text = null;
                string? binary = null;
                if (entry.Length <= maxText && !entry.FullName.EndsWith('/'))
                {
                    using var stream = entry.Open();
                    using var content = new MemoryStream();
                    stream.CopyTo(content);
                    content.Position = 0;
                    using var reader = new StreamReader(content, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    text = reader.ReadToEnd();
                    // A part that is not text (an icon) keeps its bytes: `text` cannot carry them.
                    if (!IsUtf8(content.GetBuffer().AsSpan(0, (int)content.Length)))
                    {
                        binary = Convert.ToBase64String(content.GetBuffer(), 0, (int)content.Length);
                    }
                }

                var part = new JsonObject { ["name"] = entry.FullName, ["size"] = entry.Length, ["text"] = text };
                if (binary is not null)
                {
                    part["base64"] = binary;
                }

                result.Add(part);
            }

            return result;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static void Register(FunctionRegistry r)
    {
        // ---- strings (OData canonical functions + helpers)
        r.Register("startswith", (_, a) => Str(a, 0).StartsWith(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        r.Register("endswith", (_, a) => Str(a, 0).EndsWith(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        r.Register("contains", (_, a) => a.ElementAtOrDefault(0) is JsonArray array
            ? array.Any(x => Equal(x, a.ElementAtOrDefault(1)))
            : Str(a, 0).Contains(Str(a, 1), StringComparison.OrdinalIgnoreCase));
        r.Register("tolower", (_, a) => Str(a, 0).ToLowerInvariant());
        r.Register("lower", (_, a) => Str(a, 0).ToLowerInvariant());
        r.Register("toupper", (_, a) => Str(a, 0).ToUpperInvariant());
        r.Register("upper", (_, a) => Str(a, 0).ToUpperInvariant());
        r.Register("trim", (_, a) => Str(a, 0).Trim());
        r.Register("replace", (_, a) => Str(a, 0).Replace(Str(a, 1), Str(a, 2), StringComparison.Ordinal));
        r.Register("substring", (_, a) =>
        {
            var s = Str(a, 0);
            var start = Math.Clamp(Int(a, 1), 0, s.Length);
            return a.Length > 2 ? s.Substring(start, Math.Clamp(Int(a, 2), 0, s.Length - start)) : s[start..];
        });
        r.Register("length", (_, a) => a.ElementAtOrDefault(0) is JsonArray array ? array.Count : Str(a, 0).Length);
        r.Register("split", (_, a) => ToArray(Str(a, 0).Split(Str(a, 1), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => (JsonNode?)s)));
        r.Register("join", (_, a) => string.Join(Str(a, 1), (a.ElementAtOrDefault(0) as JsonArray ?? []).Select(GraphJson.ToText)));
        r.Register("format", (_, a) => string.Format(CultureInfo.InvariantCulture, Str(a, 0), [.. a.Skip(1).Select(GraphJson.ToText)]));
        r.Register("htmlencode", (_, a) => WebUtility.HtmlEncode(Str(a, 0)));
        // xmlencode(text): text for an XML element or a double-quoted attribute (& < > "); xmldecode(text) reads it back
        // (named and numeric character references). null stays null.
        r.Register("xmlencode", (_, a) => a.ElementAtOrDefault(0) is null ? null : Str(a, 0)
            .Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal));
        r.Register("xmldecode", (_, a) => a.ElementAtOrDefault(0) is null ? null : WebUtility.HtmlDecode(Str(a, 0)));
        // lines(a, b, [c, d], …): the arguments as the lines of one text — arrays are opened, null is left out.
        r.Register("lines", (_, a) => string.Join('\n', Flat(a).Select(GraphJson.ToText)));
        r.Register("base64", (_, a) => Convert.ToBase64String(Encoding.UTF8.GetBytes(Str(a, 0))));
        // unzip(base64): the entries of a zip archive (e.g. a Dataverse solution) as [{name, size, text}] — read in memory
        // only, bounded (2000 entries, 32 MB uncompressed); text is UTF-8 without BOM, null for entries over 4 MB.
        // null when the input is not base64 or not a zip, so packs answer with the service's own error (validate).
        r.Register("unzip", (_, a) => Unzip(Str(a, 0)));
        // zip(entries): the inverse — [{name, text}] (or {name, base64} for a binary part) → the archive, base64-encoded
        // (e.g. ExportSolutionFile). Built in memory; the same bytes for the same entries.
        r.Register("zip", (_, a) => Zip(a.ElementAtOrDefault(0) as JsonArray));
        r.Register("tostring", (_, a) => GraphJson.ToText(a.ElementAtOrDefault(0)));
        r.Register("preview", (_, a) => Preview(a.ElementAtOrDefault(0)));
        r.Register("text", (_, a) => BodyText(a.ElementAtOrDefault(0)));

        // concat: strings, or arrays when the first argument is an array (null arrays are skipped)
        r.Register("concat", (_, a) =>
        {
            if (a.Any(x => x is JsonArray))
            {
                return ToArray(a.SelectMany(Flatten));
            }

            return string.Concat(a.Select(GraphJson.ToText));
        });

        // ---- logic / null handling
        r.Register("coalesce", (_, a) => a.FirstOrDefault(x => x is not null && !(x is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length == 0))?.DeepClone());
        r.Register("iif", (_, a) => (GraphJson.IsTruthy(a.ElementAtOrDefault(0)) ? a.ElementAtOrDefault(1) : a.ElementAtOrDefault(2))?.DeepClone());
        r.Register("isnull", (_, a) => a.ElementAtOrDefault(0) is null);
        r.Register("exists", (_, a) => a.ElementAtOrDefault(0) is not null);
        r.Register("equals", (_, a) => Equal(a.ElementAtOrDefault(0), a.ElementAtOrDefault(1)));

        // ---- numbers
        r.Register("int", (_, a) => (long)(GraphJson.AsNumber(a.ElementAtOrDefault(0)) ?? double.Parse(Str(a, 0), CultureInfo.InvariantCulture)));
        r.Register("round", (_, a) => Math.Round(GraphJson.AsNumber(a.ElementAtOrDefault(0)) ?? 0));
        r.Register("max", (_, a) => a.Select(GraphJson.AsNumber).Max());
        r.Register("min", (_, a) => a.Select(GraphJson.AsNumber).Min());

        // ---- time
        // now('ms'): millisecond precision from the engine clock, as Graph stamps chat messages (plain now() and
        // Engine.Now are whole seconds).
        r.Register("now", (c, a) => a.Length > 0 && Str(a, 0) == "ms"
            ? (c.Host?.Operation.Engine.Clock.GetUtcNow() ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
            : Iso(c.Host?.Now ?? DateTimeOffset.UtcNow));
        r.Register("utcnow", (c, _) => Iso(c.Host?.Now ?? DateTimeOffset.UtcNow));
        r.Register("today", (c, _) => Iso((c.Host?.Now ?? DateTimeOffset.UtcNow).UtcDateTime.Date));
        r.Register("addseconds", (_, a) => Iso(Date(a, 0).AddSeconds(GraphJson.AsNumber(a.ElementAtOrDefault(1)) ?? 0)));
        r.Register("addminutes", (_, a) => Iso(Date(a, 0).AddMinutes(GraphJson.AsNumber(a.ElementAtOrDefault(1)) ?? 0)));
        r.Register("addhours", (_, a) => Iso(Date(a, 0).AddHours(GraphJson.AsNumber(a.ElementAtOrDefault(1)) ?? 0)));
        r.Register("adddays", (_, a) => Iso(Date(a, 0).AddDays(GraphJson.AsNumber(a.ElementAtOrDefault(1)) ?? 0)));
        r.Register("formatdate", (_, a) => Date(a, 0).UtcDateTime.ToString(a.Length > 1 ? Str(a, 1) : "o", CultureInfo.InvariantCulture));
        r.Register("datetimetimezone", (_, a) => new JsonObject
        {
            ["dateTime"] = Date(a, 0).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
            ["timeZone"] = "UTC",
        });
        r.Register("fromdatetimetimezone", (_, a) =>
            a.ElementAtOrDefault(0) is JsonObject o ? Iso(ParseDate(GraphJson.AsString(o["dateTime"]) ?? string.Empty)) : null);

        // ---- ids
        r.Register("newid", (c, a) => c.Host?.NewId(a.Length > 0 ? Str(a, 0) : "guid") ?? Guid.NewGuid().ToString());
        // guid() → random; guid('a', 'b', ...) → deterministic name-based GUID (like ARM's guid()), for stable seed ids.
        r.Register("guid", (_, a) => a.Length == 0
            ? Guid.NewGuid().ToString()
            : new Guid(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("-", a.Select(GraphJson.ToText)))).AsSpan(0, 16)).ToString());

        // ---- json construction / collections
        r.Register("object", (_, a) =>
        {
            var o = new JsonObject();
            for (var i = 0; i + 1 < a.Length; i += 2)
            {
                o[Str(a, i)] = a[i + 1]?.DeepClone();
            }

            return o;
        });
        r.Register("array", (_, a) => ToArray(a.Select(x => x?.DeepClone())));
        r.Register("merge", (_, a) =>
        {
            var result = new JsonObject();
            foreach (var o in a.OfType<JsonObject>())
            {
                GraphJson.DeepMerge(result, o);
            }

            return result;
        });
        r.Register("pick", (_, a) =>
        {
            var result = new JsonObject();
            if (a.ElementAtOrDefault(0) is JsonObject source)
            {
                foreach (var name in a.Skip(1).Select(GraphJson.ToText))
                {
                    if (source.TryGetPropertyIgnoreCase(name, out var value, out var actual))
                    {
                        result[actual!] = value?.DeepClone();
                    }
                }
            }

            return result;
        });
        r.Register("count", (_, a) => a.ElementAtOrDefault(0) is JsonArray array ? array.Count : a.ElementAtOrDefault(0) is null ? 0 : 1);
        r.Register("first", (_, a) => (a.ElementAtOrDefault(0) as JsonArray)?.FirstOrDefault()?.DeepClone());
        r.Register("last", (_, a) => (a.ElementAtOrDefault(0) as JsonArray)?.LastOrDefault()?.DeepClone());
        r.Register("at", (_, a) => a.ElementAtOrDefault(0) is JsonArray array && Int(a, 1) is var i && i >= 0 && i < array.Count ? array[i]?.DeepClone() : null);
        r.Register("select", (_, a) => ToArray((a.ElementAtOrDefault(0) as JsonArray ?? [])
            .Select(x => ODataValues.Resolve(x, GraphJson.SplitPath(Str(a, 1)))?.DeepClone())));
        r.Register("filterby", (_, a) => ToArray((a.ElementAtOrDefault(0) as JsonArray ?? [])
            .Where(x => Equal(ODataValues.Resolve(x, GraphJson.SplitPath(Str(a, 1))), a.ElementAtOrDefault(2)))
            .Select(x => x?.DeepClone())));
        r.Register("distinct", (_, a) =>
        {
            var seen = new List<JsonNode?>();
            foreach (var item in a.ElementAtOrDefault(0) as JsonArray ?? [])
            {
                if (!seen.Any(s => Equal(s, item)))
                {
                    seen.Add(item?.DeepClone());
                }
            }

            return ToArray(seen);
        });
        // parsejson(null | '') is null, and malformed JSON is null too, so a program can validate the result.
        r.Register("parsejson", (_, a) =>
        {
            var text = Str(a, 0);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        });
        r.Register("tojson", (_, a) => GraphJson.Serialize(a.ElementAtOrDefault(0)));
        // parseyaml(text): YAML as JSON (Copilot Studio keeps a component's definition as YAML in botcomponent.data);
        // null for null, '' and malformed YAML, like parsejson.
        r.Register("parseyaml", (_, a) =>
        {
            var text = Str(a, 0);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                return YamlLoader.Parse(text);
            }
            catch (DslException)
            {
                return null;
            }
        });
        r.Register("append", (_, a) =>
        {
            var result = ToArray((a.ElementAtOrDefault(0) as JsonArray ?? []).Select(x => x?.DeepClone()));
            foreach (var item in a.Skip(1))
            {
                result.Add(item?.DeepClone());
            }

            return result;
        });
        r.Register("take", (_, a) => ToArray((a.ElementAtOrDefault(0) as JsonArray ?? []).Take(Int(a, 1)).Select(x => x?.DeepClone())));
        r.Register("skipitems", (_, a) => ToArray((a.ElementAtOrDefault(0) as JsonArray ?? []).Skip(Int(a, 1)).Select(x => x?.DeepClone())));
        r.Register("sortby", (_, a) =>
        {
            var path = GraphJson.SplitPath(Str(a, 1));
            var descending = string.Equals(Str(a, 2), "desc", StringComparison.OrdinalIgnoreCase);
            var sorted = (a.ElementAtOrDefault(0) as JsonArray ?? [])
                .Select(x => x?.DeepClone())
                .Order(Comparer<JsonNode?>.Create((x, y) =>
                {
                    var left = ODataValues.ToScalar(ODataValues.Resolve(x, path));
                    var right = ODataValues.ToScalar(ODataValues.Resolve(y, path));
                    return ODataValues.CompareForSort(left is JsonNode ? null : left, right is JsonNode ? null : right);
                }));
            return ToArray(descending ? sorted.Reverse() : sorted);
        });
        // filter(items, 'expression'[, 'name']) — keeps items for which the expression is true; the item is the
        // implicit root and also bound to `x` (or the given name). mapitems(items, 'expression'[, 'name']) projects.
        r.Register("filter", (c, a) => ToArray(PerItem(c, a).Where(p => GraphJson.IsTruthy(p.Result)).Select(p => p.Item?.DeepClone())));
        r.Register("mapitems", (c, a) => ToArray(PerItem(c, a).Select(p => p.Result?.DeepClone())));
        r.Register("flatten", (_, a) => ToArray(a
            .SelectMany(x => x is JsonArray inner ? inner.SelectMany(i => i is JsonArray nested ? nested.AsEnumerable() : new[] { i }) : new[] { x })
            .Select(x => x?.DeepClone())));
        // omit(obj, 'name', ...) — copy without the named properties and without hidden/system (`_`) properties.
        r.Register("omit", (_, a) => a.ElementAtOrDefault(0) is JsonObject source
            ? new JsonObject(source.Where(p => !GraphJson.IsHidden(p.Key) && !a.Skip(1).Any(k => string.Equals(GraphJson.ToText(k), p.Key, StringComparison.OrdinalIgnoreCase)))
                .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())))
            : null);
        // prop(obj, 'name') — property by exact name (names with dots/dashes: '@odata.etag', 'If-Match').
        r.Register("prop", (_, a) => a.ElementAtOrDefault(0) is JsonObject o && o.TryGetPropertyIgnoreCase(Str(a, 1), out var value, out var actualName) && actualName is not null ? value?.DeepClone() : null);
        // header('If-Match') — request header of the current operation (null when absent).
        r.Register("header", (c, a) => c.Host?.Operation.Headers.TryGetValue(Str(a, 0), out var value) == true ? JsonValue.Create(value) : null);
        r.Register("keys", (_, a) => ToArray((a.ElementAtOrDefault(0) as JsonObject ?? []).Where(p => !GraphJson.IsHidden(p.Key)).Select(p => (JsonNode?)p.Key)));
        r.Register("has", (_, a) => a.ElementAtOrDefault(0) is JsonObject o && o.TryGetPropertyIgnoreCase(Str(a, 1), out var found, out var actualName) && (found is not null || actualName is not null));
        r.Register("matches", (_, a) => System.Text.RegularExpressions.Regex.IsMatch(Str(a, 0), Str(a, 1), System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)));
        r.Register("sum", (_, a) => (a.ElementAtOrDefault(0) as JsonArray ?? []).Sum(x => GraphJson.AsNumber(x) ?? 0));
        r.Register("hash", (_, a) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", a.Select(GraphJson.ToText))))).ToLowerInvariant());
        // ARM uniqueString(): deterministic 13-char base32 hash of the inputs.
        r.Register("uniquestring", (_, a) =>
        {
            var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("-", a.Select(GraphJson.ToText))));
            const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
            return new string([.. bytes.Take(13).Select(b => alphabet[b % 32])]);
        });

        // ---- store access (API-path addressed; requires a host)
        r.Register("query", (c, a) => ToArray(RequireHost(c).Query(Str(a, 0), c.Scope).Select(e => (JsonNode?)e.DeepClone())));
        r.Register("get", (c, a) => RequireHost(c).Get(Str(a, 0), c.Scope)?.DeepClone());
        r.Register("where", (c, a) => ToArray(RequireHost(c).Query(Str(a, 0), c.Scope)
            .Where(e => Equal(ODataValues.Resolve(e, GraphJson.SplitPath(Str(a, 1))), a.ElementAtOrDefault(2)))
            .Select(e => (JsonNode?)e.DeepClone())));
        r.Register("lookup", (c, a) => RequireHost(c).Query(Str(a, 0), c.Scope)
            .FirstOrDefault(e => Equal(ODataValues.Resolve(e, GraphJson.SplitPath(Str(a, 1))), a.ElementAtOrDefault(2)))?.DeepClone());
    }

    public static string Iso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseDate(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static bool Equal(JsonNode? a, JsonNode? b)
    {
        var l = ODataValues.ToScalar(a);
        var r = ODataValues.ToScalar(b);
        if (l is null || r is null)
        {
            return l is null && r is null;
        }

        if (l is JsonNode ln && r is JsonNode rn)
        {
            return JsonNode.DeepEquals(ln, rn);
        }

        return ODataValues.Compare(l, r) == 0;
    }

    public static string Preview(JsonNode? body)
    {
        var text = BodyText(body);
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 255 ? text : text[..255];
    }

    /// <summary>Plain text of an <c>itemBody</c> (strips HTML) or of a string.</summary>
    public static string BodyText(JsonNode? body)
    {
        string content;
        var isHtml = false;
        if (body is JsonObject o)
        {
            content = GraphJson.AsString(o["content"]) ?? string.Empty;
            isHtml = string.Equals(GraphJson.AsString(o["contentType"]), "html", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            content = GraphJson.ToText(body);
            isHtml = content.Contains('<', StringComparison.Ordinal) && content.Contains('>', StringComparison.Ordinal);
        }

        if (!isHtml)
        {
            return content;
        }

        var buffer = new StringBuilder(content.Length);
        var inTag = false;
        foreach (var ch in content)
        {
            if (ch == '<')
            {
                inTag = true;
                buffer.Append(' ');
            }
            else if (ch == '>')
            {
                inTag = false;
            }
            else if (!inTag)
            {
                buffer.Append(ch);
            }
        }

        return WebUtility.HtmlDecode(buffer.ToString()).Trim();
    }

    private static IEnumerable<(JsonNode? Item, JsonNode? Result)> PerItem(EvalContext context, JsonNode?[] a)
    {
        var expression = Template.Compile(Str(a, 1));
        var name = a.Length > 2 ? Str(a, 2) : "x";
        foreach (var item in (a.ElementAtOrDefault(0) as JsonArray ?? []).ToList())
        {
            var scope = context.Scope.Child().Set(name, item?.DeepClone());
            yield return (item, expression.Evaluate(context.With(scope, item)));
        }
    }

    private static IExpressionHost RequireHost(EvalContext context) =>
        context.Host ?? throw new DslException("Store functions are not available in this context.");

    private static string Str(JsonNode?[] a, int index) => GraphJson.ToText(a.ElementAtOrDefault(index));

    private static int Int(JsonNode?[] a, int index) => (int)(GraphJson.AsNumber(a.ElementAtOrDefault(index)) ?? 0);

    private static DateTimeOffset Date(JsonNode?[] a, int index) => ParseDate(Str(a, index));

    private static IEnumerable<JsonNode?> Flatten(JsonNode? value)
    {
        if (value is JsonArray array)
        {
            foreach (var item in array)
            {
                yield return item?.DeepClone();
            }
        }
        else if (value is not null)
        {
            yield return value.DeepClone();
        }
    }

    private static JsonArray ToArray(IEnumerable<JsonNode?> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            array.Add(item);
        }

        return array;
    }
}
