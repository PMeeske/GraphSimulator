using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Ast;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.OData;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Visitors;

/// <summary>GET: read collections, views, entities, singletons, media; invoke functions.</summary>
public sealed class GetGraphVisitor : GraphVisitorBase
{
    protected override ValueTask<GraphResult> OnCollection(CollectionNode node, TraversalState state) =>
        Done(ODataWriter.Collection(state, TypeOf(state, node), Visible(node.Definition, state, CurrentItems(state)), node.Definition));

    protected override ValueTask<GraphResult> OnView(ViewNode node, TraversalState state) =>
        Done(ODataWriter.Collection(state, TypeOf(state, node), Visible(node.Definition, state, CurrentItems(state)), node.Definition));

    protected override ValueTask<GraphResult> OnEntity(EntityNode node, TraversalState state, JsonObject entity) =>
        Done(ODataWriter.Entity(state, state.EntityType!, entity));

    protected override ValueTask<GraphResult> OnSingleton(SingletonNode node, TraversalState state, JsonObject entity) =>
        Done(ODataWriter.Entity(state, state.EntityType!, entity));

    protected override ValueTask<GraphResult> OnOperation(OperationNode node, TraversalState state) =>
        OperationInvoker.InvokeAsync(node, state);

    protected override ValueTask<GraphResult> OnMedia(MediaNode node, TraversalState state, JsonObject entity)
    {
        var def = node.Definition!;
        var media = def.Raw["media"] as JsonObject;

        var contentType = def.MediaContentType is { } property
            ? GraphJson.ToText(Parsing.ODataValues.Resolve(entity, GraphJson.SplitPath(property)))
            : GraphJson.AsString(media?["contentType"]);
        contentType = string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType;

        // `media: { expression: ..., contentType: ... }` renders the stream from the entity (e.g. a message's MIME).
        var content = GraphJson.AsString(media?["expression"]) is { } expression
            ? GraphJson.ToText(Dsl.Template.Evaluate(expression, state.Operation.CreateEvalContext(
                state.Operation.CreateScope().Set("item", entity).Set("owner", state.Owner).Set("parent", state.ParentEntity))))
            : GraphJson.ToText(entity[def.MediaProperty!]);

        // `encoding: base64`: the stored value is base64 (Graph's Edm.Binary, e.g. contentBytes); the stream is its bytes.
        if (string.Equals(GraphJson.AsString(media?["encoding"]), "base64", StringComparison.OrdinalIgnoreCase))
        {
            var buffer = new byte[content.Length];
            if (Convert.TryFromBase64String(content, buffer, out var written))
            {
                return Done(GraphResult.Binary(HttpStatusCode.OK, buffer.AsMemory(0, written), contentType));
            }
        }

        return Done(GraphResult.Content(HttpStatusCode.OK, content, contentType));
    }
}

/// <summary>POST: create in collections/views, invoke actions.</summary>
public sealed class PostGraphVisitor : GraphVisitorBase
{
    protected override ValueTask<GraphResult> OnCollection(CollectionNode node, TraversalState state) =>
        CreateAsync(node, state, extraDefaults: null);

    protected override ValueTask<GraphResult> OnView(ViewNode node, TraversalState state) =>
        CreateAsync(node, state, node.Definition!.ViewDefaults);

    protected override ValueTask<GraphResult> OnOperation(OperationNode node, TraversalState state) =>
        OperationInvoker.InvokeAsync(node, state);

    private ValueTask<GraphResult> CreateAsync(IGraphNode node, TraversalState state, JsonObject? extraDefaults)
    {
        var trusted = state.Operation.Trusted;
        var input = state.Operation.Body as JsonObject;
        if (input is null && ConvertBody(node.Definition, state) is { } converted)
        {
            // A simulator-produced payload (e.g. a message parsed from MIME) may carry hidden fields.
            input = converted;
            trusted = true;
        }

        if (input is null)
        {
            return Done(GraphErrors.EmptyPayload());
        }

        var type = TypeOf(state, node);
        var target = new CreateTarget(state.StorePath, type, node.Definition, state.ParentEntity, state.Owner, ExtraDefaults: extraDefaults);
        return state.Operation.Engine.Entities.CreateAsync(state.Operation, target, input, trusted)
            .Map(entity => ODataWriter.Entity(
                state, type, entity, HttpStatusCode.Created,
                $"{state.Operation.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/{Uri.EscapeDataString(GraphJson.ToText(entity[type.KeyProperty]))}"))
            .Collapse();
    }

    /// <summary>
    /// <c>requestBody: { text/plain: expression }</c> — non-JSON create payloads (Graph's base64 MIME message upload)
    /// are converted to the entity's JSON input by a DSL expression over <c>rawBody</c>/<c>contentType</c>.
    /// </summary>
    internal static JsonObject? ConvertBody(ResourceDefinition? definition, TraversalState state)
    {
        var operation = state.Operation;
        if (definition?.Raw["requestBody"] is not JsonObject converters || operation.RawBody is null)
        {
            return null;
        }

        var mediaType = (operation.ContentType ?? string.Empty).Split(';')[0].Trim();
        var expression = converters.FirstOrDefault(c => string.Equals(c.Key, mediaType, StringComparison.OrdinalIgnoreCase)).Value;
        if (GraphJson.AsString(expression) is not { } text)
        {
            return null;
        }

        var scope = operation.CreateScope().Set("owner", state.Owner).Set("parent", state.ParentEntity);
        return Dsl.Template.Evaluate(text, operation.CreateEvalContext(scope)) as JsonObject;
    }
}

/// <summary>PATCH: update entities and singletons (top-level property replacement).</summary>
public sealed class PatchGraphVisitor : GraphVisitorBase
{
    // Actions declared with `method: PATCH|PUT|DELETE` (e.g. OneDrive path addressing) dispatch here.
    protected override ValueTask<GraphResult> OnOperation(OperationNode node, TraversalState state) =>
        OperationInvoker.InvokeAsync(node, state);

    protected override ValueTask<GraphResult> OnEntity(EntityNode node, TraversalState state, JsonObject entity) =>
        UpdateAsync(node, state, entity);

    protected override ValueTask<GraphResult> OnSingleton(SingletonNode node, TraversalState state, JsonObject entity) =>
        UpdateAsync(node, state, entity);

    private ValueTask<GraphResult> UpdateAsync(IGraphNode node, TraversalState state, JsonObject entity)
    {
        if (state.Operation.Body is not JsonObject patch)
        {
            return Done(GraphErrors.EmptyPayload());
        }

        var type = state.EntityType!;
        return state.Operation.Engine.Entities.UpdateAsync(
                state.Operation, entity, type, node.Definition, patch, state.Operation.Trusted,
                deepMerge: false, parent: state.ParentEntity, owner: state.Owner)
            .Map(updated => type.UpdateResponse.Equals("noContent", StringComparison.OrdinalIgnoreCase)
                ? GraphResult.NoContent()
                : ODataWriter.Entity(state, type, updated))
            .Collapse();
    }
}

/// <summary>
/// PUT: upload media content (e.g. <c>/drive/items/{id}/content</c>) and, for collections declaring
/// <c>upsert:</c>, create-or-replace entities by key (Copilot connector items, Key Vault secrets).
/// </summary>
public sealed class PutGraphVisitor : GraphVisitorBase
{
    // Actions declared with `method: PATCH|PUT|DELETE` (e.g. OneDrive path addressing) dispatch here.
    protected override ValueTask<GraphResult> OnOperation(OperationNode node, TraversalState state) =>
        OperationInvoker.InvokeAsync(node, state);

    public override ValueTask<GraphResult> VisitEntity(EntityNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        var def = node.Definition!;
        if (!node.IsTerminal || def.Raw["upsert"] is not { } upsert || GraphJson.AsBool(upsert) == false)
        {
            return base.VisitEntity(node, state);
        }

        return Terminal(node, state, s => UpsertAsync(node, s, upsert));
    }

    private ValueTask<GraphResult> UpsertAsync(EntityNode node, TraversalState state, JsonNode upsert)
    {
        if (state.Operation.Body is not JsonObject input)
        {
            return Done(GraphErrors.EmptyPayload());
        }

        var def = node.Definition!;
        var operation = state.Operation;
        var type = TypeOf(state, node);
        var existing = FindEntity(state, def, node.Key);
        if (existing is not null)
        {
            return operation.Engine.Entities.UpdateAsync(operation, existing, type, def, input, operation.Trusted, parent: state.ParentEntity, owner: state.Owner)
                .Map(updated => ODataWriter.Entity(state, type, updated))
                .Collapse();
        }

        var createdStatus = GraphJson.AsNumber((upsert as JsonObject)?["createdStatus"]) is { } s ? (HttpStatusCode)(int)s : HttpStatusCode.OK;
        var target = new CreateTarget(state.StorePath, type, def, state.ParentEntity, state.Owner,
            ExtraDefaults: new JsonObject { [type.KeyProperty] = node.Key.Replace("${", "$${", StringComparison.Ordinal) });
        return operation.Engine.Entities.CreateAsync(operation, target, input, operation.Trusted)
            .Map(entity => ODataWriter.Entity(state, type, entity, createdStatus))
            .Collapse();
    }

    protected override ValueTask<GraphResult> OnMedia(MediaNode node, TraversalState state, JsonObject entity)
    {
        var def = node.Definition!;
        var operation = state.Operation;

        // `encoding: base64` keeps the uploaded bytes exactly (photos, binary files); otherwise the body is stored as text.
        var base64 = string.Equals(GraphJson.AsString((def.Raw["media"] as JsonObject)?["encoding"]), "base64", StringComparison.OrdinalIgnoreCase);
        var content = base64
            ? Convert.ToBase64String(operation.RawBodyBytes ?? System.Text.Encoding.UTF8.GetBytes(operation.RawBody ?? string.Empty))
            : operation.RawBody ?? string.Empty;
        var patch = new JsonObject { [def.MediaProperty!] = content };
        var type = state.EntityType ?? state.Operation.Engine.Model.ResolveType(GraphJson.AsString(entity[EntityOperations.TypeField]));
        return state.Operation.Engine.Entities.UpdateAsync(
                state.Operation, entity, type, null, patch, trusted: true, parent: state.ParentEntity, owner: state.Owner)
            .Map(updated => ODataWriter.Entity(state, type, updated))
            .Collapse();
    }
}

/// <summary>DELETE: remove entities (cascading to everything stored beneath them).</summary>
public sealed class DeleteGraphVisitor : GraphVisitorBase
{
    // Actions declared with `method: PATCH|PUT|DELETE` (e.g. OneDrive path addressing) dispatch here.
    protected override ValueTask<GraphResult> OnOperation(OperationNode node, TraversalState state) =>
        OperationInvoker.InvokeAsync(node, state);

    protected override ValueTask<GraphResult> OnEntity(EntityNode node, TraversalState state, JsonObject entity) =>
        state.Operation.Engine.Entities.DeleteAsync(state.Operation, entity, state.EntityType!, node.Definition, state.ParentEntity, state.Owner)
            .Map(static _ => GraphResult.NoContent())
            .Collapse();
}

/// <summary>Runs the DSL steps of actions and functions.</summary>
internal static class OperationInvoker
{
    public static async ValueTask<GraphResult> InvokeAsync(OperationNode node, TraversalState state)
    {
        var def = node.Definition!;
        var operation = state.Operation;
        var scope = operation.CreateScope()
            .Set("item", state.Entity)
            .Set("parent", state.Entity ?? state.ParentEntity)
            .Set("owner", state.Owner);
        var program = operation.Engine.Programs.GetOrCompile(def.Steps, def.Path);
        var opSpec = def.Raw[node.IsAction ? "action" : "function"] as JsonObject;
        if (!node.IsAction && GraphJson.AsBool(opSpec?["delta"]) == true)
        {
            // `delta: true` on a collection/view: Graph change tracking over the change journal.
            var collection = def.Parent;
            return DeltaWriter.Write(state, operation.Engine.Model.ResolveType(collection?.TypeName), collection);
        }

        var status = GraphJson.AsNumber(opSpec?["status"]) is { } s ? (HttpStatusCode)(int)s : HttpStatusCode.NoContent;

        // A program that completes without halting yields the declared status (default 204 No Content).
        var outcome = await program(new StepContext { Engine = operation.Engine, Operation = operation, Scope = scope }).ConfigureAwait(false);
        var result = outcome.Map(_ => GraphResult.Json(status, null)).Collapse();
        return node.IsAction ? RenderActionResult(opSpec, state, result) : ApplyQueryOptions(def, state, result);
    }

    /// <summary>
    /// An action that declares <c>returns: type</c> and answers with an entity (e.g. <c>message/move</c>, 201) returns
    /// the full representation of that type, computed properties included, like a GET of the entity.
    /// </summary>
    private static GraphResult RenderActionResult(JsonObject? opSpec, TraversalState state, GraphResult result)
    {
        if (GraphJson.AsString(opSpec?["returns"]) is not { } returns || !result.IsSuccess || result.Body is not JsonObject body ||
            result.Headers.ContainsKey("Content-Type") || (body.Count == 1 && body.ContainsKey("value")))
        {
            return result;
        }

        var rendered = ODataWriter.Entity(state, state.Operation.Engine.Model.ResolveType(returns), body, result.StatusCode);
        foreach (var (name, value) in result.Headers)
        {
            rendered.WithHeader(name, value);
        }

        return rendered;
    }

    /// <summary>
    /// Functions (GET) get the full OData treatment on what they return: a <c>{ value: [...] }</c> result honours
    /// <c>$select/$filter/$orderby/$top/$skip/$count/$search</c> and paging; a single object honours <c>$select</c>.
    /// The element type is <c>function.returns</c> (open type when omitted).
    /// </summary>
    private static GraphResult ApplyQueryOptions(ResourceDefinition def, TraversalState state, GraphResult result)
    {
        if (result.StatusCode != HttpStatusCode.OK || result.Body is not JsonObject body || result.Headers.ContainsKey("Content-Type"))
        {
            return result;
        }

        var model = state.Operation.Engine.Model;
        var type = model.ResolveType(GraphJson.AsString(def.Raw["function"]?["returns"]) ?? "functionResult");
        if (body.Count == 1 && body["value"] is JsonArray items && items.All(i => i is JsonObject))
        {
            return ODataWriter.Collection(state, type, [.. items.Cast<JsonObject>()], def);
        }

        return body.ContainsKey("value") && body.Count == 1 ? result : ODataWriter.Entity(state, type, body);
    }
}

/// <summary>
/// Captures the resolved target of an API path (used by DSL steps and store functions). Synchronous: resolution is
/// trusted, so no <c>guard:</c> program ever runs, and it only navigates and reads the store.
/// </summary>
internal sealed class ResolveVisitor : GraphVisitorBase<GraphResult>
{
    private static readonly GraphResult Captured = GraphResult.NoContent();

    public ResolvedTarget? Target { get; private set; }

    protected override GraphResult Done(GraphResult result) => result;

    protected override GraphResult Guarded(ResourceDefinition? definition, TraversalState state, Func<TraversalState, GraphResult> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return GuardHolder(definition, state) is null
            ? next(state)
            : throw new InvalidOperationException("Path resolution must run as a trusted operation.");
    }

    public override GraphResult VisitSingleton(SingletonNode node, TraversalState state)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!node.IsTerminal)
        {
            return base.VisitSingleton(node, state);
        }

        // A missing terminal singleton is still a valid target (e.g. to create it).
        var def = node.Definition!;
        var path = StorePaths.Combine(state.StorePath, def.Name);
        var type = state.Operation.Engine.Model.ResolveType(def.TypeName);
        Target = new ResolvedTarget(ResourceKind.Singleton, path, def, type, state.Operation.Engine.Store.GetSingleton(path), state.Entity, state.Owner, null)
        {
            IsEntity = true,
        };
        return Captured;
    }

    protected override GraphResult OnCollection(CollectionNode node, TraversalState state) =>
        Capture(ResourceKind.Collection, node, state, null);

    protected override GraphResult OnView(ViewNode node, TraversalState state) =>
        Capture(ResourceKind.View, node, state, null);

    protected override GraphResult OnEntity(EntityNode node, TraversalState state, JsonObject entity) =>
        Capture(node.Definition!.Kind == ResourceKind.View ? ResourceKind.View : ResourceKind.Collection, node, state, entity, isEntity: true);

    protected override GraphResult OnSingleton(SingletonNode node, TraversalState state, JsonObject entity) =>
        Capture(ResourceKind.Singleton, node, state, entity);

    private GraphResult Capture(ResourceKind kind, IGraphNode node, TraversalState state, JsonObject? entity, bool isEntity = false)
    {
        var type = isEntity ? state.EntityType! : TypeOf(state, node);
        Target = new ResolvedTarget(kind, state.StorePath, node.Definition, type, entity, state.ParentEntity, state.Owner, state.ViewWhere)
        {
            IsEntity = isEntity,
        };
        return Captured;
    }
}

/// <summary>Outcome of resolving an API path against the model and store.</summary>
public sealed record ResolvedTarget(
    ResourceKind Kind,
    string StorePath,
    ResourceDefinition? Definition,
    TypeDefinition Type,
    JsonObject? Entity,
    JsonObject? Parent,
    JsonObject? Owner,
    string? ViewWhere)
{
    /// <summary>True when the path addressed a single entity (key segment or singleton).</summary>
    public bool IsEntity { get; init; }
}
