using System.Text.Json.Nodes;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Parsing;

namespace GraphSimulator.Core;

/// <summary>Per-request context shared by the parser, visitors, DSL steps and writers.</summary>
public sealed class OperationContext
{
    private JsonObject? _callerJson;

    public required SimulationEngine Engine { get; init; }

    public required ServiceDefinition Service { get; init; }

    public required string Method { get; init; }

    public required Uri Uri { get; init; }

    public ODataQueryOptions Query { get; init; } = ODataQueryOptions.Empty;

    public JsonNode? Body { get; init; }

    /// <summary>Raw request body text (media uploads, form posts).</summary>
    public string? RawBody { get; init; }

    /// <summary>Raw request body bytes, when the transport supplied them (binary media uploads).</summary>
    public byte[]? RawBodyBytes { get; init; }

    /// <summary>
    /// Properties hidden from this caller's responses because the permission that granted access is a restricted one
    /// (a permission set's <c>restrict:</c>, e.g. Mail.ReadBasic hides the body). Set at authorization.
    /// </summary>
    public PropertyRestriction? Restriction { get; set; }

    private HashSet<string>? _ignoredQueryOptions;

    /// <summary>Marks a system query option as ignored for this request (the DSL <c>ignoreQuery</c> step).</summary>
    public void IgnoreQueryOption(string name) =>
        (_ignoredQueryOptions ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(name.TrimStart('$'));

    /// <summary>True when a guard or program told the writer to ignore <paramref name="name"/> (e.g. <c>count</c>).</summary>
    public bool IsQueryOptionIgnored(string name) => _ignoredQueryOptions?.Contains(name.TrimStart('$')) == true;

    /// <summary>Request Content-Type header, if any.</summary>
    public string? ContentType { get; init; }

    /// <summary>Request headers (case-insensitive); exposed to the DSL as <c>header('If-Match')</c>.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public required CallerContext Caller { get; init; }

    public string? Version { get; init; }

    /// <summary>e.g. <c>https://graph.microsoft.com/v1.0</c>.</summary>
    public required string ServiceRoot { get; init; }

    /// <summary>Internal/system operation: permission checks and writability rules are skipped.</summary>
    public bool Trusted { get; init; }

    public string RequestId { get; init; } = Guid.NewGuid().ToString();

    /// <summary>Store partition for services with per-host state (e.g. one Key Vault per host name).</summary>
    public string? Partition { get; init; }

    /// <summary>Cancellation of the originating request (client gone, proxy stopping); flows into awaited I/O.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Root store path: <c>service:</c> or <c>service:partition</c>.</summary>
    public string StoreRoot => Partition is null ? $"{Service.Name}:" : $"{Service.Name}:{Partition}";

    public JsonObject CallerJson => _callerJson ??= CallerToJson(Caller);

    /// <summary>Base scope for DSL evaluation: <c>caller</c>, <c>tenant</c>, <c>request</c>, <c>body</c>, <c>params</c>, <c>settings</c>.</summary>
    public Scope CreateScope()
    {
        var parameters = new JsonObject();
        foreach (var (key, value) in Query.Parameters)
        {
            parameters[key.TrimStart('$')] = value;
        }

        if (Body is JsonObject bodyObject)
        {
            foreach (var (key, value) in bodyObject)
            {
                parameters[key] = value?.DeepClone();
            }
        }

        return new Scope()
            .Set("caller", CallerJson)
            .Set("tenant", Engine.TenantJson.DeepClone())
            .Set("settings", Engine.Model.Settings.DeepClone())
            .Set("request", new JsonObject
            {
                ["method"] = Method,
                ["url"] = Uri.ToString(),
                ["path"] = Uri.AbsolutePath,
                ["serviceRoot"] = ServiceRoot,
                ["requestId"] = RequestId,
            })
            .Set("body", Body?.DeepClone())
            .Set("rawBody", RawBody is null ? null : JsonValue.Create(RawBody))
            .Set("contentType", JsonValue.Create(ContentType))
            .Set("params", parameters);
    }

    public EvalContext CreateEvalContext(Scope scope) => new()
    {
        Scope = scope,
        Functions = Engine.Functions,
        Host = new ExpressionHost(this),
    };

    /// <summary>Same request identity, different method/body/service — for internal resolution.</summary>
    public OperationContext Derive(ServiceDefinition? service = null, string? method = null, JsonNode? body = null, bool? trusted = null, string? partition = null) => new()
    {
        Engine = Engine,
        Service = service ?? Service,
        Method = method ?? Method,
        Uri = Uri,
        Query = ODataQueryOptions.Empty,
        Body = body,
        Caller = Caller,
        Version = Version,
        ServiceRoot = service is null ? ServiceRoot : Engine.ServiceRootFor(service, Version),
        Trusted = trusted ?? Trusted,
        RequestId = RequestId,
        Partition = service is null ? Partition : partition,
        Headers = Headers,
        ContentType = ContentType,
        Cancellation = Cancellation,
    };

    public static JsonObject CallerToJson(CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var scopes = new JsonArray();
        foreach (var scope in caller.Scopes)
        {
            scopes.Add((JsonNode?)scope);
        }

        var roles = new JsonArray();
        foreach (var role in caller.Roles)
        {
            roles.Add((JsonNode?)role);
        }

        // Entra directory role template ids (`wids`) of a user token; empty for app-only and claim-less callers.
        var wids = new JsonArray();
        foreach (var wid in caller.Claims["wids"] as JsonArray ?? [])
        {
            if (wid is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String)
            {
                wids.Add((JsonNode?)value.GetValue<string>());
            }
        }

        return new JsonObject
        {
            ["oid"] = caller.ObjectId,
            ["upn"] = caller.UserPrincipalName,
            ["name"] = caller.DisplayName,
            ["tid"] = caller.TenantId,
            ["appId"] = caller.AppId,
            ["scopes"] = scopes,
            ["roles"] = roles,
            ["wids"] = wids,
            ["isAppOnly"] = caller.IsAppOnly,
            ["isSystem"] = caller.BypassPermissionChecks,
        };
    }

    private sealed class ExpressionHost(OperationContext operation) : IExpressionHost
    {
        public DateTimeOffset Now => operation.Engine.Now;

        public OperationContext Operation => operation;

        public string NewId(string kind) => State.IdGenerators.New(kind);

        public IReadOnlyList<JsonObject> Query(string apiPath, Scope scope) =>
            operation.Engine.Resolver.QueryCollection(operation, apiPath);

        public JsonObject? Get(string apiPath, Scope scope) =>
            operation.Engine.Resolver.GetEntity(operation, apiPath);
    }
}
