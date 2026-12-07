using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Agents;

/// <summary>
/// Model Context Protocol server (Streamable HTTP transport, JSON responses) for any service declared with
/// <c>protocol: mcp</c>. Tools are declared in YAML under <c>services.{name}.tools.{tool}</c> with
/// <c>description</c>, <c>inputSchema</c> and a DSL program (<c>steps</c>) that sees <c>args</c> and returns
/// its result with <c>return</c>. Downstream calls made by the program (<c>request</c> steps) run on behalf of
/// the user with the service's <c>obo.scopes</c>.
/// </summary>
public sealed class McpProtocolHandler(SimulationEngine engine) : IProtocolHandler
{
    private static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    public string Name => "mcp";

    public int Priority => 50;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Service(request) is not null || ProtectedResource(request) is not null;
    }

    public ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ProtectedResource(request) is { } protectedService)
        {
            return new(AgentProtocol.ProtectedResourceMetadata(engine, protectedService, request));
        }

        var service = Service(request)!;
        return request.Method switch
        {
            "POST" => PostAsync(request, service, cancellationToken),
            "DELETE" => new(GraphResult.Json(HttpStatusCode.OK, null)),
            _ => new(GraphResult.Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", "This MCP server does not offer an SSE stream; use POST.")
                .WithHeader("Allow", "POST, DELETE")),
        };
    }

    private ValueTask<GraphResult> PostAsync(SimRequest request, ServiceDefinition service, CancellationToken cancellationToken) =>
        (from caller in AgentProtocol.Authenticate(engine, request, service)
         from body in ParseBody(request)
         from response in DispatchAsync(request, service, caller, body, cancellationToken)
         select response).Collapse();

    private static Result<JsonNode> ParseBody(SimRequest request)
    {
        try
        {
            return JsonNode.Parse(request.Body ?? string.Empty) is { } node
                ? Result.Ok(node)
                : Result.Halt<JsonNode>(Rpc(AgentProtocol.RpcError(null, AgentProtocol.InvalidRequest, "Empty request.")));
        }
        catch (JsonException ex)
        {
            return Result.Halt<JsonNode>(Rpc(AgentProtocol.RpcError(null, AgentProtocol.ParseError, $"Parse error: {ex.Message}")));
        }
    }

    // JSON-RPC batches are processed in order on this call flow (never concurrently: forks would share the store gate).
    private async ValueTask<Result<GraphResult>> DispatchAsync(SimRequest request, ServiceDefinition service, CallerContext caller, JsonNode body, CancellationToken cancellationToken)
    {
        string? session = null;
        if (body is JsonArray batch)
        {
            var responses = new JsonArray();
            foreach (var message in batch)
            {
                var (response, started) = await MessageAsync(request, service, caller, message, cancellationToken).ConfigureAwait(false);
                session ??= started;
                if (response is not null)
                {
                    responses.Add(response);
                }
            }

            return Result.Ok(responses.Count == 0 ? GraphResult.Accepted() : Rpc(responses, session));
        }

        var (single, newSession) = await MessageAsync(request, service, caller, body, cancellationToken).ConfigureAwait(false);
        return Result.Ok(single is null ? GraphResult.Accepted() : Rpc(single, newSession));
    }

    /// <summary>One JSON-RPC message → its response (null for notifications) and the session id it started, if any.</summary>
    private async ValueTask<(JsonObject? Response, string? Session)> MessageAsync(
        SimRequest request, ServiceDefinition service, CallerContext caller, JsonNode? message, CancellationToken cancellationToken)
    {
        if (message is not JsonObject rpc || GraphJson.AsString(rpc["jsonrpc"]) != "2.0" || GraphJson.AsString(rpc["method"]) is not { } method)
        {
            return (AgentProtocol.RpcError(message?["id"], AgentProtocol.InvalidRequest, "Invalid JSON-RPC 2.0 request."), null);
        }

        var id = rpc["id"];
        if (id is null)
        {
            return (null, null); // notification (notifications/initialized, notifications/cancelled, ...)
        }

        var parameters = rpc["params"] as JsonObject ?? [];
        switch (method)
        {
            case "initialize":
                var session = Guid.NewGuid().ToString("N");
                var requested = GraphJson.AsString(parameters["protocolVersion"]);
                return (AgentProtocol.RpcResult(id, new JsonObject
                {
                    ["protocolVersion"] = SupportedVersions.Contains(requested) ? requested : SupportedVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = GraphJson.AsString(service.Raw["serverName"]) ?? service.Name,
                        ["version"] = GraphJson.AsString(service.Raw["serverVersion"]) ?? "1.0.0",
                    },
                    ["instructions"] = service.Raw["instructions"]?.DeepClone(),
                }), session);
            case "ping":
                return (AgentProtocol.RpcResult(id, new JsonObject()), null);
            case "tools/list":
                return (AgentProtocol.RpcResult(id, new JsonObject { ["tools"] = new JsonArray([.. Tools(service).Select(t => (JsonNode?)Describe(t.Key, t.Value))]) }), null);
            case "tools/call":
                return (await CallToolAsync(request, service, caller, id, parameters, cancellationToken).ConfigureAwait(false), null);
            case "resources/list":
                return (AgentProtocol.RpcResult(id, new JsonObject { ["resources"] = new JsonArray() }), null);
            case "prompts/list":
                return (AgentProtocol.RpcResult(id, new JsonObject { ["prompts"] = new JsonArray() }), null);
            default:
                return (AgentProtocol.RpcError(id, AgentProtocol.MethodNotFound, $"Method not found: {method}"), null);
        }
    }

    private async ValueTask<JsonObject> CallToolAsync(
        SimRequest request, ServiceDefinition service, CallerContext caller, JsonNode id, JsonObject parameters, CancellationToken cancellationToken)
    {
        var name = GraphJson.AsString(parameters["name"]) ?? string.Empty;
        var tool = Tools(service).FirstOrDefault(t => t.Key.Equals(name, StringComparison.Ordinal));
        if (tool.Value is null)
        {
            return AgentProtocol.RpcError(id, AgentProtocol.InvalidParams, $"Unknown tool: {name}");
        }

        var args = parameters["arguments"] as JsonObject ?? [];
        var missing = (tool.Value["inputSchema"]?["required"] as JsonArray ?? []).Select(GraphJson.ToText).Where(r => args[r] is null).ToList();
        if (missing.Count > 0)
        {
            return AgentProtocol.RpcResult(id, ToolError($"Missing required argument(s): {string.Join(", ", missing)}."));
        }

        var operation = AgentProtocol.Operation(engine, service, request, AgentProtocol.OnBehalfOf(caller, service), args, cancellationToken);
        var (ok, value, error) = await AgentProtocol.RunAsync(engine, operation, tool.Value["steps"], $"services.{service.Name}.tools.{name}.steps",
            [new("args", args.DeepClone()), new("tool", JsonValue.Create(name))]).ConfigureAwait(false);
        if (!ok)
        {
            return AgentProtocol.RpcResult(id, ToolError(AgentProtocol.ErrorMessage(error!), error!.Body));
        }

        var text = value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : GraphJson.Serialize(value);
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = false,
        };
        if (value is JsonObject structured)
        {
            result["structuredContent"] = structured.DeepClone();
        }

        return AgentProtocol.RpcResult(id, result);
    }

    private static JsonObject ToolError(string message, JsonNode? detail = null)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
            ["isError"] = true,
        };
        if (detail is not null)
        {
            result["structuredContent"] = detail.DeepClone();
        }

        return result;
    }

    private static JsonObject Describe(string name, JsonObject tool)
    {
        var description = new JsonObject
        {
            ["name"] = name,
            ["description"] = tool["description"]?.DeepClone() ?? name,
            ["inputSchema"] = tool["inputSchema"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        };
        if (tool["annotations"] is { } annotations)
        {
            description["annotations"] = annotations.DeepClone();
        }

        if (tool["title"] is { } title)
        {
            description["title"] = title.DeepClone();
        }

        return description;
    }

    private static IEnumerable<KeyValuePair<string, JsonObject>> Tools(ServiceDefinition service) =>
        (service.Raw["tools"] as JsonObject ?? []).Where(t => t.Value is JsonObject).Select(t => KeyValuePair.Create(t.Key, (JsonObject)t.Value!));

    private ServiceDefinition? Service(SimRequest request) =>
        engine.Model.FindService(request.Uri) is { } service && service.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) ? service : null;

    /// <summary><c>/.well-known/oauth-protected-resource[/{basePath}]</c> on the host of an MCP service.</summary>
    private ServiceDefinition? ProtectedResource(SimRequest request)
    {
        const string Prefix = "/.well-known/oauth-protected-resource";
        if (request.Method != "GET" || !request.Uri.AbsolutePath.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var suffix = request.Uri.AbsolutePath[Prefix.Length..].Trim('/');
        return engine.Model.Services.Values.FirstOrDefault(s =>
            s.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) && s.MatchesHost(request.Uri.Host) &&
            (suffix.Length == 0 || string.Equals(s.BasePath, suffix, StringComparison.OrdinalIgnoreCase)));
    }

    private static GraphResult Rpc(JsonNode body, string? session = null)
    {
        var result = GraphResult.Json(HttpStatusCode.OK, body).WithHeader("Content-Type", "application/json");
        return session is null ? result : result.WithHeader("Mcp-Session-Id", session);
    }

    /// <summary>Load-time validation of every tool's program and schema.</summary>
    internal static Validation<Unit> Validate(SimulationEngine engine) =>
        Validation.Combine(engine.Model.Services.Values
            .Where(s => s.Protocol.Equals("mcp", StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => Tools(s).Select(t => Validation.Combine(
                engine.Programs.Compile(t.Value["steps"], $"services.{s.Name}.tools.{t.Key}.steps").Map(static _ => Unit.Value),
                Validation.Check(t.Value["inputSchema"] is null or JsonObject, $"services.{s.Name}.tools.{t.Key}.inputSchema", "inputSchema must be a JSON schema object.")))));
}
