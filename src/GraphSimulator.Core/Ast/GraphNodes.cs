using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Visitors;

namespace GraphSimulator.Core.Ast;

/// <summary>
/// One segment of a parsed request URL. Segments form a doubly linked chain
/// (<see cref="Parent"/>/<see cref="Next"/>) from <see cref="RootNode"/> to the addressed resource.
/// Nodes are bound to the DSL <see cref="ResourceDefinition"/> that declared them; state is resolved
/// by the visitors during traversal, never by the parser.
/// </summary>
public interface IGraphNode
{
    string Segment { get; }

    IGraphNode? Parent { get; }

    IGraphNode? Next { get; }

    /// <summary>DSL definition of this segment (null for the root).</summary>
    ResourceDefinition? Definition { get; }

    /// <summary>Path from the root, e.g. <c>/v1.0/users/{id}/messages</c>.</summary>
    string Path { get; }

    TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state);
}

public abstract class GraphNode(string segment, ResourceDefinition? definition) : IGraphNode
{
    public string Segment { get; } = segment;

    public ResourceDefinition? Definition { get; } = definition;

    public IGraphNode? Parent { get; private set; }

    public IGraphNode? Next { get; private set; }

    public bool IsTerminal => Next is null;

    public string Path => Parent is null ? (Segment.Length == 0 ? string.Empty : $"/{Segment}") : $"{Parent.Path}/{Segment}";

    public abstract TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state);

    internal T Append<T>(T child) where T : GraphNode
    {
        ArgumentNullException.ThrowIfNull(child);
        Next = child;
        child.Parent = this;
        return child;
    }

    public override string ToString() => Path;
}

/// <summary>Service root, e.g. <c>graph.microsoft.com/v1.0</c>.</summary>
public sealed class RootNode(ServiceDefinition service, string? version) : GraphNode(version ?? string.Empty, null)
{
    public ServiceDefinition Service { get; } = service;

    public string? Version { get; } = version;

    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitRoot(this, state);
}

/// <summary>Static grouping segment, e.g. <c>/copilot</c>.</summary>
public sealed class NamespaceNode(ResourceDefinition definition) : GraphNode(definition.Name, definition)
{
    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitNamespace(this, state);
}

/// <summary>Entity collection with its own storage, e.g. <c>/messages</c>.</summary>
public sealed class CollectionNode(ResourceDefinition definition) : GraphNode(definition.Name, definition)
{
    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitCollection(this, state);
}

/// <summary>Filtered projection of another collection, e.g. drive item <c>/children</c>.</summary>
public sealed class ViewNode(ResourceDefinition definition) : GraphNode(definition.Name, definition)
{
    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitView(this, state);
}

/// <summary>Key segment addressing one entity of the preceding collection or view.</summary>
public sealed class EntityNode(ResourceDefinition collectionDefinition, string key) : GraphNode(key, collectionDefinition)
{
    public string Key { get; } = key;

    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitEntity(this, state);
}

/// <summary>Single contained entity, e.g. <c>/drive</c>.</summary>
public sealed class SingletonNode(ResourceDefinition definition) : GraphNode(definition.Name, definition)
{
    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitSingleton(this, state);
}

/// <summary>Bound action or function implemented by DSL steps, e.g. <c>/sendMail</c>.</summary>
public sealed class OperationNode(ResourceDefinition definition) : GraphNode(definition.Name, definition)
{
    public bool IsAction => Definition!.Kind == ResourceKind.Action;

    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitOperation(this, state);
}

/// <summary>Raw content stream of the parent entity, e.g. <c>/content</c>.</summary>
public sealed class MediaNode(ResourceDefinition definition) : GraphNode(definition.Name, definition)
{
    public override TResult Accept<TResult>(IGraphNodeVisitor<TResult> visitor, TraversalState state) => visitor.VisitMedia(this, state);
}
