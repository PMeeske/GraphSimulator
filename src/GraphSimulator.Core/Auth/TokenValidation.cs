using System.Diagnostics.CodeAnalysis;
using GraphSimulator.Core.Model;

namespace GraphSimulator.Core.Auth;

/// <summary>Validates a bearer token for a service and produces the caller.</summary>
public interface ITokenValidator
{
    bool TryValidate(
        string token,
        ServiceDefinition service,
        DateTimeOffset now,
        [NotNullWhen(true)] out CallerContext? caller,
        [NotNullWhen(false)] out string? error);
}

/// <summary>
/// Default validator: decodes claims without signature verification (hand-crafted dev tokens work),
/// optionally enforcing lifetime and audience. The identity module replaces it with an RS256 validator.
/// </summary>
public sealed class ClaimsTokenValidator(bool validateLifetime = true, bool validateAudience = true) : ITokenValidator
{
    public bool TryValidate(
        string token,
        ServiceDefinition service,
        DateTimeOffset now,
        [NotNullWhen(true)] out CallerContext? caller,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (!JwtClaimsReader.TryReadToken(token, out var decoded, out error))
        {
            caller = null;
            return false;
        }

        if (!CheckCommon(decoded, service, now, validateLifetime, validateAudience, out error))
        {
            caller = null;
            return false;
        }

        caller = decoded;
        return true;
    }

    /// <summary>
    /// An audience entry matches the token's <c>aud</c> exactly (ignoring a trailing slash), or as a host wildcard:
    /// <c>https://*.crm.dynamics.com</c> accepts <c>https://org1.crm.dynamics.com</c> (Dataverse orgs are their own resource).
    /// </summary>
    public static bool AudienceMatches(string pattern, string audience)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(audience);
        var p = pattern.TrimEnd('/');
        var a = audience.TrimEnd('/');
        var star = p.IndexOf("://*.", StringComparison.Ordinal);
        if (star < 0)
        {
            return string.Equals(p, a, StringComparison.OrdinalIgnoreCase);
        }

        var scheme = p[..(star + 3)];
        var suffix = p[(star + 4)..]; // ".crm.dynamics.com"
        if (!a.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = a[scheme.Length..];
        return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length &&
               !host[..^suffix.Length].Contains('/', StringComparison.Ordinal);
    }

    /// <summary>Lifetime and audience checks shared by all validators.</summary>
    public static bool CheckCommon(CallerContext caller, ServiceDefinition service, DateTimeOffset now, bool lifetime, bool audience, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(service);
        if (lifetime && caller.ExpiresOn is { } expires && expires <= now)
        {
            error = "Lifetime validation failed, the token is expired.";
            return false;
        }

        if (audience && service.Audiences.Count > 0 && caller.Audience is { } aud &&
            !service.Audiences.Any(a => AudienceMatches(a, aud)))
        {
            error = $"Invalid audience '{aud}'. Expected one of: {string.Join(", ", service.Audiences)}.";
            return false;
        }

        error = null;
        return true;
    }
}
