using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace GraphSimulator.TeamsBot;

/// <summary>
/// Dev Proxy routing from <c>DEVPROXY_URL</c> / <c>DEVPROXY_ROOT_CERT</c> (same contract as the agent sample). With a
/// root certificate, TLS is validated against that root only; validation is never switched off.
/// </summary>
public sealed record DevProxySettings(Uri ProxyUrl, X509Certificate2? Root)
{
    public static DevProxySettings? Current { get; } = FromEnvironment();

    /// <summary>For the OpenID metadata ConfigurationManagers, which are built with their own HttpClient.</summary>
    public static HttpClient CreateMetadataClient() => Current is { } proxy ? new HttpClient(proxy.CreateHandler()) : new HttpClient();

    public SocketsHttpHandler CreateHandler()
    {
        var handler = new SocketsHttpHandler { Proxy = new WebProxy(ProxyUrl), UseProxy = true };
        if (Root is { } root)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => IsIssuedBy(root, certificate, errors);
        }

        return handler;
    }

    private static DevProxySettings? FromEnvironment()
    {
        if (Environment.GetEnvironmentVariable("DEVPROXY_URL") is not { Length: > 0 } url)
        {
            return null;
        }

        var rootPath = Environment.GetEnvironmentVariable("DEVPROXY_ROOT_CERT");
        return new DevProxySettings(new Uri(url), rootPath is { Length: > 0 } ? X509Certificate2.CreateFromPem(File.ReadAllText(rootPath)) : null);
    }

    private static bool IsIssuedBy(X509Certificate2 root, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return false;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
