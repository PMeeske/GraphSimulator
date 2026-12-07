using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.Visitors;

namespace GraphSimulator.Core.OData;

/// <summary>Builds OData v4 JSON payloads (context URLs, paging, <c>$select</c> projection, computed properties).</summary>
public static class ODataWriter
{
    private const int DefaultPageSize = 100;

    /// <summary>Hidden field holding an entity's own derived OData type (e.g. <c>#microsoft.graph.eventMessageRequest</c>).</summary>
    public const string DerivedTypeField = "_odataType";

    /// <summary>
    /// Public JSON representation of a stored entity: hidden fields removed, computed properties added, a stored derived
    /// type (<see cref="DerivedTypeField"/>) as a leading <c>@odata.type</c>, and <c>dateTimeTimeZone</c> values in the
    /// time zone the caller asked for with <c>Prefer: outlook.timezone</c>.
    /// </summary>
    public static JsonObject Materialize(OperationContext operation, TypeDefinition type, JsonObject entity)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(entity);
        var result = GraphJson.PublicCopy(entity);
        if (type.Computed.Count > 0)
        {
            var context = operation.CreateEvalContext(operation.CreateScope().Set("item", entity));
            foreach (var (name, expression) in type.Computed)
            {
                // A computed value may be a stored node (e.g. `item._parentbotid_value`): clone it, never re-parent it.
                result[name] = Template.Evaluate(expression, context)?.DeepClone();
            }
        }

        if (OutlookTimeZone.Preferred(operation) is { } zone)
        {
            OutlookTimeZone.Convert(result, zone);
        }

        if (operation.Service.Annotations && GraphJson.AsString(entity[DerivedTypeField]) is { Length: > 0 } derived)
        {
            var typed = new JsonObject { ["@odata.type"] = derived };
            foreach (var (key, value) in result)
            {
                if (key != "@odata.type")
                {
                    typed[key] = value?.DeepClone();
                }
            }

            return typed;
        }

        return result;
    }

    public static GraphResult Collection(
        TraversalState state,
        TypeDefinition type,
        IEnumerable<JsonObject> entities,
        ResourceDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(state);
        var operation = state.Operation;
        var query = operation.Query;

        // Options a guard handed to the pack (`ignoreQuery`): services such as BAP or Power Apps treat $filter/$expand
        // as server-side parameters the pack implements itself, so the generic OData stage skips them.
        var select = operation.IsQueryOptionIgnored("select") ? [] : query.Select;
        var filterClause = operation.IsQueryOptionIgnored("filter") ? null : query.Filter;
        var search = operation.IsQueryOptionIgnored("search") ? null : query.Search;
        var orderBy = operation.IsQueryOptionIgnored("orderby") ? [] : query.OrderBy;
        var top = operation.IsQueryOptionIgnored("top") ? null : query.Top;
        var skip = operation.IsQueryOptionIgnored("skip") ? 0 : query.Skip;
        var expanding = query.Expand.Count > 0 && !operation.IsQueryOptionIgnored("expand");
        if (ValidateSelect(type, select) is { } selectError)
        {
            return selectError;
        }

        if (filterClause is { } clause && ValidateFilter(type, clause) is { } filterError)
        {
            return filterError;
        }

        var rows = entities.Select(e => Materialize(operation, type, e));
        if (search is { } term)
        {
            rows = rows.Where(r => ODataValues.SearchMatches(r, term));
        }

        if (filterClause is { } filter)
        {
            rows = rows.Where(r => filter.Evaluate(r, operation.Engine.Functions));
        }

        var order = orderBy.Count > 0 ? orderBy : definition?.DefaultOrderBy ?? [];
        if (order.Count > 0)
        {
            rows = rows.Order(new RowComparer(order));
        }

        var all = rows.ToList();
        var pageSize = top ?? definition?.PageSize ?? DefaultPageSize;
        var page = all.Skip(skip).Take(pageSize).ToList();

        var annotations = operation.Service.Annotations;
        var payload = new JsonObject();
        if (annotations)
        {
            payload["@odata.context"] = ContextUrl(operation, state.ContextPath, select, entity: false);
        }

        // A guard may tell the writer to ignore $count (directory objects without ConsistencyLevel: eventual).
        if (query.Count && !operation.IsQueryOptionIgnored("count"))
        {
            payload[annotations ? "@odata.count" : "count"] = all.Count;
        }

        // `listOmit: [value]` on a collection hides properties in list responses only (e.g. Key Vault secret values).
        var omit = (definition?.Raw["listOmit"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [];
        var value = new JsonArray();
        // Items of a collection/view are addressed under the request path; function results (e.g. /me/chats) under the
        // entity set of their element type (/chats), their canonical location.
        var basePath = !expanding ? null
            : definition?.Kind is ResourceKind.Collection or ResourceKind.View ? RequestApiPath(operation)
            : EntitySetPath(operation, type);
        foreach (var row in page)
        {
            var projected = Project(row, select, type);
            foreach (var name in omit)
            {
                projected.Remove(name);
            }

            operation.Restriction?.Apply(projected, type.KeyProperty);

            if (basePath is not null && GraphJson.AsString(row[type.KeyProperty]) is { } key &&
                Expand(operation, type, row, projected, $"{basePath}/{Uri.EscapeDataString(key)}") is { } expandError)
            {
                return expandError;
            }

            value.Add(Annotated(operation, type, projected));
        }

        payload["value"] = value;
        if (skip + page.Count < all.Count)
        {
            payload[annotations ? "@odata.nextLink" : "nextLink"] = NextLink(operation, skip + page.Count, pageSize);
        }

        return OutlookTimeZone.Applied(operation, GraphResult.Ok(payload));
    }

    public static GraphResult Entity(
        TraversalState state,
        TypeDefinition type,
        JsonObject entity,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string? location = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var operation = state.Operation;
        var select = operation.Method == "GET" && !operation.IsQueryOptionIgnored("select") ? operation.Query.Select : [];
        if (ValidateSelect(type, select) is { } selectError)
        {
            return selectError;
        }

        var payload = new JsonObject();
        if (operation.Service.Annotations)
        {
            payload["@odata.context"] = ContextUrl(operation, state.ContextPath, select, entity: true);
        }

        if (operation.Service.Annotations && type.ODataType is { } odataType && (statusCode == HttpStatusCode.Created || type.Annotate))
        {
            payload["@odata.type"] = odataType;
        }

        var materialized = Materialize(operation, type, entity);
        foreach (var (key, value) in Project(materialized, select, type))
        {
            payload[key] = value?.DeepClone();
        }

        operation.Restriction?.Apply(payload, type.KeyProperty);

        // Only the entity the URL addresses expands (not a function's computed object).
        if (operation.Method == "GET" && operation.Query.Expand.Count > 0 && !operation.IsQueryOptionIgnored("expand") && ReferenceEquals(state.Entity, entity) &&
            Expand(operation, type, materialized, payload, RequestApiPath(operation)) is { } expandError)
        {
            return expandError;
        }

        var result = OutlookTimeZone.Applied(operation, GraphResult.Json(statusCode, payload));
        return location is null ? result : result.WithHeader("Location", location);
    }

    public static string ContextUrl(OperationContext operation, string contextPath, IReadOnlyList<string> select, bool entity)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var builder = new StringBuilder(operation.ServiceRoot).Append("/$metadata#").Append(contextPath);
        if (select.Count > 0)
        {
            builder.Append('(').Append(string.Join(',', select)).Append(')');
        }

        if (entity)
        {
            builder.Append("/$entity");
        }

        return builder.ToString();
    }

    internal static JsonObject Project(JsonObject row, IReadOnlyList<string> select, TypeDefinition type)
    {
        if (select.Count == 0)
        {
            return row;
        }

        var projected = new JsonObject();
        if (row.TryGetPropertyValue("@odata.type", out var derived))
        {
            projected["@odata.type"] = derived?.DeepClone();
        }

        if (row.TryGetPropertyValue(type.KeyProperty, out var id))
        {
            projected[type.KeyProperty] = id?.DeepClone();
        }

        foreach (var name in select)
        {
            if (row.TryGetPropertyIgnoreCase(name, out var value, out var actual) && !projected.ContainsKey(actual!))
            {
                projected[actual!] = value?.DeepClone();
            }
        }

        return projected;
    }

    /// <summary>
    /// <c>$expand</c> for one entity at <paramref name="entityPath"/>: a <c>navigation:</c> expression of the type, else
    /// the child collection, view or singleton of that name (stored items, the child's default order). Unknown names
    /// are a 400, as in Graph.
    /// </summary>
    private static GraphResult? Expand(OperationContext operation, TypeDefinition type, JsonObject source, JsonObject target, string entityPath)
    {
        foreach (var name in operation.Query.Expand)
        {
            if (name == "*")
            {
                continue;
            }

            operation.Query.ExpandSelect.TryGetValue(name, out var nestedSelect);
            if (source.TryGetPropertyIgnoreCase(name, out var inline, out var actual))
            {
                // Navigation properties the store keeps inline (e.g. an installation's teamsAppDefinition).
                target[actual!] = SelectNested(inline?.DeepClone(), nestedSelect, "id");
                continue;
            }

            if (type.Navigation.TryGetValue(name, out var expression))
            {
                var stored = operation.Engine.Resolver.GetEntity(operation, entityPath);
                var context = operation.CreateEvalContext(operation.CreateScope().Set("item", stored));
                target[name] = SelectNested(Template.Evaluate(expression, context)?.DeepClone(), nestedSelect, "id");
                continue;
            }

            var path = $"{entityPath}/{Uri.EscapeDataString(name)}";
            var (child, _) = operation.Engine.Resolver.Resolve(operation, path);
            switch (child)
            {
                case { IsEntity: true }:
                    target[name] = child.Entity is null ? null
                        : SelectNested(Annotated(operation, child.Type, Materialize(operation, child.Type, child.Entity)), nestedSelect, child.Type.KeyProperty);
                    break;
                case { Kind: ResourceKind.Collection or ResourceKind.View }:
                    IEnumerable<JsonObject> rows = operation.Engine.Resolver.QueryCollection(operation, path)
                        .Select(e => Annotated(operation, child.Type, Materialize(operation, child.Type, e)));
                    if (child.Definition?.DefaultOrderBy is { Count: > 0 } order)
                    {
                        rows = rows.Order(new RowComparer(order));
                    }

                    target[name] = SelectNested(new JsonArray([.. rows]), nestedSelect, child.Type.KeyProperty);
                    break;
                default:
                    return GraphErrors.BadRequest($"Parsing OData Select and Expand failed: Could not find a property named '{name}' on type '{type.ODataType?.TrimStart('#') ?? type.Name}'.");
            }
        }

        return null;
    }

    /// <summary>
    /// Nested <c>$select</c> of an expanded navigation: each expanded object keeps the selected properties, its key and
    /// its annotations.
    /// </summary>
    private static JsonNode? SelectNested(JsonNode? expanded, IReadOnlyList<string>? select, string keyProperty)
    {
        if (select is not { Count: > 0 } || expanded is null)
        {
            return expanded;
        }

        JsonObject One(JsonObject item)
        {
            var projected = new JsonObject();
            foreach (var (key, value) in item)
            {
                if (key.StartsWith('@') || string.Equals(key, keyProperty, StringComparison.OrdinalIgnoreCase) ||
                    select.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    projected[key] = value?.DeepClone();
                }
            }

            return projected;
        }

        return expanded switch
        {
            JsonObject obj => One(obj),
            JsonArray array => new JsonArray([.. array.Select(i => i is JsonObject o ? One(o) : i?.DeepClone())]),
            _ => expanded,
        };
    }

    /// <summary>Puts <c>@odata.type</c> first for <c>annotate: true</c> types (when the service emits annotations).</summary>
    private static JsonObject Annotated(OperationContext operation, TypeDefinition type, JsonObject row)
    {
        if (!type.Annotate || !operation.Service.Annotations || type.ODataType is not { } odataType || row.ContainsKey("@odata.type"))
        {
            return row;
        }

        var annotated = new JsonObject { ["@odata.type"] = odataType };
        foreach (var (key, value) in row)
        {
            annotated[key] = value?.DeepClone();
        }

        return annotated;
    }

    /// <summary>Path of the top-level collection (entity set) holding entities of <paramref name="type"/>, if any.</summary>
    private static string? EntitySetPath(OperationContext operation, TypeDefinition type) =>
        operation.Service.Resources.Values.FirstOrDefault(r => r.Kind == ResourceKind.Collection && string.Equals(r.TypeName, type.Name, StringComparison.Ordinal)) is { } set
            ? "/" + set.Name
            : null;

    /// <summary>
    /// The request path relative to the service root (<c>/me/chats</c> for <c>/v1.0/me/chats</c>). Empty segments do
    /// not count, as in routing: a client that joins an org URL ending in <c>/</c> with <c>/api/data/…</c> sends
    /// <c>//api/data/v9.2/bots</c>, and Dataverse serves it.
    /// </summary>
    private static string RequestApiPath(OperationContext operation)
    {
        static string Normalized(string value) => "/" + string.Join('/', value.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var root = Normalized(new Uri(operation.ServiceRoot).AbsolutePath).TrimEnd('/');
        var path = Normalized(operation.Uri.AbsolutePath).TrimEnd('/');
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path[root.Length..] : path;
    }

    private static GraphResult? ValidateSelect(TypeDefinition type, IReadOnlyList<string> select)
    {
        if (type.Open || type.Properties.Count == 0)
        {
            return null;
        }

        foreach (var name in select)
        {
            if (!type.Open && !type.Properties.ContainsKey(name) && !type.Computed.ContainsKey(name) &&
                !string.Equals(name, type.KeyProperty, StringComparison.OrdinalIgnoreCase) && name != "*")
            {
                return GraphErrors.BadRequest($"Could not find a property named '{name}' on type '{type.ODataType?.TrimStart('#') ?? type.Name}'.");
            }
        }

        return null;
    }

    /// <summary>
    /// A <c>$filter</c> on a property the (closed) type does not have is a 400, as in Graph. Open types and types that
    /// declare no properties are not checked.
    /// </summary>
    private static GraphResult? ValidateFilter(TypeDefinition type, ODataFilter filter)
    {
        if (type.Open || type.Properties.Count == 0)
        {
            return null;
        }

        foreach (var name in filter.RootMembers)
        {
            if (!type.Properties.ContainsKey(name) && !type.Computed.ContainsKey(name) && !type.Navigation.ContainsKey(name) &&
                !type.Defaults.ContainsKey(name) &&
                !string.Equals(name, type.KeyProperty, StringComparison.OrdinalIgnoreCase) && !name.StartsWith('$') && !name.StartsWith('@'))
            {
                return GraphErrors.BadRequest($"Could not find a property named '{name}' on type '{type.ODataType?.TrimStart('#') ?? type.Name}'.");
            }
        }

        return null;
    }

    private static string NextLink(OperationContext operation, int skip, int top)
    {
        var builder = new StringBuilder(operation.Uri.GetLeftPart(UriPartial.Path));
        var separator = '?';
        foreach (var (key, value) in operation.Query.Parameters)
        {
            var normalized = key.TrimStart('$');
            if (normalized.Equals("skip", StringComparison.OrdinalIgnoreCase) || normalized.Equals("top", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            builder.Append(separator).Append(Uri.EscapeDataString(key).Replace("%24", "$", StringComparison.Ordinal)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        builder.Append(separator).Append("$top=").Append(top).Append("&$skip=").Append(skip);
        return builder.ToString();
    }

    internal sealed class RowComparer(IReadOnlyList<OrderByClause> clauses) : IComparer<JsonObject>
    {
        public int Compare(JsonObject? x, JsonObject? y)
        {
            foreach (var clause in clauses)
            {
                var a = ODataValues.ToScalar(ODataValues.Resolve(x, clause.Path));
                var b = ODataValues.ToScalar(ODataValues.Resolve(y, clause.Path));
                var result = ODataValues.CompareForSort(a is JsonNode ? null : a, b is JsonNode ? null : b);
                if (result != 0)
                {
                    return clause.Descending ? -result : result;
                }
            }

            return 0;
        }
    }
}
