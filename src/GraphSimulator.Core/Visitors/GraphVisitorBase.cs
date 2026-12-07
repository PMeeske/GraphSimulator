using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Ast;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.State;

namespace GraphSimulator.Core.Visitors;

/// <summary>
/// Navigation half of every visitor: walks the chain root → leaf, resolves each segment against the store, tracks
/// owner/permission/context, and enforces DSL permissions at the addressed node. Navigation itself is synchronous
/// (in-memory reads); only what happens at the addressed node — <c>guard:</c> programs and the terminal
/// <c>On*</c> handlers — is expressed in <typeparamref name="TResult"/>, so HTTP visitors can await DSL programs while
/// internal resolution stays synchronous. Anything not overridden falls back to a Graph-shaped 404 <c>RouteNotImplemented</c>.
/// </summary>
public abstract class GraphVisitorBase<TResult> : IGraphNodeVisitor<TResult>
{
    public string Name => GetType().Name;

    /// <summary>Lifts an immediate response (error, not-found) into <typeparamref name="TResult"/>.</summary>
    protected abstract TResult Done(GraphResult result);

    /// <summary>
    /// Runs the <c>guard:</c> program that applies to <paramref name="definition"/> (if any), then <paramref name="next"/>.
    /// </summary>
    protected abstract TResult Guarded(ResourceDefinition? definition, TraversalState state, Func<TraversalState, TResult> next);

    /// <summary>Access kind checked against the permission set when the node doesn't declare one.</summary>
    protected virtual string DefaultAccess(TraversalState state) =>
        state.Operation.Method is "GET" or "HEAD" ? "read" : "write";

    // ------------------------------------------------------------------ navigation

    public virtual TResult VisitRoot(RootNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var next = state with { StorePath = state.Operation.StoreRoot, ContextPath = string.Empty };
        return node.Next is { } child ? child.Accept(this, next) : OnRoot(node, next);
    }

    public virtual TResult VisitNamespace(NamespaceNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        var next = state with
        {
            StorePath = StorePaths.Combine(state.StorePath, def.Name),
            ContextPath = state.AppendContext(def.ContextName),
            Permission = def.Permission ?? state.Permission,
        };
        return node.Next is { } child ? child.Accept(this, next) : Terminal(node, next, s => OnNamespace(node, s));
    }

    public virtual TResult VisitCollection(CollectionNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        var next = state with
        {
            StorePath = StorePaths.Combine(state.StorePath, def.Name),
            ContextPath = state.AppendContext(def.ContextName),
            ParentEntity = state.Entity,
            Entity = null,
            EntityType = null,
            ViewWhere = null,
            Permission = def.Permission ?? state.Permission,
        };
        return node.Next is { } child ? child.Accept(this, next) : Terminal(node, next, s => OnCollection(node, s));
    }

    public virtual TResult VisitView(ViewNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        var next = state with
        {
            StorePath = StorePaths.Combine(state.StorePath, def.ViewSource!),
            ContextPath = state.AppendContext(def.ContextName),
            ParentEntity = state.Entity,
            Entity = null,
            EntityType = null,
            ViewWhere = def.ViewWhere,
            Permission = def.Permission ?? state.Permission,
        };
        return node.Next is { } child ? child.Accept(this, next) : Terminal(node, next, s => OnView(node, s));
    }

    public virtual TResult VisitEntity(EntityNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        var type = state.Operation.Engine.Model.ResolveType(def.TypeName);

        // Resolve first so self/other is known (a principal addressed by key is its own owner, e.g. /me);
        // permission errors still win over not-found, like the real services.
        var entity = FindEntity(state, def, node.Key);
        if (node.IsTerminal)
        {
            var owner = entity is not null && type.Principal ? entity : state.Owner;
            var route = entity is null ? state.Route : state.Route.SetItem(def.Name, entity);
            return Terminal(node, state with { Owner = owner, Route = route }, _ => entity is null
                ? Done(NotFound(def, node.Key))
                : OnEntity(node, Enter(state, def, type, entity, node.Key) with { ContextPath = state.ContextPath }, entity));
        }

        return entity is null ? Done(NotFound(def, node.Key)) : node.Next!.Accept(this, Enter(state, def, type, entity, node.Key));
    }

    public virtual TResult VisitSingleton(SingletonNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        var path = StorePaths.Combine(state.StorePath, def.Name);
        var type = state.Operation.Engine.Model.ResolveType(def.TypeName);
        var next = state with
        {
            StorePath = path,
            ContextPath = state.AppendContext(def.ContextName),
            ParentEntity = state.Entity,
            EntityType = type,
            Permission = def.Permission ?? state.Permission,
        };

        var entity = state.Operation.Engine.Store.GetSingleton(path);
        if (entity is not null)
        {
            next = next with { Route = state.Route.SetItem(def.Name, entity) };
        }

        if (node.IsTerminal)
        {
            return Terminal(node, next, s => entity is null
                ? Done(NotFound(def, def.Name))
                : OnSingleton(node, s with { Entity = entity, Owner = type.Principal ? entity : state.Owner }, entity));
        }

        return entity is null
            ? Done(NotFound(def, def.Name))
            : node.Next!.Accept(this, next with { Entity = entity, Owner = type.Principal ? entity : state.Owner });
    }

    public virtual TResult VisitOperation(OperationNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        var next = state with { Permission = def.Permission ?? state.Permission };

        // An operation with declared children (e.g. the `manager` function and its `manager/$ref` actions) is a path
        // step when more segments follow: the children run against the same addressed entity.
        if (node.Next is { } child)
        {
            return child.Accept(this, next);
        }

        if (!string.Equals(def.Method, state.Operation.Method, StringComparison.OrdinalIgnoreCase))
        {
            return Done(NotImplemented(node, next));
        }

        return Terminal(node, next with { ContextPath = OperationContextPath(def, state) }, s => OnOperation(node, s));
    }

    /// <summary>
    /// Context URL path of what an operation returns. Functions are addressed like navigation properties
    /// (<c>users('id')/people</c>, <c>events('id')/instances</c>) unless <c>function.context</c> names the entity set
    /// or type of the result (<c>directoryObjects</c>, <c>teams</c>, <c>Collection(microsoft.graph.driveItem)</c>), as
    /// Graph does for results that live elsewhere. <c>delta: true</c> functions keep the collection path (the delta
    /// writer appends <c>/$delta</c>); actions keep the addressed entity's path.
    /// </summary>
    private static string OperationContextPath(ResourceDefinition def, TraversalState state)
    {
        if (!def.Raw.ContainsKey("function"))
        {
            return state.ContextPath;
        }

        var spec = def.Raw["function"] as JsonObject;
        if (GraphJson.AsBool(spec?["delta"]) == true)
        {
            return state.ContextPath;
        }

        return GraphJson.AsString(spec?["context"]) is { Length: > 0 } explicitContext
            ? explicitContext.TrimStart('/')
            : state.AppendContext(def.ContextName);
    }

    public virtual TResult VisitMedia(MediaNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var next = state with { Permission = node.Definition!.Permission ?? state.Permission };
        if (state.Entity is not { } entity)
        {
            return Done(NotImplemented(node, next));
        }

        return Terminal(node, next, s => OnMedia(node, s, entity));
    }

    // ------------------------------------------------------------------ terminal handlers (override per HTTP method)

    protected virtual TResult OnRoot(RootNode node, TraversalState state) => Done(NotImplemented(node, state));

    protected virtual TResult OnNamespace(NamespaceNode node, TraversalState state) => Done(NotImplemented(node, state));

    // OData never allows PATCH, PUT or DELETE on a collection: 405 like the services, not a simulation gap.
    protected virtual TResult OnCollection(CollectionNode node, TraversalState state) =>
        Done(state.Operation.Method is "PATCH" or "PUT" or "DELETE" ? GraphResult.MethodNotAllowed() : NotImplemented(node, state));

    protected virtual TResult OnView(ViewNode node, TraversalState state) =>
        Done(state.Operation.Method is "PATCH" or "PUT" or "DELETE" ? GraphResult.MethodNotAllowed() : NotImplemented(node, state));

    protected virtual TResult OnEntity(EntityNode node, TraversalState state, JsonObject entity) => Done(NotImplemented(node, state));

    protected virtual TResult OnSingleton(SingletonNode node, TraversalState state, JsonObject entity) => Done(NotImplemented(node, state));

    protected virtual TResult OnOperation(OperationNode node, TraversalState state) => Done(NotImplemented(node, state));

    protected virtual TResult OnMedia(MediaNode node, TraversalState state, JsonObject entity) => Done(NotImplemented(node, state));

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// At the addressed node: deny-list and permission checks, then the <c>guard:</c> program, then the handler —
    /// unless the guard halted, in which case its response is the answer.
    /// </summary>
    protected TResult Terminal(IGraphNode node, TraversalState state, Func<TraversalState, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(handler);
        return Guard(node, state) is { } denied ? Done(denied) : Guarded(node.Definition, state, handler);
    }

    protected GraphResult NotImplemented(IGraphNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        return GraphErrors.RouteNotImplemented(
            $"{state.Operation.Method} {node.Path}",
            $"No {Name} handler is defined for this resource in the simulation model.");
    }

    /// <summary>Method deny-list + DSL permission enforcement for the addressed node (synchronous checks only).</summary>
    protected GraphResult? Guard(IGraphNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition;
        if (def is not null && !state.Operation.Trusted && def.DeniedMethods.Contains(state.Operation.Method))
        {
            // The model states the service does not allow this method here: the service's own 405.
            return GraphResult.MethodNotAllowed();
        }

        return Authorize(def, state);
    }

    protected GraphResult? Authorize(ResourceDefinition? def, TraversalState state)
    {
        var operation = state.Operation;
        if (operation.Trusted || operation.Caller.BypassPermissionChecks || state.Permission is null ||
            operation.Engine.Model.Setting("auth.enforcePermissions") is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False)
        {
            return null;
        }

        if (!operation.Engine.Model.Permissions.TryGetValue(state.Permission, out var permission))
        {
            throw new DslException($"Permission set '{state.Permission}' is not defined.");
        }

        var access = def?.Access ?? DefaultAccess(state);
        var caller = operation.Caller;
        var principal = caller.IsAppOnly
            ? "app"
            : state.OwnerId is { } owner && string.Equals(owner, caller.ObjectId, StringComparison.OrdinalIgnoreCase) ? "self" : "other";
        var accepted = permission.Accepted(access, principal);
        var satisfying = accepted.Where(caller.GrantedPermissions.Contains).ToList();
        if (satisfying.Count > 0)
        {
            operation.Restriction = permission.RestrictionFor(satisfying);
            return null;
        }

        var required = new JsonArray();
        foreach (var name in accepted)
        {
            required.Add((JsonNode?)name);
        }

        var granted = new JsonArray();
        foreach (var name in caller.GrantedPermissions.Order(StringComparer.OrdinalIgnoreCase))
        {
            granted.Add((JsonNode?)name);
        }

        return GraphErrors.Forbidden(permission.DenyCode, permission.DenyMessage, new JsonObject
        {
            ["permissionSet"] = permission.Name,
            ["access"] = access,
            ["principal"] = principal,
            ["requiredAnyOf"] = required,
            ["granted"] = granted,
        });
    }

    /// <summary>
    /// <c>guard:</c> — a DSL program on a resource (inherited by descendants; nearest wins) that runs before every
    /// operation on it, after scope checks. A failing halt (e.g. a failed <c>validate</c>) denies the request. Used for
    /// data-plane authorization such as Key Vault RBAC. Trusted (internal) operations are never guarded.
    /// </summary>
    protected static ResourceDefinition? GuardHolder(ResourceDefinition? def, TraversalState state)
    {
        if (state.Operation.Trusted)
        {
            return null;
        }

        var holder = def;
        while (holder is not null && holder.Raw["guard"] is null)
        {
            holder = holder.Parent;
        }

        return holder;
    }

    /// <summary>Looks an entity up by any declared key property; for views also enforces the view filter.</summary>
    protected static JsonObject? FindEntity(TraversalState state, ResourceDefinition def, string key)
    {
        ArgumentNullException.ThrowIfNull(def);
        var store = state.Operation.Engine.Store;
        var entity = store.Get(state.StorePath, key);
        if (entity is null)
        {
            var candidates = store.List(state.StorePath);
            foreach (var property in def.Keys)
            {
                entity = candidates.FirstOrDefault(c => string.Equals(GraphJson.ToText(c[property]), key, StringComparison.OrdinalIgnoreCase));
                if (entity is not null)
                {
                    break;
                }
            }
        }

        if (entity is not null && state.ViewWhere is { } where && !MatchesView(state, where, entity))
        {
            return null;
        }

        return entity;
    }

    protected static bool MatchesView(TraversalState state, string where, JsonObject entity)
    {
        var scope = state.Operation.CreateScope().Set("parent", state.ParentEntity).Set("item", entity);
        var context = state.Operation.CreateEvalContext(scope);
        return GraphJson.IsTruthy(Template.Evaluate(where, new EvalContext { Scope = context.Scope, It = entity, Functions = context.Functions, Host = context.Host }));
    }

    /// <summary>Entities visible at the current collection/view position.</summary>
    protected static IReadOnlyList<JsonObject> CurrentItems(TraversalState state)
    {
        var items = state.Operation.Engine.Store.List(state.StorePath);
        return state.ViewWhere is { } where ? [.. items.Where(e => MatchesView(state, where, e))] : items;
    }

    /// <summary>
    /// <c>listWhere:</c> row-level visibility of a collection for client reads (e.g. a delegated <c>GET /chats</c> lists
    /// only the caller's chats). Evaluated per item with <c>item</c>, <c>parent</c> and <c>caller</c>; trusted
    /// (internal) operations see everything.
    /// </summary>
    protected static IReadOnlyList<JsonObject> Visible(ResourceDefinition? definition, TraversalState state, IReadOnlyList<JsonObject> items) =>
        state.Operation.Trusted || GraphJson.AsString(definition?.Raw["listWhere"]) is not { } where
            ? items
            : [.. items.Where(e => MatchesView(state, where, e))];

    protected static GraphResult NotFound(ResourceDefinition def, string key)
    {
        ArgumentNullException.ThrowIfNull(def);
        var notFound = def.Raw["notFound"] as JsonObject;
        var code = GraphJson.AsString(notFound?["code"]) ?? "ResourceNotFound";
        var message = GraphJson.AsString(notFound?["message"]) ?? $"Resource '{key}' does not exist or one of its queried reference-property objects are not present.";
        return GraphErrors.NotFound(code, message.Replace("{key}", key, StringComparison.Ordinal));
    }

    protected static HttpStatusCode StatusOf(JsonNode? node, HttpStatusCode fallback) =>
        GraphJson.AsNumber(node) is { } n ? (HttpStatusCode)(int)n : fallback;

    /// <summary>The DSL type of the resource a node addresses.</summary>
    protected internal static TypeDefinition TypeOf(TraversalState state, IGraphNode node) =>
        state.Operation.Engine.Model.ResolveType(node.Definition?.TypeName);

    /// <summary>State after stepping into <paramref name="entity"/> (addressed by key).</summary>
    private static TraversalState Enter(TraversalState state, ResourceDefinition def, TypeDefinition type, JsonObject entity, string requestedKey)
    {
        var key = GraphJson.AsString(entity[ResourceStore.KeyField]) ?? requestedKey;
        var id = GraphJson.ToText(entity[type.KeyProperty]);
        return state with
        {
            Route = state.Route.SetItem(def.Name, entity),
            Entity = entity,
            EntityType = type,
            StorePath = StorePaths.Combine(state.StorePath, key),
            Owner = type.Principal ? entity : state.Owner,
            ContextPath = $"{state.ContextPath}('{id}')",
            ViewWhere = null,
        };
    }
}

/// <summary>
/// Base of the HTTP method visitors: terminal handlers return <see cref="ValueTask{TResult}"/> because they may run
/// DSL programs (hooks, actions, guards) that await I/O. Navigation and pure reads complete synchronously.
/// </summary>
public abstract class GraphVisitorBase : GraphVisitorBase<ValueTask<GraphResult>>
{
    protected sealed override ValueTask<GraphResult> Done(GraphResult result) => new(result);

    protected sealed override ValueTask<GraphResult> Guarded(ResourceDefinition? definition, TraversalState state, Func<TraversalState, ValueTask<GraphResult>> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return GuardHolder(definition, state) is { } holder ? RunGuardAsync(holder, state, next) : next(state);
    }

    private static async ValueTask<GraphResult> RunGuardAsync(ResourceDefinition holder, TraversalState state, Func<TraversalState, ValueTask<GraphResult>> next)
    {
        var operation = state.Operation;
        var route = new JsonObject();
        foreach (var (name, entity) in state.Route)
        {
            route[name] = entity.DeepClone();
        }

        var scope = operation.CreateScope()
            .Set("item", state.Entity)
            .Set("parent", state.ParentEntity)
            .Set("owner", state.Owner)
            .Set("route", route);
        var program = operation.Engine.Programs.GetOrCompile(holder.Raw["guard"], $"{holder.Path}.guard");
        var verdict = await program(new StepContext { Engine = operation.Engine, Operation = operation, Scope = scope }).ConfigureAwait(false);
        // A guard that halts answers the request: a failed `validate` denies it, a `respond` serves it in place of
        // the handler (the monitor URL of a long-running action answers 202 with the progress, not the stored row).
        return verdict.Halted is { } answered ? answered : await next(state).ConfigureAwait(false);
    }
}

/// <summary>Store path arithmetic (<c>..</c> walks up one segment).</summary>
public static class StorePaths
{
    public static string Combine(string basePath, string relative)
    {
        ArgumentNullException.ThrowIfNull(basePath);
        ArgumentNullException.ThrowIfNull(relative);
        var path = basePath.TrimEnd('/');
        foreach (var segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                var index = path.LastIndexOf('/');
                path = index > 0 && !path[..index].EndsWith(':') ? path[..index] : path[..(index + 1)].TrimEnd('/');
            }
            else if (segment != ".")
            {
                path = path.EndsWith(':') ? $"{path}/{segment}" : $"{path}/{segment}";
            }
        }

        return path;
    }
}
