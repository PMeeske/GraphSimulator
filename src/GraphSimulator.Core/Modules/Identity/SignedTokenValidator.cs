using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Model;

namespace GraphSimulator.Core.Modules.Identity;

/// <summary>
/// Validates simulator-issued RS256 tokens cryptographically (signature + lifetime + audience).
/// Tokens not signed by the simulator (hand-made dev tokens, tokens from a real tenant) fall back to
/// claims-only decoding when <c>settings.auth.acceptUnsignedTokens</c> is true (the default for local dev),
/// otherwise they are rejected like a real resource server would.
/// </summary>
public sealed class SignedTokenValidator(
    SigningKeys keys,
    bool acceptUnsigned,
    bool validateLifetime = true,
    bool validateAudience = true) : ITokenValidator
{
    public bool TryValidate(
        string token,
        ServiceDefinition service,
        DateTimeOffset now,
        [NotNullWhen(true)] out CallerContext? caller,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(service);
        caller = null;
        var parts = token.Split('.');
        if (parts.Length < 2 || !JwtClaimsReader.TryDecodeSegment(parts[0], out var header))
        {
            error = "IDX14100: JWT is not well formed.";
            return false;
        }

        var kid = header["kid"] is { } k && k.GetValueKind() == JsonValueKind.String ? k.GetValue<string>() : null;
        var signedBySimulator = string.Equals(kid, keys.KeyId, StringComparison.Ordinal);
        if (signedBySimulator && !keys.Verify(token))
        {
            error = "IDX10511: Signature validation failed.";
            return false;
        }

        if (!signedBySimulator && !acceptUnsigned)
        {
            error = $"IDX10503: Signature validation failed. Token does not have a kid known to the simulated tenant ('{kid}').";
            return false;
        }

        if (!JwtClaimsReader.TryReadToken(token, out var decoded, out error))
        {
            return false;
        }

        if (!ClaimsTokenValidator.CheckCommon(decoded, service, now, validateLifetime, validateAudience, out error))
        {
            return false;
        }

        caller = decoded;
        return true;
    }
}
