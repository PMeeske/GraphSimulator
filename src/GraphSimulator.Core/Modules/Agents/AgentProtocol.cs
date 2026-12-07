using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Agents;

/// <summary>Shared plumbing for JSON-RPC agent protocols (MCP, A2A): auth challenge, OBO caller, DSL program runs.</summary>
internal static class AgentProtocol
{
    public const string ParseError = "-32700";
    public const string InvalidRequest = "-32600";
    public const string MethodNotFound = "-32601";
    public const string InvalidParams = "-32602";

    public static JsonObject RpcResult(JsonNode? id, JsonNode? result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result,
    };

    public static JsonObject RpcError(JsonNode? id, string code, string message, JsonNode? data = null)
    {
        var error = new JsonObject { ["code"] = int.Parse(code, System.Globalization.CultureInfo.InvariantCulture), ["message"] = message };
        if (data is not null)
        {
            error["data"] = data;
        }

        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }

    /// <summary>RFC 9728 protected resource metadata for the service host.</summary>
    public static GraphResult ProtectedResourceMetadata(SimulationEngine engine, ServiceDefinition service, SimRequest request)
    {
        var resource = service.Audiences.FirstOrDefault() ?? $"https://{request.Uri.Host}";
        var scopes = (service.Raw["scopesSupported"] as JsonArray)?.DeepClone() ?? new JsonArray($"{resource}/.default");
        return GraphResult.Ok(new JsonObject
        {
            ["resource"] = resource,
            ["authorization_servers"] = new JsonArray($"https://login.microsoftonline.com/{engine.Model.Tenant.Id}/v2.0"),
            ["scopes_supported"] = scopes,
            ["bearer_methods_supported"] = new JsonArray("header"),
        });
    }

    /// <summary>Authenticates; adds the MCP/RFC 9728 <c>WWW-Authenticate</c> challenge to 401s. Delegated tokens only when required.</summary>
    public static Result<CallerContext> Authenticate(SimulationEngine engine, SimRequest request, ServiceDefinition service) =>
        ProtocolPipeline.Authenticate(engine, request, service)
            .Bind(caller => caller.IsAppOnly && (GraphJson.AsBool(service.Raw["delegatedOnly"]) ?? false)
                ? Result.Halt<CallerContext>(GraphErrors.Forbidden("Forbidden", $"The '{service.Name}' service only accepts delegated (user) tokens."))
                : Result.Ok(caller))
            .Match(static c => Result.Ok(c), error =>
            {
                if (error.StatusCode == HttpStatusCode.Unauthorized)
                {
                    error.WithHeader("WWW-Authenticate",
                        $"Bearer resource_metadata=\"https://{request.Uri.Host}/.well-known/oauth-protected-resource\", error=\"invalid_token\"");
                }

                return Result.Halt<CallerContext>(error);
            });

    /// <summary>
    /// On-behalf-of identity used for downstream calls (e.g. Work IQ → Microsoft Graph): same user, the delegated
    /// scopes configured in <c>services.{name}.obo.scopes</c> (consented permissions of the agent's app).
    /// </summary>
    public static CallerContext OnBehalfOf(CallerContext caller, ServiceDefinition service)
    {
        if (service.Raw["obo"]?["scopes"] is not JsonArray scopes || caller.BypassPermissionChecks)
        {
            return caller;
        }

        return new CallerContext
        {
            ObjectId = caller.ObjectId,
            UserPrincipalName = caller.UserPrincipalName,
            DisplayName = caller.DisplayName,
            TenantId = caller.TenantId,
            AppId = caller.AppId,
            Audience = "https://graph.microsoft.com",
            Issuer = caller.Issuer,
            Scopes = new HashSet<string>(scopes.Select(GraphJson.ToText), StringComparer.OrdinalIgnoreCase),
            Roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ExpiresOn = caller.ExpiresOn,
            IsAppOnly = false,
        };
    }

    public static OperationContext Operation(
        SimulationEngine engine, ServiceDefinition service, SimRequest request, CallerContext caller, JsonNode? body, CancellationToken cancellationToken) => new()
    {
        Engine = engine,
        Service = service,
        Method = request.Method,
        Uri = request.Uri,
        Body = body,
        Caller = caller,
        ServiceRoot = $"{request.Uri.Scheme}://{request.Uri.Authority}{(service.BasePath is { } basePath ? "/" + basePath : string.Empty)}",
        Cancellation = cancellationToken,
    };

    /// <summary>
    /// Runs a DSL program. A <c>return</c>/<c>respond</c> halt with 2xx is the program's value; a halt with an error
    /// status is a failure; completing without halting yields <c>null</c>.
    /// </summary>
    public static async ValueTask<(bool Ok, JsonNode? Value, GraphResult? Error)> RunAsync(
        SimulationEngine engine, OperationContext operation, JsonNode? program, string path, IEnumerable<KeyValuePair<string, JsonNode?>> variables)
    {
        var scope = operation.CreateScope();
        foreach (var (name, initial) in variables)
        {
            scope.Set(name, initial);
        }

        var result = await engine.Programs.GetOrCompile(program, path)(new StepContext { Engine = engine, Operation = operation, Scope = scope }).ConfigureAwait(false);
        if (result.Halted is not { } halted)
        {
            return (true, null, null);
        }

        if (!halted.IsSuccess)
        {
            return (false, null, halted);
        }

        var value = halted.Body is JsonObject obj && obj.Count == 1 && obj.ContainsKey("value") ? obj["value"]?.DeepClone() : halted.Body?.DeepClone();
        return (true, value ?? (halted.Text is null ? null : JsonValue.Create(halted.Text)), null);
    }

    public static string ErrorMessage(GraphResult error) =>
        GraphJson.AsString(error.Body?["error"]?["message"]) ?? error.Text ?? $"HTTP {(int)error.StatusCode}";
}
