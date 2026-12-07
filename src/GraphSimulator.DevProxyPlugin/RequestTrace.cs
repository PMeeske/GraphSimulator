using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.DevProxyPlugin;

/// <summary>
/// Append-only JSON-lines trace of simulated requests: which routes a real client uses, what it sent, what it got.
/// Credentials are kept out of the file by name: <c>Authorization</c> and <c>Cookie</c> headers, token-endpoint bodies,
/// and the value of every header, query parameter, form field or JSON property that <see cref="SecretRedaction"/>
/// takes for a secret (a connection's <c>api_key</c>, an <c>AccessToken</c> in a body, a SAS <c>sig</c>, the
/// <c>value</c> of a <c>/secrets/{name}</c> or <c>/listKeys</c> answer).
/// </summary>
internal sealed class RequestTrace(string path) : IDisposable
{
    private const int MaxBody = 4000;
    private static readonly HashSet<string> Secret = new(StringComparer.OrdinalIgnoreCase) { "Authorization", "Cookie", "Proxy-Authorization" };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Path { get; } = path;

    public async Task WriteAsync(SimRequest request, GraphResult result, CancellationToken cancellationToken)
    {
        var headers = new JsonObject();
        foreach (var (name, value) in request.Headers.Where(h => !Secret.Contains(h.Key) && !SecretRedaction.IsSecretName(h.Key)))
        {
            headers[name] = value;
        }

        var isTokenEndpoint = request.Uri.AbsolutePath.EndsWith("/token", StringComparison.OrdinalIgnoreCase);
        var line = new JsonObject
        {
            ["time"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["method"] = request.Method,
            ["url"] = SecretRedaction.Url(request.Uri),
            ["status"] = (int)result.StatusCode,
            ["notSimulated"] = result.IsRouteNotImplemented,
            ["requestHeaders"] = headers,
            ["request"] = isTokenEndpoint ? "(omitted: token request)" : Truncate(SecretRedaction.Body(request.Body, request.Uri)),
            ["response"] = isTokenEndpoint ? "(omitted: token response)" : Truncate(SecretRedaction.Body(result.HasBody ? result.SerializeBody() : null, request.Uri)),
        };

        var bytes = Encoding.UTF8.GetBytes(line.ToJsonString() + "\n");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static string? Truncate(string? text) => text is null || text.Length <= MaxBody ? text : text[..MaxBody] + "…";
}
