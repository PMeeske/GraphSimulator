using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GraphSimulator.Core.Auth;

/// <summary>Identity and permissions of the caller, decoded from the bearer token.</summary>
public sealed class CallerContext
{
    private static readonly IReadOnlySet<string> NoPermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public string? ObjectId { get; init; }

    public string? UserPrincipalName { get; init; }

    public string? DisplayName { get; init; }

    public string? TenantId { get; init; }

    public string? AppId { get; init; }

    public string? Audience { get; init; }

    public string? Issuer { get; init; }

    /// <summary>Delegated permissions from the <c>scp</c> claim.</summary>
    public IReadOnlySet<string> Scopes { get; init; } = NoPermissions;

    /// <summary>Application permissions (or app roles) from the <c>roles</c> claim.</summary>
    public IReadOnlySet<string> Roles { get; init; } = NoPermissions;

    public DateTimeOffset? ExpiresOn { get; init; }

    /// <summary>App-only token: <c>idtyp=app</c>, or no <c>scp</c> claim at all.</summary>
    public bool IsAppOnly { get; init; }

    /// <summary>System/anonymous callers skip permission checks.</summary>
    public bool BypassPermissionChecks { get; init; }

    /// <summary>All decoded claims (for module-specific checks).</summary>
    public JsonObject Claims { get; init; } = [];

    public IReadOnlySet<string> GrantedPermissions => IsAppOnly ? Roles : Scopes;

    public static CallerContext Anonymous(string? defaultUserId) => new()
    {
        ObjectId = defaultUserId,
        BypassPermissionChecks = true,
    };

    public static CallerContext System { get; } = new()
    {
        DisplayName = "Simulator",
        BypassPermissionChecks = true,
    };
}

/// <summary>
/// Decodes JWT claims <b>without signature validation</b>. Used by the claims-only validator and by
/// signature-validating validators after they verified the signature. Never use alone for real trust decisions.
/// </summary>
public static class JwtClaimsReader
{
    private const string BearerPrefix = "Bearer ";

    public static bool TryReadBearer(string? authorizationHeader, [NotNullWhen(true)] out string? token, [NotNullWhen(false)] out string? error)
    {
        token = null;
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            error = "Access token is empty.";
            return false;
        }

        var header = authorizationHeader.Trim();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "Authorization header must use the Bearer scheme.";
            return false;
        }

        token = header[BearerPrefix.Length..].Trim();
        if (token.Length == 0)
        {
            token = null;
            error = "Access token is empty.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryDecodeSegment(string segment, [NotNullWhen(true)] out JsonObject? json)
    {
        json = null;
        try
        {
            json = JsonNode.Parse(Base64Url.DecodeFromChars(segment)) as JsonObject;
            return json is not null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    public static bool TryReadToken(string token, [NotNullWhen(true)] out CallerContext? caller, [NotNullWhen(false)] out string? error)
    {
        caller = null;
        ArgumentNullException.ThrowIfNull(token);
        var parts = token.Split('.');
        if (parts.Length < 2 || !TryDecodeSegment(parts[1], out var claims))
        {
            error = "IDX14100: JWT is not well formed.";
            return false;
        }

        caller = FromClaims(claims);
        error = null;
        return true;
    }

    public static CallerContext FromClaims(JsonObject claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var scp = Str(claims, "scp");
        var roles = claims["roles"] is JsonArray roleArray
            ? roleArray.Select(r => r?.GetValueKind() == JsonValueKind.String ? r.GetValue<string>() : null).OfType<string>()
            : [];
        return new CallerContext
        {
            ObjectId = Str(claims, "oid"),
            UserPrincipalName = Str(claims, "upn") ?? Str(claims, "preferred_username") ?? Str(claims, "unique_name"),
            DisplayName = Str(claims, "name"),
            TenantId = Str(claims, "tid"),
            AppId = Str(claims, "appid") ?? Str(claims, "azp"),
            Audience = Str(claims, "aud"),
            Issuer = Str(claims, "iss"),
            Scopes = new HashSet<string>(scp?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [], StringComparer.OrdinalIgnoreCase),
            Roles = new HashSet<string>(roles, StringComparer.OrdinalIgnoreCase),
            ExpiresOn = Serialization.GraphJson.AsNumber(claims["exp"]) is { } seconds ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null,
            IsAppOnly = string.Equals(Str(claims, "idtyp"), "app", StringComparison.OrdinalIgnoreCase) || scp is null,
            Claims = claims,
        };
    }

    private static string? Str(JsonObject claims, string name) =>
        claims[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
