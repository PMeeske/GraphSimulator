using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Http;

/// <summary>
/// The simulator's only way to call <i>out</i>: the DSL step
/// <code>
/// - http: { method: POST, url: "${endpoint}", headers: { Authorization: "${concat('Bearer ', token)}" }, body: "${activity}", timeoutSeconds: 15 }
///   as: delivery      # { ok, status, body, error }
/// </code>
/// used for the Teams channel (activities to bot messaging endpoints) and webhook-style notifications. Everything is
/// rendered from state first; the call itself runs with the store gate released, so the callee can call the simulator
/// back (a bot replying through the Bot Connector API) while the step is waiting. Failures never throw into the program:
/// they come back as <c>{ ok: false, status: 0, error }</c> for the DSL to handle.
/// <para>
/// Safety: only hosts in <c>settings.outbound.allowedHosts</c> are reachable (default: loopback only), redirects are
/// not followed, TLS is validated normally, responses are capped at 1 MiB, and only method, URL and status are logged.
/// </para>
/// </summary>
public sealed class OutboundHttpModule : ISimulationModule, IDisposable
{
    private const int MaxResponseBytes = 1 << 20;
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "::1", "[::1]"];
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = MaxResponseBytes,
    };

    private HashSet<string> _allowedHosts = new(LoopbackHosts, StringComparer.OrdinalIgnoreCase);

    // settings.outbound.tunnels: public https host -> local origin (loopback only), like a quick tunnel in front of a
    // local server: the call goes to the origin with the public Host header and X-Forwarded-Proto: https.
    private Dictionary<string, Uri> _tunnels = new(StringComparer.OrdinalIgnoreCase);
    private double _timeoutSeconds = 30;
    private bool _enabled = true;
    private Action<string>? _log;

    // Headers that belong to one connection and are never carried through a tunnel.
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Authorization", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Content-Length",
    };

    public string Name => "outbound-http";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var model = engine.Model;
        _enabled = GraphJson.AsBool(model.Setting("outbound.enabled")) ?? true;
        _timeoutSeconds = GraphJson.AsNumber(model.Setting("outbound.timeoutSeconds")) ?? 30;
        if (model.Setting("outbound.allowedHosts") is JsonArray hosts)
        {
            _allowedHosts = new HashSet<string>(hosts.Select(GraphJson.ToText), StringComparer.OrdinalIgnoreCase);
        }

        if (model.Setting("outbound.tunnels") is JsonObject tunnels)
        {
            foreach (var (publicHost, target) in tunnels)
            {
                if (!Uri.TryCreate(GraphJson.ToText(target), UriKind.Absolute, out var origin) || origin.Scheme is not ("http" or "https") ||
                    !LoopbackHosts.Contains(origin.Host, StringComparer.OrdinalIgnoreCase))
                {
                    throw new Dsl.DslException($"settings.outbound.tunnels.{publicHost}: the origin must be an http(s) URL on loopback (got '{GraphJson.ToText(target)}').");
                }

                _tunnels[publicHost] = origin;
            }
        }

        _log = message => engine.Log?.Invoke(message);
        engine.Steps.Register("http", HttpStep);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>True when <paramref name="host"/> is the public name of a tunnel (settings.outbound.tunnels).</summary>
    public bool IsTunnelHost(string host) => _enabled && _tunnels.ContainsKey(host);

    /// <summary>
    /// The inbound side of a tunnel: a client's request to the public name is carried to the loopback origin, the way a
    /// tunnel service does it (public Host header, X-Forwarded-Proto), and the origin's status, body and headers come back
    /// unchanged. Null when the host is not a tunnel. An origin that does not answer gives the 502 a tunnel gives.
    /// </summary>
    public async Task<GraphResult?> ForwardInboundAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_enabled || !_tunnels.TryGetValue(request.Uri.Host, out var origin))
        {
            return null;
        }

        var local = new UriBuilder(request.Uri) { Scheme = origin.Scheme, Host = origin.Host, Port = origin.Port }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_timeoutSeconds, 1, 300)));
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), local);
        if (request.BodyBytes is { Length: > 0 } bytes)
        {
            message.Content = new ByteArrayContent(bytes);
        }

        foreach (var (name, value) in request.Headers.Where(h => !HopByHop.Contains(h.Key)))
        {
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content?.Headers.TryAddWithoutValidation(name, value);
            }
        }

        message.Headers.Host = request.Uri.Authority;
        message.Headers.TryAddWithoutValidation("X-Forwarded-Proto", request.Uri.Scheme);

        GraphResult result;
        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var isText = mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);
            result = body.Length == 0
                ? GraphResult.Json(response.StatusCode, body: null)
                : isText
                    ? GraphResult.Content(response.StatusCode, Encoding.UTF8.GetString(body), contentType)
                    : GraphResult.Binary(response.StatusCode, body, contentType);
            foreach (var header in response.Headers.Where(h => !HopByHop.Contains(h.Key)))
            {
                result.WithHeader(header.Key, string.Join(", ", header.Value));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result = GraphResult.Content(System.Net.HttpStatusCode.GatewayTimeout, "The tunnel origin did not answer in time.", "text/plain");
        }
        catch (HttpRequestException ex)
        {
            result = GraphResult.Content(System.Net.HttpStatusCode.BadGateway, $"The tunnel origin is not reachable: {ex.Message}", "text/plain");
        }

        _log?.Invoke($"tunnel {request.Method} {request.Uri.GetLeftPart(UriPartial.Path)} -> {(int)result.StatusCode}");
        return result;
    }

    private Validation<StepArrow> HttpStep(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'url' (and optionally method, headers, body, timeoutSeconds)")
        from _ in Validation.Combine(
            Validation.Check(fields["url"] is not null, $"{spec.Path}.url", "'url' is required."),
            Validation.Check(fields["headers"] is null or JsonObject or JsonValue, $"{spec.Path}.headers", "'headers' must be a mapping."),
            compiler.CheckTemplate(fields, spec.Path))
        select (StepArrow)(context => SendStepAsync(context, spec, fields));

    private async ValueTask<Result<StepContext>> SendStepAsync(StepContext context, StepSpec spec, JsonObject fields)
    {
        // Render everything while the gate is held; the call itself only sees strings.
        var url = context.RenderText(fields["url"]);
        var method = fields["method"] is { } m ? context.RenderText(m).ToUpperInvariant() : "POST";
        var headers = (context.Render(fields["headers"]) as JsonObject)?
            .Where(h => h.Value is not null)
            .Select(h => KeyValuePair.Create(h.Key, GraphJson.ToText(h.Value)))
            .ToList() ?? [];
        var body = fields["body"] is { } b ? context.Render(b) : null;
        var timeout = GraphJson.AsNumber(context.Render(fields["timeoutSeconds"])) ?? _timeoutSeconds;

        JsonObject result;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            result = Failure($"Invalid URL '{url}'.");
        }
        else if (!_enabled)
        {
            result = Failure("Outbound calls are disabled (settings.outbound.enabled).");
        }
        else if (_tunnels.TryGetValue(uri.Host, out var origin))
        {
            var cancellation = context.Cancellation;
            var local = new UriBuilder(uri) { Scheme = origin.Scheme, Host = origin.Host, Port = origin.Port }.Uri;
            var forwarded = headers.Where(h => !h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                .Append(KeyValuePair.Create("Host", uri.Authority))
                .Append(KeyValuePair.Create("X-Forwarded-Proto", uri.Scheme))
                .ToList();
            result = await context.Engine.Gate.ReleasedAsync(() => SendAsync(method, local, forwarded, body, timeout, cancellation)).ConfigureAwait(false);
        }
        else if (!_allowedHosts.Contains(uri.Host) && !_allowedHosts.Contains(uri.IdnHost))
        {
            result = Failure($"Outbound calls to '{uri.Host}' are not allowed (settings.outbound.allowedHosts).");
        }
        else
        {
            var cancellation = context.Cancellation;
            result = await context.Engine.Gate.ReleasedAsync(() => SendAsync(method, uri, headers, body, timeout, cancellation)).ConfigureAwait(false);
        }

        context.Engine.Log?.Invoke($"http {method} {url} -> {GraphJson.ToText(result["status"])}{(result["error"] is { } error ? $" ({GraphJson.ToText(error)})" : string.Empty)}");
        context.Bind(spec, result);
        return Result.Ok(context);
    }

    private async Task<JsonObject> SendAsync(
        string method, Uri uri, List<KeyValuePair<string, string>> headers, JsonNode? body, double timeoutSeconds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)));
        using var message = new HttpRequestMessage(new HttpMethod(method), uri);
        var contentType = headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
        if (body is not null)
        {
            var text = body is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
            message.Content = new StringContent(
                text ?? body.ToJsonString(),
                Encoding.UTF8,
                (contentType ?? (text is not null ? "text/plain" : "application/json")).Split(';')[0].Trim());
        }

        foreach (var (name, value) in headers.Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
        {
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content?.Headers.TryAddWithoutValidation(name, value);
            }
        }

        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return new JsonObject
            {
                ["ok"] = response.IsSuccessStatusCode,
                ["status"] = (int)response.StatusCode,
                ["body"] = Parse(text),
                ["contentType"] = response.Content.Headers.ContentType?.MediaType,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure($"Timed out after {timeoutSeconds:0.#}s.");
        }
        catch (HttpRequestException ex)
        {
            return Failure(ex.HttpRequestError == HttpRequestError.ConnectionError ? $"Connection failed: {ex.Message}" : ex.Message);
        }
    }

    private static JsonNode? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static JsonObject Failure(string error) => new() { ["ok"] = false, ["status"] = 0, ["body"] = null, ["error"] = error };
}
