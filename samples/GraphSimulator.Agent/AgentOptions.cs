using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace GraphSimulator.Agent;

/// <summary>Runtime settings, from environment variables (see README "Agent sample").</summary>
internal sealed record AgentOptions(
    Uri ProxyUrl,
    X509Certificate2? ProxyRootCertificate,
    string Authority,
    string ClientId,
    string Username,
    string? Password,
    string? AccessToken,
    string Model,
    string ApiKey,
    string Prompt,
    ApprovalMode ApprovalMode)
{
    // Public client seeded in packs/seed.yaml ("GraphSimulator Mail Agent (sample)").
    private const string SampleClientId = "3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c";

    // packs/simulator.yaml tenant (contoso.onmicrosoft.com).
    private const string SampleTenant = "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b";

    private const string DefaultPrompt = "Check my three most recent emails and draft a short, friendly reply to the newest one.";

    public static AgentOptions FromEnvironment(string[] args)
    {
        var rootPath = Env("DEVPROXY_ROOT_CERT");
        return new AgentOptions(
            ProxyUrl: new Uri(Env("DEVPROXY_URL") ?? "http://127.0.0.1:8000"),
            ProxyRootCertificate: rootPath is null ? null : X509Certificate2.CreateFromPem(File.ReadAllText(rootPath)),
            Authority: $"https://login.microsoftonline.com/{Env("GRAPHSIM_TENANT") ?? SampleTenant}",
            ClientId: Env("GRAPHSIM_CLIENT_ID") ?? SampleClientId,
            Username: Env("GRAPHSIM_USERNAME") ?? "megan@contoso.com",
            Password: Env("GRAPHSIM_PASSWORD"),
            AccessToken: Env("GRAPHSIM_ACCESS_TOKEN"),
            Model: Env("GRAPHSIM_AGENT_MODEL") ?? "llama3.2",
            // Local models ignore the key; it only has to be non-empty for the OpenAI client.
            ApiKey: Env("OPENAI_API_KEY") ?? "not-needed-for-local-models",
            Prompt: args.Length > 0 ? string.Join(' ', args) : DefaultPrompt,
            // Approval for side-effecting tools (send_mail): ask on a console, never, or always (automation only).
            ApprovalMode: Env("GRAPHSIM_AGENT_APPROVE")?.ToLowerInvariant() switch
            {
                "always" => ApprovalMode.Always,
                "never" => ApprovalMode.Never,
                _ => ApprovalMode.Ask,
            });
    }

    /// <summary>
    /// A handler that sends everything through Dev Proxy. With <see cref="ProxyRootCertificate"/> set, TLS is validated
    /// against that root only (the proxy re-signs intercepted HTTPS); without it, the OS trust store must already trust
    /// Dev Proxy (<c>devproxy cert ensure</c>). Validation is never switched off.
    /// </summary>
    public SocketsHttpHandler CreateProxiedHandler()
    {
        var handler = new SocketsHttpHandler { Proxy = new WebProxy(ProxyUrl), UseProxy = true };
        if (ProxyRootCertificate is { } root)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => IsIssuedBy(root, certificate, errors);
        }

        return handler;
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

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}

/// <summary>How the agent answers approval requests for side-effecting tools.</summary>
internal enum ApprovalMode
{
    /// <summary>Prompt on the console; reject when stdin is not interactive.</summary>
    Ask,

    /// <summary>Reject every request.</summary>
    Never,

    /// <summary>Approve every request (unattended automation against the simulator only).</summary>
    Always,
}
