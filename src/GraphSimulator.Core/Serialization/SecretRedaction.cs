using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GraphSimulator.Core.Serialization;

/// <summary>
/// Keeps credentials out of diagnostic output (the request trace). A value is replaced by a marker when the NAME of
/// its header, query parameter, form field or JSON property says it carries one: password, secret, token, key,
/// assertion, credential, signature, connection string, authorization. A JSON <c>value</c> counts as well when it sits
/// below such a name (<c>keys: [{ keyName, value }]</c>) or when the URL path names one (<c>/secrets/{name}</c>,
/// <c>/listKeys</c>). The rule goes by name because the simulator cannot know every secret a client sends; a secret
/// under any other name is written as it was sent.
/// </summary>
public static partial class SecretRedaction
{
    public const string Marker = "(omitted: secret)";

    /// <summary>The marker inside a URL, where the text has to stay a valid query value.</summary>
    public const string UrlMarker = "omitted-secret";

    // "password" and "secret" say it wherever they stand (passwordProfile.password, client_secret, secretText). The other
    // words only at the end: authorization_endpoint, authorizationSource, token_endpoint and keyManagedBy are metadata.
    private static readonly string[] Anywhere = ["password", "passwd", "passphrase", "secret"];
    private static readonly string[] AtTheEnd = ["token", "key", "assertion", "signature", "connectionstring", "credential", "authorization"];
    private static readonly string[] Hints = [.. Anywhere, .. AtTheEnd];

    // Paging cursors and public keys end the same way and are no credentials.
    private static readonly string[] NotSecretAtTheEnd = ["skiptoken", "deltatoken", "continuationtoken", "nexttoken", "pagetoken", "publickey"];

    // Query parameters that carry a credential under a short name: a SAS signature, an Azure Functions key.
    private static readonly HashSet<string> QueryOnly = new(StringComparer.OrdinalIgnoreCase) { "sig", "code" };

    /// <summary>True when a header, query parameter, form field or JSON property of this name carries a credential.</summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var key = Normalize(name);
        if (Anywhere.Any(word => key.Contains(word, StringComparison.Ordinal)))
        {
            return true;
        }

        // "keys", "key1", "primaryKey2": the plural and a number at the end do not change what the name says.
        var singular = key.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        singular = singular.EndsWith('s') ? singular[..^1] : singular;
        return AtTheEnd.Any(word => singular.EndsWith(word, StringComparison.Ordinal))
            && !NotSecretAtTheEnd.Any(word => singular.EndsWith(word, StringComparison.Ordinal));
    }

    /// <summary>The URL as text, with the value of every secret-named query parameter replaced.</summary>
    public static string Url(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var query = uri.IsAbsoluteUri ? uri.Query : string.Empty;
        if (query.Length < 2)
        {
            return uri.ToString();
        }

        var changed = false;
        var pairs = query[1..].Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var cut = pairs[i].IndexOf('=', StringComparison.Ordinal);
            if (cut <= 0 || cut == pairs[i].Length - 1)
            {
                continue;
            }

            var name = Uri.UnescapeDataString(pairs[i][..cut]);
            if (QueryOnly.Contains(name) || IsSecretName(name))
            {
                pairs[i] = pairs[i][..(cut + 1)] + UrlMarker;
                changed = true;
            }
        }

        return changed ? uri.GetLeftPart(UriPartial.Path) + "?" + string.Join('&', pairs) + uri.Fragment : uri.ToString();
    }

    /// <summary>
    /// A request or response body with secret-named values replaced: JSON by property name at any depth, a form body
    /// by field name, any other text (a multipart batch) by the JSON pairs found in it. With <paramref name="uri"/>,
    /// a path segment that names a secret (<c>/secrets/{name}</c>, <c>/listKeys</c>) makes every JSON <c>value</c> text
    /// of the body one. A body with nothing to replace is returned unchanged, character for character.
    /// </summary>
    public static string? Body(string? body, Uri? uri = null)
    {
        if (string.IsNullOrEmpty(body))
        {
            return body;
        }

        var pathNamesASecret = uri is { IsAbsoluteUri: true }
            && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => IsSecretName(Uri.UnescapeDataString(segment)));
        if (!pathNamesASecret && !MayNameASecret(body))
        {
            return body;
        }

        var start = body.AsSpan().TrimStart();
        if (start.Length > 0 && (start[0] == '{' || start[0] == '['))
        {
            try
            {
                var node = JsonNode.Parse(body);
                return node is not null && Redact(node, pathNamesASecret) ? GraphJson.Serialize(node) : body;
            }
            catch (JsonException)
            {
                // Not JSON after all (a truncated or batched body): the text rules below apply.
            }
        }

        return LooksLikeAForm(body)
            ? FormField().Replace(body, match => IsSecretName(Uri.UnescapeDataString(match.Groups["name"].Value)) ? $"{match.Groups["name"].Value}={Marker}" : match.Value)
            : JsonPair().Replace(body, match => IsSecretName(match.Groups["name"].Value) ? $"\"{match.Groups["name"].Value}\":\"{Marker}\"" : match.Value);
    }

    private static string Normalize(string name)
    {
        Span<char> buffer = name.Length <= 128 ? stackalloc char[name.Length] : new char[name.Length];
        var length = 0;
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                buffer[length++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buffer[..length]);
    }

    // Cheap test before any parsing: a body that names none of the words has nothing to replace.
    private static bool MayNameASecret(string body) => Hints.Any(word => body.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeAForm(string body) =>
        body.Contains('=', StringComparison.Ordinal) && body.AsSpan().IndexOfAny(" \r\n{<\"") < 0;

    /// <summary>
    /// Replaces secret-named text values in place; true when anything changed. <paramref name="below"/>: the node sits
    /// below a secret name (or the URL path names one), where a property called "value" is the secret itself.
    /// </summary>
    private static bool Redact(JsonNode node, bool below)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject item:
                foreach (var name in item.Select(pair => pair.Key).ToList())
                {
                    if (item[name] is not { } value)
                    {
                        continue;
                    }

                    var secret = IsSecretName(name);
                    if (IsText(value))
                    {
                        if (secret || (below && name.Equals("value", StringComparison.OrdinalIgnoreCase)))
                        {
                            item[name] = Marker;
                            changed = true;
                        }
                    }
                    else
                    {
                        changed |= Redact(value, below || secret);
                    }
                }

                break;
            case JsonArray list:
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is not { } element)
                    {
                        continue;
                    }

                    // An array reached through a secret name holds the secrets themselves: "keys": ["...", "..."].
                    if (below && IsText(element))
                    {
                        list[i] = Marker;
                        changed = true;
                    }
                    else if (!IsText(element))
                    {
                        changed |= Redact(element, below);
                    }
                }

                break;
            default:
                break;
        }

        return changed;
    }

    private static bool IsText(JsonNode node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    [GeneratedRegex("""(?<name>[^=&]+)=(?<value>[^&]+)""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FormField();

    [GeneratedRegex("""
        "(?<name>[^"\\]{1,80})"\s*:\s*"(?<value>(?:[^"\\]|\\.)*)"
        """, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JsonPair();
}
