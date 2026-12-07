using System.Globalization;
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
/// Agent2Agent (A2A) JSON-RPC endpoint for any service declared with <c>protocol: a2a</c>. Speaks v1.0
/// (<c>A2A-Version: 1.0</c> header; <c>SendMessage</c>, <c>GetTask</c>, <c>CancelTask</c>) and v0.3
/// (<c>message/send</c>, <c>tasks/get</c>, <c>tasks/cancel</c>). The agent's behaviour is the DSL program
/// <c>services.{name}.agent.steps</c>, which sees <c>prompt</c>, <c>message</c>, <c>contextId</c> and <c>history</c>
/// and returns the answer text (or <c>{text, ...}</c>). The agent card is <c>services.{name}.agent.card</c>.
/// </summary>
public sealed class A2aProtocolHandler(SimulationEngine engine) : IProtocolHandler
{
    public string Name => "a2a";

    public int Priority => 50;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Service(request) is not null || CardService(request) is not null;
    }

    public ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CardService(request) is { } cardService)
        {
            return new(Card(cardService, request));
        }

        var service = Service(request)!;
        if (request.Method != "POST")
        {
            return new(GraphResult.Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", "A2A JSON-RPC requires POST."));
        }

        var v1 = request.Header("A2A-Version")?.StartsWith('1') ?? false;
        return (
            from caller in AgentProtocol.Authenticate(engine, request, service)
            from rpc in Parse(request)
            from response in DispatchAsync(request, service, caller, rpc, v1, cancellationToken)
            select response).Collapse();
    }

    private static Result<JsonObject> Parse(SimRequest request)
    {
        try
        {
            return JsonNode.Parse(request.Body ?? string.Empty) is JsonObject rpc && GraphJson.AsString(rpc["jsonrpc"]) == "2.0"
                ? Result.Ok(rpc)
                : Result.Halt<JsonObject>(Json(AgentProtocol.RpcError(null, AgentProtocol.InvalidRequest, "Invalid JSON-RPC 2.0 request.")));
        }
        catch (JsonException ex)
        {
            return Result.Halt<JsonObject>(Json(AgentProtocol.RpcError(null, AgentProtocol.ParseError, $"Parse error: {ex.Message}")));
        }
    }

    private async ValueTask<Result<GraphResult>> DispatchAsync(
        SimRequest request, ServiceDefinition service, CallerContext caller, JsonObject rpc, bool v1, CancellationToken cancellationToken)
    {
        var id = rpc["id"];
        var parameters = rpc["params"] as JsonObject ?? [];
        var method = GraphJson.AsString(rpc["method"]) ?? string.Empty;
        if (method is "SendMessage" or "message/send")
        {
            return Result.Ok(Json(await SendAsync(request, service, caller, id, parameters, v1 || method == "SendMessage", cancellationToken).ConfigureAwait(false)));
        }

        return Result.Ok(Json(method switch
        {
            "GetTask" or "tasks/get" => Get(service, caller, id, parameters),
            "CancelTask" or "tasks/cancel" => Cancel(service, caller, id, parameters),
            "SendStreamingMessage" or "message/stream" => AgentProtocol.RpcError(id, "-32004", "Streaming is not supported by this agent (capabilities.streaming = false)."),
            _ => AgentProtocol.RpcError(id, AgentProtocol.MethodNotFound, $"Method not found: {method}"),
        }));
    }

    private async ValueTask<JsonObject> SendAsync(
        SimRequest request, ServiceDefinition service, CallerContext caller, JsonNode? id, JsonObject parameters, bool v1, CancellationToken cancellationToken)
    {
        if (parameters["message"] is not JsonObject message)
        {
            return AgentProtocol.RpcError(id, AgentProtocol.InvalidParams, "params.message is required.");
        }

        var prompt = string.Join("\n", (message["parts"] as JsonArray ?? []).Select(p => GraphJson.AsString(p?["text"])).Where(t => t is not null));
        if (prompt.Length == 0)
        {
            return AgentProtocol.RpcError(id, "-32005", "Only text parts are supported (content type not supported).");
        }

        var contextId = GraphJson.AsString(message["contextId"]) ?? Guid.NewGuid().ToString();
        var store = $"a2a:{service.Name}/tasks";
        var history = new JsonArray([.. engine.Store.List(store)
            .Where(t => GraphJson.AsString(t["contextId"]) == contextId && GraphJson.AsString(t["_owner"]) == caller.ObjectId)
            .OrderBy(t => GraphJson.ToText(t["_created"]), StringComparer.Ordinal)
            .SelectMany(t => t["history"] as JsonArray ?? [])
            .Select(m => m?.DeepClone())]);

        var operation = AgentProtocol.Operation(engine, service, request, AgentProtocol.OnBehalfOf(caller, service), parameters, cancellationToken);
        var (ok, value, error) = await AgentProtocol.RunAsync(engine, operation, service.Raw["agent"]?["steps"], $"services.{service.Name}.agent.steps",
            [new("prompt", JsonValue.Create(prompt)), new("message", message.DeepClone()), new("contextId", JsonValue.Create(contextId)), new("history", history)])
            .ConfigureAwait(false);

        var taskId = Guid.NewGuid().ToString();
        var now = engine.Now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var text = ok ? (value is JsonObject obj ? GraphJson.AsString(obj["text"]) ?? GraphJson.Serialize(obj) : GraphJson.ToText(value)) : AgentProtocol.ErrorMessage(error!);
        var userMessage = (JsonObject)message.DeepClone();
        userMessage["contextId"] = contextId;
        userMessage["taskId"] = taskId;
        var agentMessage = new JsonObject
        {
            ["messageId"] = Guid.NewGuid().ToString(),
            ["role"] = v1 ? "ROLE_AGENT" : "agent",
            ["parts"] = new JsonArray(TextPart(text, v1)),
            ["contextId"] = contextId,
            ["taskId"] = taskId,
        };
        if (!v1)
        {
            agentMessage["kind"] = "message";
        }

        var task = new JsonObject
        {
            ["id"] = taskId,
            ["contextId"] = contextId,
            ["status"] = new JsonObject { ["state"] = State(ok ? "completed" : "failed", v1), ["timestamp"] = now },
            ["artifacts"] = ok
                ? new JsonArray(new JsonObject { ["artifactId"] = Guid.NewGuid().ToString(), ["name"] = "Answer", ["parts"] = new JsonArray(TextPart(text, v1)) })
                : new JsonArray(),
            ["history"] = new JsonArray(userMessage, agentMessage),
            ["_owner"] = caller.ObjectId,
            ["_created"] = now,
        };
        if (!ok)
        {
            ((JsonObject)task["status"]!)["message"] = agentMessage.DeepClone();
        }

        if (value is JsonObject metadata && metadata["metadata"] is JsonObject extra)
        {
            task["metadata"] = extra.DeepClone();
        }

        if (!v1)
        {
            task["kind"] = "task";
        }

        engine.Store.Put(store, taskId, task);
        var visible = GraphJson.PublicCopy(task);
        return AgentProtocol.RpcResult(id, v1 ? new JsonObject { ["task"] = visible } : visible);
    }

    private JsonObject Get(ServiceDefinition service, CallerContext caller, JsonNode? id, JsonObject parameters)
    {
        var task = FindTask(service, caller, parameters);
        if (task is null)
        {
            return AgentProtocol.RpcError(id, "-32001", "Task not found.");
        }

        return AgentProtocol.RpcResult(id, GraphJson.PublicCopy(task));
    }

    private JsonObject Cancel(ServiceDefinition service, CallerContext caller, JsonNode? id, JsonObject parameters) =>
        FindTask(service, caller, parameters) is null
            ? AgentProtocol.RpcError(id, "-32001", "Task not found.")
            : AgentProtocol.RpcError(id, "-32002", "Task cannot be canceled: it is already in a terminal state.");

    private JsonObject? FindTask(ServiceDefinition service, CallerContext caller, JsonObject parameters)
    {
        var taskId = GraphJson.AsString(parameters["id"]) ?? GraphJson.AsString(parameters["name"])?.Split('/')[^1];
        var task = taskId is null ? null : engine.Store.Get($"a2a:{service.Name}/tasks", taskId);
        return task is not null && GraphJson.AsString(task["_owner"]) == caller.ObjectId ? task : null;
    }

    private GraphResult Card(ServiceDefinition service, SimRequest request)
    {
        var operation = engine.SystemOperation(service);
        var card = Dsl.Template.Render(service.Raw["agent"]?["card"] ?? new JsonObject(), operation.CreateEvalContext(operation.CreateScope())) as JsonObject ?? [];
        var url = $"https://{request.Uri.Host}/{service.BasePath}/";
        card["url"] ??= url;
        card["preferredTransport"] ??= "JSONRPC";
        card["protocolVersion"] ??= "0.3.0";
        card["supportedInterfaces"] ??= new JsonArray(new JsonObject { ["url"] = url, ["protocolBinding"] = "JSONRPC", ["protocolVersion"] = "1.0" });
        card["capabilities"] ??= new JsonObject { ["streaming"] = false, ["pushNotifications"] = false };
        card["defaultInputModes"] ??= new JsonArray("text/plain");
        card["defaultOutputModes"] ??= new JsonArray("text/plain");
        card["securitySchemes"] ??= new JsonObject
        {
            ["entra"] = new JsonObject
            {
                ["type"] = "oauth2",
                ["flows"] = new JsonObject
                {
                    ["authorizationCode"] = new JsonObject
                    {
                        ["authorizationUrl"] = $"https://login.microsoftonline.com/{engine.Model.Tenant.Id}/oauth2/v2.0/authorize",
                        ["tokenUrl"] = $"https://login.microsoftonline.com/{engine.Model.Tenant.Id}/oauth2/v2.0/token",
                        ["scopes"] = new JsonObject(),
                    },
                },
            },
        };
        return GraphResult.Ok(card);
    }

    private static JsonObject TextPart(string text, bool v1) => v1
        ? new JsonObject { ["text"] = text }
        : new JsonObject { ["kind"] = "text", ["text"] = text };

    private static string State(string state, bool v1) => v1 ? $"TASK_STATE_{state.ToUpperInvariant()}" : state;

    private ServiceDefinition? Service(SimRequest request) =>
        engine.Model.FindService(request.Uri) is { } service && service.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) &&
        !request.Uri.AbsolutePath.Contains("/.well-known/", StringComparison.OrdinalIgnoreCase)
            ? service
            : null;

    /// <summary>GET <c>/.well-known/agent-card.json</c> (host root or under the base path).</summary>
    private ServiceDefinition? CardService(SimRequest request)
    {
        if (request.Method != "GET" || !request.Uri.AbsolutePath.EndsWith("/.well-known/agent-card.json", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var prefix = request.Uri.AbsolutePath[..^"/.well-known/agent-card.json".Length].Trim('/');
        return engine.Model.Services.Values.FirstOrDefault(s =>
            s.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) && s.MatchesHost(request.Uri.Host) &&
            (prefix.Length == 0 || string.Equals(s.BasePath, prefix, StringComparison.OrdinalIgnoreCase)));
    }

    private static GraphResult Json(JsonNode body) => GraphResult.Json(HttpStatusCode.OK, body).WithHeader("Content-Type", "application/json");

    internal static Validation<Unit> Validate(SimulationEngine engine) =>
        Validation.Combine(engine.Model.Services.Values
            .Where(s => s.Protocol.Equals("a2a", StringComparison.OrdinalIgnoreCase))
            .Select(s => Validation.Combine(
                Validation.Check(s.Raw["agent"]?["steps"] is not null, $"services.{s.Name}.agent.steps", "An A2A service needs an agent program."),
                engine.Programs.Compile(s.Raw["agent"]?["steps"], $"services.{s.Name}.agent.steps").Map(static _ => Unit.Value),
                engine.Programs.CheckTemplate(s.Raw["agent"]?["card"], $"services.{s.Name}.agent.card"))));
}

/// <summary>Registers the MCP and A2A protocol handlers (used by the Work IQ pack, usable for any agent).</summary>
public sealed class AgentsModule : ISimulationModule
{
    public string Name => "agents";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.AddHandler(new McpProtocolHandler(engine));
        engine.AddHandler(new A2aProtocolHandler(engine));
        engine.AddValidator(McpProtocolHandler.Validate);
        engine.AddValidator(A2aProtocolHandler.Validate);

        // Introspection for agent tools (Work IQ get_schema / search_paths), driven by the model itself.
        engine.Functions.Register("apipaths", (_, a) =>
        {
            var filter = GraphJson.ToText(a.ElementAtOrDefault(0));
            var service = engine.Model.Services.GetValueOrDefault(a.Length > 1 ? GraphJson.ToText(a[1]) : "graph");
            var paths = new List<string>();
            foreach (var resource in service?.Resources.Values ?? [])
            {
                CollectPaths(resource, string.Empty, paths, 0);
            }

            return new JsonArray([.. paths
                .Where(p => filter.Length == 0 || p.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(p => (JsonNode?)p)]);
        });
        engine.Functions.Register("schemaof", (c, a) =>
        {
            if (c.Host is not { } host)
            {
                return null;
            }

            var graph = engine.Model.Services.GetValueOrDefault("graph");
            var operation = graph is null ? host.Operation : host.Operation.Derive(graph, method: "GET");
            var (target, _) = engine.Resolver.Resolve(operation, GraphJson.ToText(a.ElementAtOrDefault(0)).Split('?')[0]);
            if (target?.Type is not { } type)
            {
                return null;
            }

            var properties = new JsonObject();
            foreach (var property in type.Properties.Values)
            {
                var spec = new JsonObject { ["type"] = property.Type, ["readOnly"] = property.ReadOnly, ["required"] = property.Required };
                if (property.Enum.Count > 0)
                {
                    spec["enum"] = new JsonArray([.. property.Enum.Select(e => (JsonNode?)e)]);
                }

                properties[property.Name] = spec;
            }

            return new JsonObject
            {
                ["path"] = GraphJson.ToText(a.ElementAtOrDefault(0)),
                ["entityType"] = type.ODataType?.TrimStart('#') ?? type.Name,
                ["isCollection"] = !target.IsEntity,
                ["openType"] = type.Open,
                ["properties"] = properties,
            };
        });
    }

    private static void CollectPaths(Model.ResourceDefinition resource, string prefix, List<string> paths, int depth)
    {
        if (depth > 8 || resource.Kind == Model.ResourceKind.Alias && depth > 0)
        {
            return;
        }

        var path = $"{prefix}/{resource.Name}";
        paths.Add(path);
        if (resource.Kind == Model.ResourceKind.Collection)
        {
            var itemPath = $"{path}/{{{resource.Name.TrimEnd('s')}-id}}";
            paths.Add(itemPath);
            foreach (var child in resource.Children.Values)
            {
                CollectPaths(child, itemPath, paths, depth + 1);
            }

            foreach (var child in resource.CollectionChildren.Values)
            {
                CollectPaths(child, path, paths, depth + 1);
            }

            return;
        }

        foreach (var child in resource.Children.Values)
        {
            CollectPaths(child, path, paths, depth + 1);
        }
    }
}
