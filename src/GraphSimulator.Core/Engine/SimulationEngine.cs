using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.OData;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.State;
using GraphSimulator.Core.Visitors;

namespace GraphSimulator.Core;

/// <summary>Serves one protocol family (OData/Graph, ARM, Entra, Work IQ MCP, ...).</summary>
public interface IProtocolHandler
{
    string Name { get; }

    /// <summary>Lower runs first when several handlers claim a request.</summary>
    int Priority => 100;

    bool CanHandle(SimRequest request);

    /// <summary>
    /// Serves a request. Called with the engine's <see cref="StoreGate"/> held; await long external I/O through
    /// <see cref="StoreGate.ReleasedAsync{T}"/> and never block on a task.
    /// </summary>
    ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken);
}

/// <summary>Extension unit: registers handlers, DSL steps, functions, token validators, features.</summary>
public interface ISimulationModule
{
    string Name { get; }

    void Configure(SimulationEngine engine);
}

/// <summary>
/// The simulation runtime: a DSL model, a store, DSL registries and protocol handlers.
/// Requests are serialized on the async, re-entrant <see cref="Gate"/>, giving every call a consistent snapshot and
/// making internal dispatch (DSL <c>request</c> steps, <c>$batch</c>, Work IQ tools) safe. The whole request path is
/// asynchronous: nothing blocks a thread, and LLM calls release the gate while they are in flight.
/// </summary>
public sealed class SimulationEngine
{
    private readonly List<IProtocolHandler> _handlers = [];
    private readonly List<Func<SimulationEngine, Validation<Unit>>> _validators = [];
    private readonly List<Func<SimulationEngine, CancellationToken, ValueTask>> _seeders = [];
    private readonly Dictionary<Type, object> _features = [];
    private bool _initialized;

    public SimulationEngine(SimulationModel model, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        Model = model;
        Clock = clock ?? TimeProvider.System;
        Store = new ResourceStore();
        Functions = new FunctionRegistry();
        Steps = new StepRegistry();
        Programs = new StepProgramCompiler(Steps, Functions)
        {
            Library = name => model.Section("programs") is { } programs && programs.TryGetPropertyValue(name, out var program) ? program : null,
        };
        Entities = new EntityOperations(this);
        Resolver = new ResourceResolver(this);
        TokenValidator = new ClaimsTokenValidator(
            validateLifetime: GraphJson.AsBool(model.Setting("auth.validateLifetime")) ?? true,
            validateAudience: GraphJson.AsBool(model.Setting("auth.validateAudience")) ?? true);
        TenantJson = new JsonObject
        {
            ["id"] = model.Tenant.Id,
            ["domain"] = model.Tenant.Domain,
            ["displayName"] = model.Tenant.DisplayName,
        };
        foreach (var (key, value) in model.Tenant.Raw)
        {
            TenantJson[key] = value?.DeepClone();
        }

        _handlers.Add(new ODataProtocolHandler(this));
    }

    /// <summary>Loads a manifest, registers <paramref name="modules"/>, validates the model and seeds the store.</summary>
    public static async ValueTask<SimulationEngine> LoadAsync(
        string manifestPath, IEnumerable<ISimulationModule> modules, TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var engine = new SimulationEngine(SimulationModel.Load(manifestPath), clock);
        foreach (var module in modules)
        {
            engine.Use(module);
        }

        return await engine.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    public SimulationModel Model { get; }

    public ResourceStore Store { get; }

    /// <summary>Journal of committed entity changes (delta queries, agent triggers).</summary>
    public ChangeFeed Changes { get; } = new();

    /// <summary>True while the seed program runs (initial load or <see cref="ResetAsync"/>); agents ignore seed changes.</summary>
    public bool IsSeeding { get; private set; }

    /// <summary>True once the model is validated and seeded.</summary>
    public bool IsInitialized => _initialized;

    /// <summary>Serializes all access to <see cref="Store"/> (async and re-entrant; see <see cref="StoreGate"/>).</summary>
    public StoreGate Gate { get; } = new();

    public FunctionRegistry Functions { get; }

    public StepRegistry Steps { get; }

    /// <summary>Compiles DSL programs (YAML step lists / pipe strings) into cached Kleisli arrows.</summary>
    public StepProgramCompiler Programs { get; }

    public EntityOperations Entities { get; }

    public ResourceResolver Resolver { get; }

    public TimeProvider Clock { get; }

    public ITokenValidator TokenValidator { get; set; }

    public JsonObject TenantJson { get; }

    /// <summary>Diagnostic sink (DSL <c>log</c> steps, module messages).</summary>
    public Action<string>? Log { get; set; }

    public IReadOnlyList<IProtocolHandler> Handlers => _handlers;

    public IEnumerable<string> Hosts => Model.Services.Values.SelectMany(s => s.Hosts).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>UTC now truncated to whole seconds (Graph timestamps have second precision).</summary>
    public DateTimeOffset Now
    {
        get
        {
            var now = Clock.GetUtcNow();
            return new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        }
    }

    public SimulationEngine Use(ISimulationModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        module.Configure(this);
        return this;
    }

    public SimulationEngine AddHandler(IProtocolHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handlers.Add(handler);
        _handlers.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        return this;
    }

    /// <summary>Adds a load-time check for a module's own model section (accumulated with all other errors).</summary>
    public SimulationEngine AddValidator(Func<SimulationEngine, Validation<Unit>> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        _validators.Add(validator);
        return this;
    }

    /// <summary>Adds a module seeding action, run after the DSL <c>seed</c> program (and again after <see cref="ResetAsync"/>).</summary>
    public SimulationEngine AddSeeder(Func<SimulationEngine, CancellationToken, ValueTask> seeder)
    {
        ArgumentNullException.ThrowIfNull(seeder);
        _seeders.Add(seeder);
        return this;
    }

    internal IReadOnlyList<Func<SimulationEngine, Validation<Unit>>> Validators => _validators;

    public void SetFeature<T>(T feature) where T : class => _features[typeof(T)] = feature;

    public T? GetFeature<T>() where T : class => _features.TryGetValue(typeof(T), out var feature) ? (T)feature : null;

    /// <summary>
    /// Validates and compiles the whole model (after all modules registered their handlers, steps and functions),
    /// then runs the <c>seed</c> program once. Throws <see cref="DslValidationException"/> listing every model error.
    /// </summary>
    public ValueTask<SimulationEngine> InitializeAsync(CancellationToken cancellationToken = default) =>
        Gate.RunAsync(async () =>
        {
            if (!_initialized)
            {
                _ = ModelValidator.Validate(this).Value;
                await RunSeedAsync(cancellationToken).ConfigureAwait(false);
                _initialized = true;
            }

            return this;
        }, cancellationToken);

    /// <summary>Drops all state and re-runs the seed.</summary>
    public async ValueTask ResetAsync(CancellationToken cancellationToken = default) =>
        await Gate.RunAsync(async () =>
        {
            Store.Clear();
            Changes.Reset();
            await RunSeedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);

    public bool CanHandle(SimRequest request) => _handlers.Any(h => h.CanHandle(request));

    /// <summary>
    /// Handles a request (thread-safe, fully asynchronous). Unclaimed requests get a 404 <c>RouteNotImplemented</c>.
    /// Cancelling <paramref name="cancellationToken"/> abandons the request (including in-flight LLM calls).
    /// </summary>
    public ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Gate.RunAsync(() => DispatchAsync(request, cancellationToken), cancellationToken);
    }

    private async ValueTask<GraphResult> DispatchAsync(SimRequest request, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var handler = _handlers.FirstOrDefault(h => h.CanHandle(request));
        if (handler is null)
        {
            return GraphErrors.RouteNotImplemented(request.Uri.Host, "No simulated service handles this host.");
        }

        try
        {
            return await handler.HandleAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (DslException ex)
        {
            Log?.Invoke($"DSL error: {ex.Message}");
            return GraphResult.ServerError(ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or System.Text.Json.JsonException)
        {
            Log?.Invoke($"Simulator error: {ex}");
            return GraphResult.ServerError(ex);
        }
    }

    /// <summary>
    /// Authenticates a request for a service: pre-authenticated override, bearer token via
    /// <see cref="TokenValidator"/>, or anonymous fallback when <c>settings.auth.requireToken</c> is false.
    /// </summary>
    public bool TryAuthenticate(SimRequest request, ServiceDefinition service, [NotNullWhen(true)] out CallerContext? caller, [NotNullWhen(false)] out GraphResult? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CallerOverride is { } overridden)
        {
            caller = overridden;
            error = null;
            return true;
        }

        ArgumentNullException.ThrowIfNull(service);
        if (service.Anonymous)
        {
            caller = CallerContext.Anonymous(null);
            error = null;
            return true;
        }

        var header = request.Header("Authorization");
        if (string.IsNullOrWhiteSpace(header))
        {
            if (RequiresToken(service))
            {
                caller = null;
                error = MissingToken(service);
                return false;
            }

            caller = CallerContext.Anonymous(GraphJson.AsString(Model.Setting("auth.defaultUser")));
            error = null;
            return true;
        }

        if (!JwtClaimsReader.TryReadBearer(header, out var token, out var bearerError) ||
            !TokenValidator.TryValidate(token, service, Now, out caller, out bearerError))
        {
            caller = null;
            error = Challenge(service, GraphErrors.Unauthorized(bearerError ?? "Invalid token."));
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Whether the service refuses a request without a token: its own <c>requireToken</c>, else <c>settings.auth.requireToken</c>.</summary>
    public bool RequiresToken(ServiceDefinition service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return service.RequireToken ?? GraphJson.AsBool(Model.Setting("auth.requireToken")) ?? true;
    }

    /// <summary>The service's 401 for a request without a token (<c>missingToken</c> of the service definition).</summary>
    public GraphResult MissingToken(ServiceDefinition service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var answer = service.MissingToken;
        return Challenge(service, GraphResult.Error(
            HttpStatusCode.Unauthorized,
            GraphJson.AsString(answer?["code"]) ?? "InvalidAuthenticationToken",
            GraphJson.AsString(answer?["message"]) ?? "Access token is empty."));
    }

    private static GraphResult Challenge(ServiceDefinition service, GraphResult unauthorized) =>
        GraphJson.AsString(service.MissingToken?["challenge"]) is { Length: > 0 } challenge
            ? unauthorized.WithHeader("WWW-Authenticate", challenge)
            : unauthorized;

    public string ServiceRootFor(ServiceDefinition service, string? version)
    {
        ArgumentNullException.ThrowIfNull(service);
        var host = service.Hosts.FirstOrDefault(h => !h.StartsWith('*')) ?? "localhost";
        return version is null ? $"https://{host}" : $"https://{host}/{version}";
    }

    /// <summary>Renders an alias target (e.g. <c>/users/${caller.oid}</c>) for the current caller.</summary>
    public (string? Path, GraphResult? Error) RenderAlias(OperationContext operation, ResourceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.DelegatedOnly && operation.Caller.IsAppOnly)
        {
            return (null, GraphErrors.BadRequest($"/{definition.Name} request is only valid with delegated authentication flow."));
        }

        var path = Template.RenderText(definition.AliasTarget!, operation.CreateEvalContext(operation.CreateScope()));
        if (path.Contains("//", StringComparison.Ordinal) || path.EndsWith('/'))
        {
            return (null, GraphErrors.BadRequest($"Unable to resolve '/{definition.Name}' for the current caller."));
        }

        return (path, null);
    }

    /// <summary>Returns the live stored entity for a (possibly cloned) entity reference.</summary>
    public JsonObject? Live(JsonObject reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var path = GraphJson.AsString(reference[ResourceStore.PathField]);
        if (path is null)
        {
            return null;
        }

        return GraphJson.AsString(reference[ResourceStore.KeyField]) is { } key ? Store.Get(path, key) : Store.GetSingleton(path);
    }

    /// <summary>Finds a principal entity (type with <c>principal: true</c>) by id or user principal name.</summary>
    public JsonObject? FindPrincipal(string idOrName)
    {
        var principalTypes = Model.Types.Values.Where(t => t.Principal).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Store.CollectionPaths.ToList())
        {
            foreach (var entity in Store.List(path))
            {
                if (principalTypes.Contains(GraphJson.AsString(entity[EntityOperations.TypeField]) ?? string.Empty) &&
                    (string.Equals(GraphJson.AsString(entity["id"]), idOrName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(GraphJson.AsString(entity["userPrincipalName"]), idOrName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(GraphJson.AsString(entity["mail"]), idOrName, StringComparison.OrdinalIgnoreCase)))
                {
                    return entity;
                }
            }
        }

        return null;
    }

    /// <summary>System operation context for a service (seed, module bootstrap).</summary>
    public OperationContext SystemOperation(ServiceDefinition? service = null, CancellationToken cancellationToken = default)
    {
        service ??= Model.Services.Values.FirstOrDefault() ?? new ServiceDefinition { Name = "system" };
        var version = service.Versions.FirstOrDefault();
        return new OperationContext
        {
            Engine = this,
            Service = service,
            Method = "POST",
            Uri = new Uri(ServiceRootFor(service, version)),
            Caller = CallerContext.System,
            Version = version,
            ServiceRoot = ServiceRootFor(service, version),
            Trusted = true,
            Cancellation = cancellationToken,
        };
    }

    private async ValueTask RunSeedAsync(CancellationToken cancellationToken)
    {
        IsSeeding = true;
        try
        {
            var operation = SystemOperation(cancellationToken: cancellationToken);
            var context = new StepContext { Engine = this, Operation = operation, Scope = operation.CreateScope() };
            if ((await Programs.GetOrCompile(Model.Seed, "seed")(context).ConfigureAwait(false)).Halted is { IsSuccess: false } failure)
            {
                throw new DslException($"Seed failed: {failure.SerializeBody()}");
            }

            foreach (var seeder in _seeders)
            {
                await seeder(this, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            IsSeeding = false;
        }

        Log?.Invoke($"Seeded {Store.EntityCount} entities from {Model.Sources.Count} file(s).");
    }

    internal static GraphResult Finalize(GraphResult result, SimRequest request, string requestId, DateTimeOffset now)
    {
        var clientRequestId = request.Header("client-request-id") ?? requestId;
        result.WithHeader("request-id", requestId)
              .WithHeader("client-request-id", clientRequestId)
              .WithHeader("x-ms-ags-diagnostic", "{\"ServerInfo\":{\"DataCenter\":\"Local Simulator\",\"Slice\":\"SIM\",\"Ring\":\"0\",\"ScaleUnit\":\"000\",\"RoleInstance\":\"GraphSimulator\"}}")
              .WithHeader("Cache-Control", "no-cache");

        if (result.Body is not null && !result.Headers.ContainsKey("Content-Type"))
        {
            result.WithHeader("Content-Type", "application/json;odata.metadata=minimal;odata.streaming=true;IEEE754Compatible=false;charset=utf-8");
            result.WithHeader("OData-Version", "4.0");
        }

        if (result.Body is JsonObject root && root["error"] is JsonObject error)
        {
            if (error["innerError"] is not JsonObject inner)
            {
                inner = [];
                error["innerError"] = inner;
            }

            inner["date"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            inner["request-id"] = requestId;
            inner["client-request-id"] = clientRequestId;
        }

        return result;
    }
}

/// <summary>Resolves API paths (as used in URLs, without the version) to store targets for DSL steps and functions.</summary>
public sealed class ResourceResolver(SimulationEngine engine)
{
    public (ResolvedTarget? Target, GraphResult? Error) Resolve(OperationContext operation, string apiPath)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(apiPath);
        var service = operation.Service;
        var path = apiPath;
        // `service:/path` reads another service's state; `service@partition:/path` one partition of a service with
        // per-host state (e.g. `dataverse@org1.crm.dynamics.com:/bots`).
        var separator = apiPath.IndexOf(":/", StringComparison.Ordinal);
        string? partition = null;
        if (separator > 0)
        {
            var prefix = apiPath[..separator];
            var at = prefix.IndexOf('@', StringComparison.Ordinal);
            if (engine.Model.Services.TryGetValue(at > 0 ? prefix[..at] : prefix, out var other))
            {
                service = other;
                path = apiPath[(separator + 1)..];
                partition = at > 0 ? prefix[(at + 1)..].ToLowerInvariant() : null;
            }
        }

        // DSL running in another service (Work IQ, A2A, ARM hooks) reads Microsoft Graph state by plain path:
        // unknown first segments fall back to the `graph` service (or `settings.defaultService`).
        var first = path.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first is not null && !service.Resources.ContainsKey(first) &&
            engine.Model.Services.TryGetValue(GraphJson.AsString(engine.Model.Setting("defaultService")) ?? "graph", out var fallback) &&
            fallback.Resources.ContainsKey(first))
        {
            service = fallback;
        }

        var resolveOperation = operation.Derive(service: ReferenceEquals(service, operation.Service) && partition is null ? null : service, trusted: true, partition: partition);
        var segments = path.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString);
        var parsed = Parsing.PathParser.Parse(service, operation.Version, segments, def => engine.RenderAlias(resolveOperation, def));
        if (!parsed.Success)
        {
            return (null, parsed.Error);
        }

        // Resolution is synchronous by construction: it is trusted (no guard programs) and only navigates and reads.
        var visitor = new ResolveVisitor();
        var result = parsed.Root!.Accept(visitor, new TraversalState { Operation = resolveOperation });
        return visitor.Target is null ? (null, result) : (visitor.Target, null);
    }

    /// <summary>Live entities at a collection/view path (or the single entity for an entity path).</summary>
    public IReadOnlyList<JsonObject> QueryCollection(OperationContext operation, string apiPath)
    {
        var (target, _) = Resolve(operation, apiPath);
        if (target is null)
        {
            return [];
        }

        if (target.IsEntity)
        {
            return target.Entity is null ? [] : [target.Entity];
        }

        var items = engine.Store.List(target.StorePath);
        if (target.ViewWhere is not { } where)
        {
            return items;
        }

        return [.. items.Where(item =>
        {
            var scope = operation.CreateScope().Set("parent", target.Parent).Set("item", item);
            var context = operation.CreateEvalContext(scope);
            return GraphJson.IsTruthy(Template.Evaluate(where, new EvalContext { Scope = scope, It = item, Functions = context.Functions, Host = context.Host }));
        })];
    }

    public JsonObject? GetEntity(OperationContext operation, string apiPath, bool live = true)
    {
        var (target, _) = Resolve(operation, apiPath);
        return target is { IsEntity: true } ? target.Entity : null;
    }

    /// <summary>Creates an entity in the collection, view or singleton addressed by <paramref name="apiPath"/> (runs its hooks).</summary>
    public ValueTask<Result<JsonObject>> CreateAtAsync(OperationContext operation, string apiPath, JsonObject value, bool trusted)
    {
        var (target, error) = Resolve(operation, apiPath);
        if (target is null)
        {
            return Result.Halt<JsonObject>(error ?? GraphErrors.NotFound("ResourceNotFound", $"Cannot resolve '{apiPath}'.")).AsAsync();
        }

        if (target.IsEntity && target.Kind != ResourceKind.Singleton)
        {
            return Result.Halt<JsonObject>(GraphErrors.BadRequest($"'{apiPath}' addresses an entity; create needs a collection, view or singleton.")).AsAsync();
        }

        if (target.Kind == ResourceKind.Singleton && target.Entity is not null)
        {
            return Result.Halt<JsonObject>(GraphErrors.Conflict("ErrorItemAlreadyExists", $"'{apiPath}' already exists.")).AsAsync();
        }

        var createTarget = new CreateTarget(
            target.StorePath,
            target.Type,
            target.Definition,
            target.Parent,
            target.Owner,
            IsSingleton: target.Kind == ResourceKind.Singleton,
            ExtraDefaults: target.Kind == ResourceKind.View ? target.Definition?.ViewDefaults : null);
        return engine.Entities.CreateAsync(operation.Derive(trusted: trusted || operation.Trusted), createTarget, value, trusted);
    }
}

internal static class HttpStatus
{
    public static bool IsError(HttpStatusCode status) => (int)status >= 400;
}
