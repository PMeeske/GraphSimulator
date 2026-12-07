using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.State;

namespace GraphSimulator.Core;

/// <summary>Where a new entity goes and what surrounds it.</summary>
public sealed record CreateTarget(
    string StorePath,
    TypeDefinition Type,
    ResourceDefinition? Definition,
    JsonObject? Parent,
    JsonObject? Owner,
    bool IsSingleton = false,
    JsonObject? ExtraDefaults = null);

/// <summary>
/// Create/update/delete as async Kleisli pipelines shared by HTTP visitors, DSL steps and seeding:
/// <c>validate → defaults+input → key → required → beforeX hooks → store → afterX hooks</c>.
/// Hooks are DSL programs and may await I/O, so every operation returns a <see cref="ValueTask{TResult}"/>
/// (completed synchronously when no hook awaits anything).
/// </summary>
/// <remarks>
/// Hook programs (YAML lists or pipe strings) are declared on the type (<c>types.x.hooks</c>) and on the
/// resource (<c>resources...hooks</c>); the type's program runs first. <b>Any halt in a hook — an error or
/// an explicit <c>respond</c>/<c>return</c> — ends the operation and becomes the response.</b> Halts in
/// <c>after*</c> hooks happen after the store write, which is not rolled back: validate in <c>before*</c> hooks.
/// </remarks>
public sealed class EntityOperations(SimulationEngine engine)
{
    /// <summary>Hidden field recording the DSL type name of a stored entity.</summary>
    public const string TypeField = "_type";

    public static readonly IReadOnlySet<string> HookNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "beforeCreate", "afterCreate", "beforeUpdate", "afterUpdate", "beforeDelete", "afterDelete",
    };

    private const int MaxHookDepth = 16;

    // Hook nesting along the current logical call flow (AsyncLocal: continuations may change threads).
    private static readonly AsyncLocal<int> HookDepth = new();

    public ValueTask<Result<JsonObject>> CreateAsync(OperationContext operation, CreateTarget target, JsonObject input, bool trusted)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(input);
        var type = target.Type;
        // Clients never set hidden (`_`) state, even on open types (membership lists, secrets, bot bindings):
        // only trusted DSL creates may. Hooks see the sanitized input too.
        if (!trusted && input.Any(p => GraphJson.IsHidden(p.Key)))
        {
            input = new JsonObject(input.Where(p => !GraphJson.IsHidden(p.Key)).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        }

        return
            from validated in trusted ? Result.Ok() : ValidateInput(type, input)
            let entity = new JsonObject { [TypeField] = type.Name }
            let scope = HookScope(operation, entity, input, target.Parent, target.Owner)
            let built = Populate(operation, target, entity, input, scope)
            from complete in trusted ? Result.Ok() : RequireProperties(type, built)
            from before in RunHooksAsync(operation, "beforeCreate", type, target.Definition, scope)
            from stored in Store(target, built)
            let recorded = Record(operation, ChangeKind.Created, type, before: null, after: stored)
            from after in RunHooksAsync(operation, "afterCreate", type, target.Definition, scope)
            select stored;
    }

    /// <summary>Applies a patch. HTTP PATCH replaces top-level properties; DSL updates may deep-merge.</summary>
    public ValueTask<Result<JsonObject>> UpdateAsync(
        OperationContext operation,
        JsonObject entity,
        TypeDefinition type,
        ResourceDefinition? definition,
        JsonObject patch,
        bool trusted,
        bool deepMerge = false,
        JsonObject? parent = null,
        JsonObject? owner = null,
        bool runHooks = true)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(patch);
        var scope = HookScope(operation, entity, patch, parent, owner).Set("changes", patch.DeepClone());
        return
            from validated in trusted ? Result.Ok() : ValidateInput(type, patch)
            from before in runHooks ? RunHooksAsync(operation, "beforeUpdate", type, definition, scope) : NoHooks()
            let snapshot = (JsonObject)entity.DeepClone()
            let applied = Apply(entity, patch, deepMerge, trusted)
            let recorded = Record(operation, ChangeKind.Updated, type, snapshot, applied)
            from after in runHooks ? RunHooksAsync(operation, "afterUpdate", type, definition, scope) : NoHooks()
            select applied;
    }

    public ValueTask<Result<Unit>> DeleteAsync(
        OperationContext operation,
        JsonObject entity,
        TypeDefinition type,
        ResourceDefinition? definition,
        JsonObject? parent = null,
        JsonObject? owner = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(type);
        var scope = HookScope(operation, entity, null, parent, owner);
        return
            from before in RunHooksAsync(operation, "beforeDelete", type, definition, scope)
            let snapshot = (JsonObject)entity.DeepClone()
            let removed = engine.Store.Delete(entity)
            let recorded = removed ? Record(operation, ChangeKind.Deleted, type, snapshot, after: null) : Unit.Value
            from after in RunHooksAsync(operation, "afterDelete", type, definition, scope)
            select Unit.Value;
    }

    /// <summary>
    /// Journals a committed change (see <see cref="ChangeFeed"/>) with its actor and agent attribution. No-op updates
    /// are not journaled, so a delta round never reports an entity that did not change.
    /// </summary>
    private Unit Record(OperationContext operation, ChangeKind kind, TypeDefinition type, JsonObject? before, JsonObject? after)
    {
        var source = after ?? before;
        if (engine.IsSeeding || source is null || GraphJson.AsString(source[ResourceStore.PathField]) is not { } path)
        {
            return Unit.Value;
        }

        if (kind == ChangeKind.Updated && JsonNode.DeepEquals(before, after))
        {
            return Unit.Value;
        }

        var activation = AgentActivation.Current;
        engine.Changes.Append(
            kind,
            path,
            GraphJson.AsString(source[ResourceStore.KeyField]) ?? string.Empty,
            type.Name,
            before,
            after?.DeepClone() as JsonObject,
            operation.Caller.ObjectId,
            activation?.AgentId,
            activation?.Hop ?? 0,
            operation.RequestId);
        return Unit.Value;
    }

    /// <summary>Writability, type and enum checks for client-supplied properties.</summary>
    public static Result<Unit> ValidateInput(TypeDefinition type, JsonObject input)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(input);
        if (type.Open)
        {
            return Result.Ok();
        }

        var typeName = type.ODataType?.TrimStart('#') ?? type.Name;
        foreach (var (name, value) in input)
        {
            if (name.StartsWith('@'))
            {
                continue; // OData annotations such as @odata.type are accepted and ignored
            }

            if (!type.Properties.TryGetValue(name, out var property) || property.ReadOnly || GraphJson.IsHidden(name))
            {
                return Result.Halt<Unit>(GraphErrors.BadRequest($"Property '{name}' does not exist on type '{typeName}' or is read-only.", "ErrorInvalidProperty"));
            }

            if (value is null)
            {
                continue;
            }

            var ok = property.Type switch
            {
                "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
                "datetime" => value is JsonValue d && d.GetValueKind() == JsonValueKind.String && Parsing.ODataValues.TryParseDate(d.GetValue<string>(), out _),
                "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
                "number" or "integer" => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number,
                "object" => value is JsonObject,
                "array" => value is JsonArray,
                _ => true,
            };
            if (!ok)
            {
                return Result.Halt<Unit>(GraphErrors.BadRequest($"Invalid value for property '{name}': expected {property.Type}.", "ErrorInvalidProperty"));
            }

            if (property.Enum.Count > 0 && GraphJson.AsString(value) is { } text &&
                !property.Enum.Contains(text, StringComparer.OrdinalIgnoreCase))
            {
                return Result.Halt<Unit>(GraphErrors.BadRequest($"Invalid value '{text}' for property '{name}'. Allowed: {string.Join(", ", property.Enum)}.", "ErrorInvalidProperty"));
            }
        }

        return Result.Ok();
    }

    private static JsonObject Populate(OperationContext operation, CreateTarget target, JsonObject entity, JsonObject input, Scope scope)
    {
        var context = operation.CreateEvalContext(scope);
        foreach (var (name, template) in target.Type.Defaults)
        {
            entity[name] = Template.Render(template, context);
        }

        foreach (var (name, template) in target.ExtraDefaults ?? [])
        {
            entity[name] = Template.Render(template, context);
        }

        foreach (var (name, value) in input)
        {
            if (!name.StartsWith('@'))
            {
                entity[name] = value?.DeepClone();
            }
        }

        if (entity[target.Type.KeyProperty] is null)
        {
            entity[target.Type.KeyProperty] = IdGenerators.New(target.Type.IdFormat);
        }

        return entity;
    }

    private static Result<Unit> RequireProperties(TypeDefinition type, JsonObject entity) =>
        type.Properties.Values.FirstOrDefault(p => p.Required && entity[p.Name] is null) is { } missing
            ? Result.Halt<Unit>(GraphErrors.BadRequest($"The property '{missing.Name}' is required.", "ErrorInvalidRequest"))
            : Result.Ok();

    private Result<JsonObject> Store(CreateTarget target, JsonObject entity)
    {
        var store = engine.Store;
        if (target.IsSingleton)
        {
            return Result.Ok(store.SetSingleton(target.StorePath, entity));
        }

        var key = GraphJson.ToText(entity[target.Type.KeyProperty]);
        return store.Get(target.StorePath, key) is not null
            ? Result.Halt<JsonObject>(GraphErrors.Conflict("ErrorItemAlreadyExists", $"An entity with the key '{key}' already exists."))
            : Result.Ok(store.Put(target.StorePath, key, entity));
    }

    /// <summary>
    /// Client patches never touch hidden (<c>_</c>) or annotation (<c>@</c>) properties; trusted DSL updates may
    /// (membership lists, secrets, ETags), except the store's own bookkeeping fields.
    /// </summary>
    private static JsonObject Apply(JsonObject entity, JsonObject patch, bool deepMerge, bool trusted)
    {
        foreach (var (name, value) in patch.ToList())
        {
            var system = name is ResourceStore.PathField or ResourceStore.KeyField or TypeField;
            if (system || (!trusted && (name.StartsWith('@') || GraphJson.IsHidden(name))))
            {
                continue;
            }

            if (deepMerge && value is JsonObject childPatch && entity[name] is JsonObject existing)
            {
                GraphJson.DeepMerge(existing, childPatch);
            }
            else
            {
                entity[name] = value?.DeepClone();
            }
        }

        return entity;
    }

    private static Scope HookScope(OperationContext operation, JsonObject item, JsonObject? input, JsonObject? parent, JsonObject? owner) =>
        operation.CreateScope()
            .Set("item", item)
            .Set("input", input?.DeepClone())
            .Set("parent", parent)
            .Set("owner", owner);

    private static ValueTask<Result<Unit>> NoHooks() => Result.Ok().AsAsync();

    private ValueTask<Result<Unit>> RunHooksAsync(OperationContext operation, string hook, TypeDefinition type, ResourceDefinition? definition, Scope scope)
    {
        var typeProgram = type.Hooks[hook];
        var resourceProgram = definition?.Hooks?[hook];
        if (typeProgram is null && resourceProgram is null)
        {
            return NoHooks();
        }

        if (HookDepth.Value >= MaxHookDepth)
        {
            throw new DslException($"Hook recursion limit ({MaxHookDepth}) exceeded in '{hook}' of type '{type.Name}'.");
        }

        var programs = engine.Programs;
        var arrow = programs.GetOrCompile(typeProgram, $"types.{type.Name}.hooks.{hook}")
            .Then(programs.GetOrCompile(resourceProgram, $"{definition?.Path}.hooks.{hook}"));
        return RunAsync(arrow, new StepContext { Engine = engine, Operation = operation, Scope = scope });
    }

    private static async ValueTask<Result<Unit>> RunAsync(StepArrow arrow, StepContext context)
    {
        HookDepth.Value++;
        try
        {
            return (await arrow(context).ConfigureAwait(false)).Map(static _ => Unit.Value);
        }
        finally
        {
            HookDepth.Value--;
        }
    }
}
