using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Copilot;

/// <summary>
/// OpenAI-compatible chat-completions client (Ollama's <c>/v1/chat/completions</c>, Azure OpenAI, OpenAI) used to
/// synthesize grounded answers. Disabled by default; configure <c>copilot.llm</c> or the environment variables
/// <c>GRAPHSIM_LLM_ENABLED</c>, <c>GRAPHSIM_LLM_ENDPOINT</c>, <c>GRAPHSIM_LLM_MODEL</c>, <c>GRAPHSIM_LLM_API_KEY</c>.
/// Fully asynchronous. Failures and timeouts return null so callers fall back to extractive answers; cancellation by
/// the caller (client disconnected, proxy stopping) propagates as <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class LanguageModelClient : IDisposable
{
    private readonly HttpClient? _http;

    public LanguageModelClient(JsonObject? settings, Action<string>? log = null)
    {
        Log = log;
        Enabled = Env("GRAPHSIM_LLM_ENABLED") is { } flag ? flag is "1" or "true" : GraphJson.AsBool(settings?["enabled"]) ?? false;
        Endpoint = Env("GRAPHSIM_LLM_ENDPOINT") ?? GraphJson.AsString(settings?["endpoint"]) ?? "http://localhost:11434/v1/chat/completions";
        Model = Env("GRAPHSIM_LLM_MODEL") ?? GraphJson.AsString(settings?["model"]) ?? "llama3.2";
        Temperature = GraphJson.AsNumber(settings?["temperature"]) ?? 0.2;
        if (Enabled)
        {
            // Bypass any system proxy: inside Dev Proxy the plugin must not route its own LLM calls back through the proxy.
            _http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(GraphJson.AsNumber(settings?["timeoutSeconds"]) ?? 120),
            };
            var apiKey = Env("GRAPHSIM_LLM_API_KEY") ?? GraphJson.AsString(settings?["apiKey"]);
            if (!string.IsNullOrEmpty(apiKey))
            {
                _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                _http.DefaultRequestHeaders.Add("api-key", apiKey);
            }
        }
    }

    public bool Enabled { get; }

    public string Endpoint { get; }

    public string Model { get; }

    public double Temperature { get; }

    private Action<string>? Log { get; }

    /// <summary>Returns the assistant text, or null when disabled, unreachable, failing or timed out.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<string?> CompleteAsync(IEnumerable<(string Role, string Content)> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_http is null)
        {
            return null;
        }

        var payload = new JsonObject
        {
            ["model"] = Model,
            ["temperature"] = Temperature,
            ["stream"] = false,
            ["messages"] = new JsonArray([.. messages.Select(m => (JsonNode?)new JsonObject { ["role"] = m.Role, ["content"] = m.Content })]),
        };
        try
        {
            using var response = await _http.PostAsJsonAsync(Endpoint, payload, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Log?.Invoke($"LLM {Endpoint} returned {(int)response.StatusCode}; using extractive answer.");
                return null;
            }

            var body = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken).ConfigureAwait(false);
            return GraphJson.AsString(body?["choices"]?[0]?["message"]?["content"]);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout surfaces as a cancellation that the caller did not request.
            Log?.Invoke($"LLM {Endpoint} timed out ({ex.Message}); using extractive answer.");
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or NotSupportedException)
        {
            Log?.Invoke($"LLM {Endpoint} failed ({ex.GetType().Name}: {ex.Message}); using extractive answer.");
            return null;
        }
    }

    /// <summary>
    /// One chat-completions round with tools: <paramref name="messages"/> and <paramref name="tools"/> in the
    /// OpenAI wire format. Returns the assistant message (<c>content</c>, <c>tool_calls</c>), or null when disabled,
    /// unreachable, failing or timed out.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<JsonObject?> ChatAsync(JsonArray messages, JsonArray? tools, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_http is null)
        {
            return null;
        }

        var payload = new JsonObject
        {
            ["model"] = Model,
            ["temperature"] = Temperature,
            ["stream"] = false,
            ["messages"] = messages.DeepClone(),
        };
        if (tools is { Count: > 0 })
        {
            payload["tools"] = tools.DeepClone();
        }

        try
        {
            using var response = await _http.PostAsJsonAsync(Endpoint, payload, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Log?.Invoke($"LLM {Endpoint} returned {(int)response.StatusCode} for a chat with tools.");
                return null;
            }

            var body = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken).ConfigureAwait(false);
            return body?["choices"]?[0]?["message"]?.DeepClone() as JsonObject;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log?.Invoke($"LLM {Endpoint} timed out ({ex.Message}) in a chat with tools.");
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or NotSupportedException)
        {
            Log?.Invoke($"LLM {Endpoint} failed ({ex.GetType().Name}: {ex.Message}) in a chat with tools.");
            return null;
        }
    }

    public void Dispose() => _http?.Dispose();

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
