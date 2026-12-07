using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.State;
using GraphSimulator.Core.Visitors;

namespace GraphSimulator.Core.OData;

/// <summary>
/// Microsoft Graph delta queries over any collection or view (<c>delta: true</c> in the DSL), backed by the engine's
/// <see cref="ChangeFeed"/>:
/// <list type="bullet">
/// <item>A round without <c>$deltatoken</c> returns every entity in scope; one with a token returns the entities that
/// changed since, plus <c>{ id, "@removed": { reason: deleted } }</c> for those that left the scope (deleted, or moved
/// out of a view such as a mail folder).</item>
/// <item>Pages honour <c>Prefer: odata.maxpagesize</c> and link with <c>@odata.nextLink</c> (<c>$skiptoken</c>); the last
/// page carries <c>@odata.deltaLink</c> whose token is the journal position captured when the round started, so changes
/// made while paging are reported again in the next round (at-least-once, like Graph).</item>
/// <item>Tokens older than the journal's retained history get 410 <c>SyncStateNotFound</c>, telling the client to resync.</item>
/// </list>
/// </summary>
internal static class DeltaWriter
{
    private const int DefaultPageSize = 50;

    public static GraphResult Write(TraversalState state, TypeDefinition type, ResourceDefinition? collection)
    {
        var operation = state.Operation;
        var feed = operation.Engine.Changes;
        var query = operation.Query;

        long? from = null;
        var capture = feed.Current;
        var offset = 0;
        if ((query.Get("$skiptoken") ?? query.Get("skiptoken")) is { Length: > 0 } skipToken)
        {
            if (!TryReadSkipToken(skipToken, out from, out capture, out offset))
            {
                return GraphErrors.BadRequest("The skip token is invalid.", "ErrorInvalidSkipToken");
            }
        }
        else if ((query.Get("$deltatoken") ?? query.Get("deltatoken")) is { Length: > 0 } deltaToken)
        {
            if (deltaToken.Equals("latest", StringComparison.OrdinalIgnoreCase))
            {
                // Graph: start tracking from now without returning current state.
                return Page(state, type, [], null, capture, 0, int.MaxValue);
            }

            if (!long.TryParse(deltaToken, NumberStyles.None, CultureInfo.InvariantCulture, out var token) || token > feed.Current)
            {
                return GraphErrors.BadRequest("The delta token is invalid.", "ErrorInvalidDeltaToken");
            }

            from = token;
        }

        if (from is { } since && since < feed.Floor)
        {
            return GraphResult.Error(HttpStatusCode.Gone, "SyncStateNotFound",
                "The sync state generation is not found or has expired. Restart the synchronization without a delta token.");
        }

        var rows = from is { } start ? Changed(state, type, start, capture) : Current(state, type, collection);
        return Page(state, type, rows, from, capture, offset, PageSize(operation, collection));
    }

    /// <summary>Every entity currently in scope (the initial round).</summary>
    private static List<JsonObject> Current(TraversalState state, TypeDefinition type, ResourceDefinition? collection)
    {
        var operation = state.Operation;
        IEnumerable<JsonObject> rows = CurrentItems(state).Select(e => ODataWriter.Materialize(operation, type, e));
        if (operation.Query.Filter is { } filter)
        {
            rows = rows.Where(r => filter.Evaluate(r, operation.Engine.Functions));
        }

        if (collection?.DefaultOrderBy is { Count: > 0 } order)
        {
            rows = rows.Order(new ODataWriter.RowComparer(order));
        }

        return [.. rows];
    }

    /// <summary>Net effect per entity of the journaled changes in <c>(from, to]</c> on this scope.</summary>
    private static List<JsonObject> Changed(TraversalState state, TypeDefinition type, long from, long to)
    {
        var operation = state.Operation;
        var store = operation.Engine.Store;
        var firstChange = new Dictionary<string, EntityChange>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var change in operation.Engine.Changes.Between(from, to))
        {
            if (!string.Equals(change.StorePath, state.StorePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (firstChange.TryAdd(change.Key, change))
            {
                order.Add(change.Key);
            }
            else
            {
                // Report each entity once, at the position of its latest change.
                order.Remove(change.Key);
                order.Add(change.Key);
            }
        }

        var rows = new List<JsonObject>();
        foreach (var key in order)
        {
            var current = store.Get(state.StorePath, key);
            if (current is not null && InScope(state, current))
            {
                var row = ODataWriter.Materialize(operation, type, current);
                if (operation.Query.Filter is not { } filter || filter.Evaluate(row, operation.Engine.Functions))
                {
                    rows.Add(row);
                }

                continue;
            }

            var before = firstChange[key].Before;
            if (before is not null && InScope(state, before))
            {
                var removed = new JsonObject();
                if (type.ODataType is { } odataType)
                {
                    removed["@odata.type"] = odataType;
                }

                removed[type.KeyProperty] = before[type.KeyProperty]?.DeepClone() ?? key;
                removed["@removed"] = new JsonObject { ["reason"] = "deleted" };
                rows.Add(removed);
            }
        }

        return rows;
    }

    private static GraphResult Page(TraversalState state, TypeDefinition type, List<JsonObject> rows, long? from, long capture, int offset, int pageSize)
    {
        var operation = state.Operation;
        var page = rows.Skip(offset).Take(pageSize).ToList();
        var payload = new JsonObject
        {
            ["@odata.context"] = ODataWriter.ContextUrl(operation, $"{state.ContextPath}/$delta", operation.Query.Select, entity: false),
        };

        var value = new JsonArray();
        foreach (var row in page)
        {
            value.Add(row.ContainsKey("@removed") ? row : ODataWriter.Project(row, operation.Query.Select, type));
        }

        payload["value"] = value;
        var next = offset + page.Count;
        if (next < rows.Count)
        {
            payload["@odata.nextLink"] = Link(operation, "$skiptoken", WriteSkipToken(from, capture, next));
        }
        else
        {
            payload["@odata.deltaLink"] = Link(operation, "$deltatoken", capture.ToString(CultureInfo.InvariantCulture));
        }

        var result = GraphResult.Ok(payload);
        if (MaxPageSize(operation) is { } preferred)
        {
            result.WithHeader("Preference-Applied", $"odata.maxpagesize={preferred}");
        }

        return result;
    }

    /// <summary>Same path and query options (<c>$select</c>, <c>$filter</c>, ...), with the round state replaced.</summary>
    private static string Link(OperationContext operation, string name, string value)
    {
        var builder = new StringBuilder(operation.Uri.GetLeftPart(UriPartial.Path));
        var separator = '?';
        foreach (var (key, parameter) in operation.Query.Parameters)
        {
            if (key.TrimStart('$').ToLowerInvariant() is "skiptoken" or "deltatoken")
            {
                continue;
            }

            builder.Append(separator).Append(Uri.EscapeDataString(key).Replace("%24", "$", StringComparison.Ordinal)).Append('=').Append(Uri.EscapeDataString(parameter));
            separator = '&';
        }

        return builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value)).ToString();
    }

    private static int PageSize(OperationContext operation, ResourceDefinition? collection) =>
        MaxPageSize(operation) ?? operation.Query.Top ?? collection?.PageSize ?? DefaultPageSize;

    private static int? MaxPageSize(OperationContext operation)
    {
        foreach (var preference in (operation.Headers.GetValueOrDefault("Prefer") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries))
        {
            var parts = preference.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Equals("odata.maxpagesize", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size > 0)
            {
                return size;
            }
        }

        return null;
    }

    private static string WriteSkipToken(long? from, long capture, int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"d1|{from?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{capture}|{offset}")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryReadSkipToken(string token, out long? from, out long capture, out int offset)
    {
        from = null;
        capture = 0;
        offset = 0;
        try
        {
            var padded = token.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('|');
            if (parts.Length != 4 || parts[0] != "d1" ||
                !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out capture) ||
                !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out offset))
            {
                return false;
            }

            if (parts[1] != "-")
            {
                if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
                {
                    return false;
                }

                from = start;
            }

            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static IReadOnlyList<JsonObject> CurrentItems(TraversalState state)
    {
        var items = state.Operation.Engine.Store.List(state.StorePath);
        return state.ViewWhere is null ? items : [.. items.Where(e => InScope(state, e))];
    }

    private static bool InScope(TraversalState state, JsonObject entity)
    {
        if (state.ViewWhere is not { } where)
        {
            return true;
        }

        var scope = state.Operation.CreateScope().Set("parent", state.ParentEntity).Set("item", entity);
        var context = state.Operation.CreateEvalContext(scope);
        return GraphJson.IsTruthy(Dsl.Template.Evaluate(where, new Dsl.EvalContext { Scope = context.Scope, It = entity, Functions = context.Functions, Host = context.Host }));
    }
}
