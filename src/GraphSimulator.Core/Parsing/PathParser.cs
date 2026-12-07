using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Ast;
using GraphSimulator.Core.Model;

namespace GraphSimulator.Core.Parsing;

/// <summary>Result of parsing a request path: the AST chain, or a Graph-shaped error.</summary>
public sealed class ParsedPath
{
    private ParsedPath(RootNode? root, GraphResult? error)
    {
        Root = root;
        Error = error;
    }

    public RootNode? Root { get; }

    public GraphResult? Error { get; }

    public bool Success => Error is null;

    public IGraphNode? Leaf
    {
        get
        {
            IGraphNode? node = Root;
            while (node?.Next is not null)
            {
                node = node.Next;
            }

            return node;
        }
    }

    internal static ParsedPath Ok(RootNode root) => new(root, null);

    internal static ParsedPath Fail(GraphResult error) => new(null, error);
}

/// <summary>
/// Tokenizes a request path into a linked chain of <see cref="IGraphNode"/> segments, driven entirely
/// by the service's DSL resource tree. The parser is syntactic: it binds segments to definitions and
/// expands aliases (e.g. <c>me</c>), but never touches the store — visitors resolve state.
/// </summary>
/// <remarks>
/// Supports <c>/users/{key}</c> and OData key syntax <c>/users('{key}')</c>. Unknown segments yield a
/// Graph-shaped 404 <c>RouteNotImplemented</c>.
/// </remarks>
public static partial class PathParser
{
    private const int MaxAliasExpansions = 16;

    /// <param name="service">Service whose resource tree drives parsing.</param>
    /// <param name="version">API version segment already stripped from <paramref name="segments"/> (may be null).</param>
    /// <param name="segments">Unescaped path segments after the version.</param>
    /// <param name="renderAlias">Renders an alias template (e.g. <c>/users/${caller.oid}</c>); returns null with an error result on failure.</param>
    public static ParsedPath Parse(
        ServiceDefinition service,
        string? version,
        IEnumerable<string> segments,
        Func<ResourceDefinition, (string? Path, GraphResult? Error)> renderAlias)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(renderAlias);

        var queue = new LinkedList<string>();
        foreach (var segment in segments)
        {
            AddSegment(queue, segment);
        }

        var root = new RootNode(service, version);
        GraphNode current = root;
        IReadOnlyDictionary<string, ResourceDefinition> scope = service.Resources;
        ResourceDefinition? pendingCollection = null;
        ResourceDefinition? lastEntityCollection = null;
        var expansions = 0;

        while (queue.First is { } first)
        {
            var segment = first.Value;
            queue.RemoveFirst();

            if (pendingCollection is not null)
            {
                if (pendingCollection.FindCollectionChild(segment) is { } collectionChild)
                {
                    pendingCollection = null;
                    (current, scope, pendingCollection) = AppendDefinition(current, collectionChild);
                    continue;
                }

                current = current.Append(new EntityNode(pendingCollection, segment));
                scope = pendingCollection.Children;
                lastEntityCollection = pendingCollection;
                pendingCollection = null;
                continue;
            }

            if (!scope.TryGetValue(segment, out var definition))
            {
                // `defaultChild: versions` — an unknown segment after an entity is a key into that child collection
                // (Key Vault /secrets/{name}/{version}).
                if (lastEntityCollection?.Raw["defaultChild"] is JsonValue defaultChild &&
                    lastEntityCollection.Children.TryGetValue(defaultChild.ToString(), out var keyed) && keyed.Kind == ResourceKind.Collection &&
                    ReferenceEquals(scope, lastEntityCollection.Children))
                {
                    current = current.Append(new CollectionNode(keyed)).Append(new EntityNode(keyed, segment));
                    scope = keyed.Children;
                    lastEntityCollection = keyed;
                    continue;
                }

                return ParsedPath.Fail(GraphErrors.UnknownSegment(segment));
            }

            if (definition.Kind == ResourceKind.Alias)
            {
                if (++expansions > MaxAliasExpansions)
                {
                    return ParsedPath.Fail(GraphErrors.BadRequest($"Alias expansion limit exceeded at '{segment}'."));
                }

                var (target, error) = renderAlias(definition);
                if (error is not null)
                {
                    return ParsedPath.Fail(error);
                }

                var aliasSegments = target!.Split('/', StringSplitOptions.RemoveEmptyEntries);
                foreach (var aliasSegment in aliasSegments.Reverse())
                {
                    queue.AddFirst(Uri.UnescapeDataString(aliasSegment));
                }

                if (target.StartsWith('/'))
                {
                    // Absolute alias: restart from the service root.
                    root = new RootNode(service, version);
                    current = root;
                    scope = service.Resources;
                }

                continue;
            }

            (current, scope, pendingCollection) = AppendDefinition(current, definition);
        }

        return ParsedPath.Ok(root);
    }

    private static (GraphNode Node, IReadOnlyDictionary<string, ResourceDefinition> Scope, ResourceDefinition? Pending) AppendDefinition(
        GraphNode current, ResourceDefinition definition) => definition.Kind switch
    {
        ResourceKind.Collection => (current.Append(new CollectionNode(definition)), definition.Children, definition),
        ResourceKind.View => (current.Append(new ViewNode(definition)), definition.Children, definition),
        ResourceKind.Singleton => (current.Append(new SingletonNode(definition)), definition.Children, null),
        ResourceKind.Action or ResourceKind.Function => (current.Append(new OperationNode(definition)), definition.Children, null),
        ResourceKind.Media => (current.Append(new MediaNode(definition)), definition.Children, null),
        _ => (current.Append(new NamespaceNode(definition)), definition.Children, null),
    };

    /// <summary>Splits OData key syntax <c>name('key')</c> / <c>name(key)</c> into two segments.</summary>
    private static void AddSegment(LinkedList<string> queue, string segment)
    {
        var match = KeySyntax().Match(segment);
        if (match.Success)
        {
            queue.AddLast(match.Groups["name"].Value);
            queue.AddLast(match.Groups["key"].Value);
        }
        else
        {
            queue.AddLast(segment);
        }
    }

    [GeneratedRegex(@"^(?<name>[A-Za-z_][\w.]*)\('?(?<key>[^')]+)'?\)$")]
    private static partial Regex KeySyntax();
}
