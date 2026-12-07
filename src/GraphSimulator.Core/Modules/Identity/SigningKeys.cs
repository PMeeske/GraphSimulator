using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace GraphSimulator.Core.Modules.Identity;

/// <summary>
/// The simulated tenant's token-signing key: RSA-2048 with a self-signed certificate, published as a JWKS
/// (<c>kid</c>, <c>x5t</c>, <c>n</c>, <c>e</c>, <c>x5c</c>) so standard validators (Microsoft.IdentityModel, MSAL)
/// accept simulator-issued tokens.
/// </summary>
public sealed class SigningKeys : IDisposable
{
    private readonly RSA _rsa;
    private readonly X509Certificate2 _certificate;

    public SigningKeys(string subject = "CN=GraphSimulator Token Signing")
    {
        _rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, _rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        Thumbprint = Base64Url.EncodeToString(_certificate.GetCertHash());
        KeyId = Thumbprint;
    }

    public string KeyId { get; }

    public string Thumbprint { get; }

    public JsonObject Jwks()
    {
        var parameters = _rsa.ExportParameters(includePrivateParameters: false);
        return new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["kty"] = "RSA",
                ["use"] = "sig",
                ["kid"] = KeyId,
                ["x5t"] = Thumbprint,
                ["n"] = Base64Url.EncodeToString(parameters.Modulus),
                ["e"] = Base64Url.EncodeToString(parameters.Exponent),
                ["x5c"] = new JsonArray(Convert.ToBase64String(_certificate.RawData)),
                ["issuer"] = "https://login.microsoftonline.com/{tenantid}/v2.0",
            }),
        };
    }

    /// <summary>Creates a compact RS256 JWT.</summary>
    public string Sign(JsonObject claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var header = new JsonObject { ["typ"] = "JWT", ["alg"] = "RS256", ["kid"] = KeyId, ["x5t"] = Thumbprint };
        var signingInput = $"{Segment(header)}.{Segment(claims)}";
        var signature = _rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>Verifies an RS256 signature made by this key.</summary>
    public bool Verify(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        try
        {
            var signature = Base64Url.DecodeFromChars(parts[2]);
            return _rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _certificate.Dispose();
        _rsa.Dispose();
    }

    private static string Segment(JsonObject json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json.ToJsonString()));
}
