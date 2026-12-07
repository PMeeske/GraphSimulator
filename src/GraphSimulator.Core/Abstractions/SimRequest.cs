using GraphSimulator.Core.Auth;

namespace GraphSimulator.Core.Abstractions;

/// <summary>
/// Transport-neutral view of an intercepted request (Graph, ARM, Entra, Work IQ, ...).
/// The Dev Proxy plugin, tests and internal dispatch all map onto this record.
/// </summary>
public sealed record SimRequest(string Method, Uri Uri)
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Request headers (case-insensitive names).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = NoHeaders;

    public string? Body { get; init; }

    /// <summary>Raw request body bytes when the transport has them (binary uploads); <see cref="Body"/> is their text form.</summary>
    public byte[]? BodyBytes { get; init; }

    /// <summary>
    /// Pre-authenticated caller for internal dispatch (DSL <c>request</c> steps, Work IQ tool calls).
    /// When set, the Authorization header is not evaluated.
    /// </summary>
    public CallerContext? CallerOverride { get; init; }

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public static SimRequest Create(string method, string url, string? body = null, string? bearerToken = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (bearerToken is not null)
        {
            headers["Authorization"] = $"Bearer {bearerToken}";
        }

        if (body is not null)
        {
            headers["Content-Type"] = "application/json";
        }

        return new SimRequest(method.ToUpperInvariant(), new Uri(url)) { Headers = headers, Body = body };
    }
}
