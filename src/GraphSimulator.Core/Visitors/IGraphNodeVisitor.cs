using System.Collections.Immutable;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Ast;
using GraphSimulator.Core.Model;

namespace GraphSimulator.Core.Visitors;

/// <summary>
/// Double-dispatch target for every AST node kind. <typeparamref name="TResult"/> is <c>ValueTask&lt;GraphResult&gt;</c>
/// for HTTP visitors (terminal handlers may run DSL programs that await I/O) and plain <see cref="GraphResult"/> for
/// internal, purely navigational visitors such as path resolution.
/// </summary>
public interface IGraphNodeVisitor<TResult>
{
    TResult VisitRoot(RootNode node, TraversalState state);

    TResult VisitNamespace(NamespaceNode node, TraversalState state);

    TResult VisitCollection(CollectionNode node, TraversalState state);

    TResult VisitView(ViewNode node, TraversalState state);

    TResult VisitEntity(EntityNode node, TraversalState state);

    TResult VisitSingleton(SingletonNode node, TraversalState state);

    TResult VisitOperation(OperationNode node, TraversalState state);

    TResult VisitMedia(MediaNode node, TraversalState state);
}

/// <summary>Immutable state threaded through a traversal (resolved entities, store and OData context paths).</summary>
public sealed record TraversalState
{
    public required OperationContext Operation { get; init; }

    /// <summary>Store path of the current position: collection path, or entity/singleton path.</summary>
    public string StorePath { get; init; } = string.Empty;

    /// <summary>Entity resolved at the current position (after an entity or singleton segment).</summary>
    public JsonObject? Entity { get; init; }

    /// <summary>
    /// Entities addressed along the path so far, by resource name (including the addressed entity itself) — the
    /// <c>route</c> variable of <c>guard:</c> programs, e.g. <c>route.chats</c> for <c>/chats/{id}/messages/{id}</c>.
    /// </summary>
    public ImmutableDictionary<string, JsonObject> Route { get; init; } = ImmutableDictionary.Create<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Type of <see cref="Entity"/>.</summary>
    public TypeDefinition? EntityType { get; init; }

    /// <summary>Entity that contains the current collection/view (the <c>parent</c> DSL variable).</summary>
    public JsonObject? ParentEntity { get; init; }

    /// <summary>Nearest principal (user) on the path — decides self/other permission classification.</summary>
    public JsonObject? Owner { get; init; }

    public string? OwnerId => Owner?["id"]?.GetValue<string>();

    /// <summary>OData context path, e.g. <c>users('id')/messages</c>.</summary>
    public string ContextPath { get; init; } = string.Empty;

    /// <summary>Permission set inherited from the nearest ancestor that declared one.</summary>
    public string? Permission { get; init; }

    /// <summary>For views: the WHERE expression and the source collection path.</summary>
    public string? ViewWhere { get; init; }

    public string AppendContext(string segment) => ContextPath.Length == 0 ? segment : $"{ContextPath}/{segment}";
}
