using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.CopilotStudio;

/// <summary>Copilot Studio's conversation API for published agents (services with <c>protocol: copilotstudio</c>).</summary>
public sealed class CopilotStudioModule : ISimulationModule
{
    public string Name => "copilotstudio";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.AddHandler(new CopilotStudioProtocolHandler(engine));
        engine.AddValidator(CopilotStudioProtocolHandler.Validate);
    }
}

/// <summary>
/// The API the Microsoft 365 Agents SDK's Copilot Studio client talks to
/// (<c>https://{environment}.environment.api.powerplatform.com</c>, token audience <c>https://api.powerplatform.com</c>;
/// contract read from microsoft/Agents-for-js <c>agents-copilotstudio-client</c>, see
/// <c>.tools/specs/copilot-studio-runtime.md</c>):
/// <list type="bullet">
/// <item><c>GET /copilotstudio/agents/{schema}/conversation-endpoints</c> → operation <c>discover</c></item>
/// <item><c>POST /copilotstudio/{dataverse-backed|prebuilt}/authenticated/bots/{schema}/conversations</c> → <c>startConversation</c></item>
/// <item><c>POST …/conversations/{conversationId}</c> with <c>{ activity }</c> → <c>executeTurn</c></item>
/// </list>
/// Each operation is a DSL program of the service (<c>operations:</c>) that sees <c>agentSchema</c>, <c>agentKind</c>,
/// <c>conversationId</c>, <c>activity</c>, <c>query</c> and <c>environmentHost</c>, with the service's own store as root.
/// A conversation operation returns <c>{ conversationId, activities: [...] }</c>; this handler writes it the way the
/// service streams it: server-sent events <c>event: activity</c> / <c>data: {Activity}</c>, closed by <c>event: end</c>,
/// with the conversation id in <c>x-ms-conversationid</c>.
/// </summary>
public sealed class CopilotStudioProtocolHandler(SimulationEngine engine) : IProtocolHandler
{
    public static readonly IReadOnlySet<string> Operations = new HashSet<string>(StringComparer.Ordinal) { "discover", "startConversation", "executeTurn" };

    public string Name => "copilotstudio";

    public int Priority => 50;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Service(request) is not null;
    }

    public async ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var service = Service(request)!;
        var segments = request.Uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (Route(request.Method, segments) is not { } matched)
        {
            return Error(HttpStatusCode.NotFound, "NotFound", $"Copilot Studio does not serve {request.Method} {request.Uri.AbsolutePath}.");
        }

        if (string.IsNullOrWhiteSpace(request.Header("Authorization")) && engine.RequiresToken(service))
        {
            return engine.MissingToken(service);
        }

        if (!engine.TryAuthenticate(request, service, out var caller, out var denied))
        {
            return denied;
        }

        JsonNode? body = null;
        if (!string.IsNullOrWhiteSpace(request.Body))
        {
            try
            {
                body = JsonNode.Parse(request.Body);
            }
            catch (JsonException ex)
            {
                return Error(HttpStatusCode.BadRequest, "BadRequest", $"Invalid JSON: {ex.Message}");
            }
        }

        if (OperationProgram(service, matched.Operation) is not { } program)
        {
            return Error(HttpStatusCode.NotImplemented, "NotImplemented", $"'{matched.Operation}' is not simulated.");
        }

        var version = service.Versions.FirstOrDefault();
        var operation = new OperationContext
        {
            Engine = engine,
            Service = service,
            Method = request.Method,
            Uri = request.Uri,
            Body = body,
            Caller = caller,
            Version = version,
            ServiceRoot = $"https://{request.Uri.Authority}",
            Partition = GraphJson.AsBool(service.Raw["partitionByHost"]) == true ? request.Uri.Host.ToLowerInvariant() : null,
            Cancellation = cancellationToken,
        };
        var query = new JsonObject();
        foreach (var pair in request.Uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            query[Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq])] = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }

        var scope = operation.CreateScope()
            .Set("operation", matched.Operation)
            .Set("agentSchema", matched.Schema)
            .Set("agentKind", matched.Kind)
            .Set("conversationId", matched.ConversationId)
            .Set("activity", body?["activity"]?.DeepClone())
            .Set("environmentHost", request.Uri.Host.ToLowerInvariant())
            .Set("query", query);
        var outcome = await engine.Programs.GetOrCompile(program, ProgramPath(service, matched.Operation))(
            new StepContext { Engine = engine, Operation = operation, Scope = scope }).ConfigureAwait(false);
        var answer = outcome.Halted;
        engine.Log?.Invoke($"copilotstudio {matched.Operation} [{matched.Schema}] {matched.ConversationId} -> {(int)(answer?.StatusCode ?? HttpStatusCode.OK)}");
        if (answer is null)
        {
            return GraphResult.Json(HttpStatusCode.OK, null);
        }

        if (!answer.IsSuccess)
        {
            return answer.Body?["error"] is JsonObject
                ? answer
                : Error(answer.StatusCode, "Error", answer.Text ?? $"HTTP {(int)answer.StatusCode}");
        }

        // A conversation turn: the activities as a stream of server-sent events.
        if (answer.Body is JsonObject turn && turn["activities"] is JsonArray activities)
        {
            var stream = new StringBuilder();
            foreach (var activity in activities)
            {
                stream.Append("event: activity\n").Append("data: ").Append(GraphJson.Serialize(activity)).Append("\n\n");
            }

            stream.Append("event: end\ndata: \"end\"\n\n");
            var streamed = GraphResult.Content(HttpStatusCode.OK, stream.ToString(), "text/event-stream");
            return GraphJson.AsString(turn["conversationId"]) is { Length: > 0 } id ? streamed.WithHeader("x-ms-conversationid", id) : streamed;
        }

        return answer;
    }

    private sealed record Matched(string Operation, string Schema, string? Kind = null, string? ConversationId = null);

    private static Matched? Route(string method, string[] s) => (method, s) switch
    {
        ("GET", ["copilotstudio", "agents", var schema, "conversation-endpoints"]) => new("discover", schema),
        ("POST", ["copilotstudio", "dataverse-backed" or "prebuilt", "authenticated", "bots", var schema, "conversations"]) => new("startConversation", schema, s[1]),
        ("POST", ["copilotstudio", "dataverse-backed" or "prebuilt", "authenticated", "bots", var schema, "conversations", var id]) => new("executeTurn", schema, s[1], id),
        _ => null,
    };

    private static GraphResult Error(HttpStatusCode status, string code, string message) =>
        GraphResult.Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    private static JsonNode? OperationProgram(ServiceDefinition service, string operation) =>
        service.Raw["operations"]?[operation] is JsonObject { } op && op.ContainsKey("steps") ? op["steps"] : service.Raw["operations"]?[operation];

    private static string ProgramPath(ServiceDefinition service, string operation) => $"services.{service.Name}.operations.{operation}";

    private ServiceDefinition? Service(SimRequest request) =>
        engine.Model.FindService(request.Uri) is { } service && service.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) ? service : null;

    /// <summary>Load-time checks: known operation names, every program compiles.</summary>
    internal static Validation<Unit> Validate(SimulationEngine engine) =>
        Validation.Combine(engine.Model.Services.Values
            .Where(s => s.Protocol.Equals("copilotstudio", StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => (s.Raw["operations"] as JsonObject ?? []).Select(op => Validation.Combine(
                Validation.Check(Operations.Contains(op.Key), ProgramPath(s, op.Key), $"Unknown Copilot Studio operation '{op.Key}'. Known: {string.Join(", ", Operations.Order(StringComparer.Ordinal))}."),
                engine.Programs.Compile(OperationProgram(s, op.Key), ProgramPath(s, op.Key)).Map(static _ => Unit.Value)))));
}
