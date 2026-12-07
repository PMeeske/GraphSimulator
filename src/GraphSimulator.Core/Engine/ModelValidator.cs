using System.Text.Json.Nodes;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core;

/// <summary>
/// Load-time validation and compilation of the whole simulation model. Every independent check is combined
/// applicatively, so one run reports <em>all</em> problems with their model paths; compiled programs are
/// cached in <see cref="SimulationEngine.Programs"/> for request-time use.
/// </summary>
internal static class ModelValidator
{
    public static Validation<Unit> Validate(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var model = engine.Model;
        var compiler = engine.Programs;
        var protocols = engine.Handlers.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var checks = new List<Validation<Unit>>();
        foreach (var type in model.Types.Values)
        {
            checks.Add(ValidateType(type, compiler));
        }

        // Permission sets: access maps (read/write/send/...) by principal, plus `deny: {code, message}` and `restrict:`.
        // A scalar key such as `denyCode:` is not part of the DSL and would be ignored silently, so it is an error.
        foreach (var (name, node) in model.Section("permissions") ?? [])
        {
            foreach (var (key, value) in node as JsonObject ?? [])
            {
                var keyPath = $"permissions.{name}.{key}";
                checks.Add(key switch
                {
                    "deny" => Validation.Check(value is JsonObject, keyPath, "Expected deny: { code: ..., message: ... }."),
                    "restrict" => Validation.Check(
                        value is JsonArray list && list.All(r => r is JsonObject o && o["permissions"] is JsonArray && (o["omit"] is JsonArray || o["only"] is JsonArray)),
                        keyPath,
                        "Expected restrict: [ { permissions: [...], omit: [...] | only: [...] } ]."),
                    _ => Validation.Check(
                        value is JsonObject principals && principals.All(p => p.Value is JsonArray),
                        keyPath,
                        $"Unknown permission-set key '{key}': expected an access map ({key}: {{ self|other|app: [permissions] }}), 'deny: {{code, message}}' or 'restrict:'."),
                });
            }
        }

        foreach (var service in model.Services.Values)
        {
            var path = $"services.{service.Name}";
            checks.Add(Validation.Check(service.Hosts.Count > 0, $"{path}.hosts", "At least one host is required."));
            checks.Add(Validation.Check(
                protocols.Contains(service.Protocol),
                $"{path}.protocol",
                $"No handler serves protocol '{service.Protocol}'. Registered: {string.Join(", ", protocols.Order(StringComparer.Ordinal))}."));
            foreach (var resource in service.Resources.Values)
            {
                checks.Add(ValidateResource(resource, model, compiler, $"{path}.resources.{resource.Name}"));
            }

            // With `namespaces:`, a namespace-qualified segment (microsoft.graph.sitePage) routes to the bare name, so a
            // resource declared under its qualified name can never be reached.
            var namespaces = (service.Raw["namespaces"] as JsonArray ?? []).Select(GraphJson.ToText).Where(n => n.Length > 0).ToList();
            if (namespaces.Count > 0)
            {
                checks.AddRange(Walk(service.Resources, $"{path}.resources")
                    .Where(r => namespaces.Any(n => r.Name.StartsWith(n + ".", StringComparison.OrdinalIgnoreCase)))
                    .Select(r => Validation.Error(r.Path,
                        $"Unreachable: '{r.Name}' carries a namespace of this service ({string.Join(", ", namespaces)}), and qualified segments route to the bare name. Declare it as '{r.Name[(r.Name.LastIndexOf('.') + 1)..]}'.")));
            }
        }

        static IEnumerable<(string Name, string Path)> Walk(IReadOnlyDictionary<string, ResourceDefinition> resources, string path)
        {
            foreach (var (name, resource) in resources)
            {
                var here = $"{path}.{name}";
                yield return (name, here);
                foreach (var child in Walk(resource.Children, $"{here}.children").Concat(Walk(resource.CollectionChildren, $"{here}.collectionChildren")))
                {
                    yield return child;
                }
            }
        }

        checks.Add(compiler.Compile(model.Seed, "seed").Map(static _ => Unit.Value));
        checks.AddRange((model.Section("programs") ?? []).Select(p => compiler.Compile(p.Value, $"programs.{p.Key}").Map(static _ => Unit.Value)));
        checks.AddRange(engine.Validators.Select(validator => validator(engine)));
        return Validation.Combine(checks);
    }

    private static Validation<Unit> ValidateType(TypeDefinition type, StepProgramCompiler compiler)
    {
        var path = $"types.{type.Name}";
        var checks = new List<Validation<Unit>>
        {
            compiler.CheckTemplate(type.Defaults, $"{path}.defaults"),
        };
        checks.AddRange(type.Computed.Select(c => compiler.CheckExpression(JsonValue.Create(c.Value), $"{path}.properties.{c.Key}.computed")));
        checks.Add(ValidateHooks(type.Hooks, compiler, $"{path}.hooks"));
        return Validation.Combine(checks);
    }

    private static Validation<Unit> ValidateHooks(JsonObject? hooks, StepProgramCompiler compiler, string path) =>
        Validation.Combine((hooks ?? []).Select(hook =>
            EntityOperations.HookNames.Contains(hook.Key)
                ? compiler.Compile(hook.Value, $"{path}.{hook.Key}").Map(static _ => Unit.Value)
                : Validation.Error($"{path}.{hook.Key}", $"Unknown hook. Known hooks: {string.Join(", ", EntityOperations.HookNames)}.")));

    private static Validation<Unit> ValidateResource(ResourceDefinition resource, SimulationModel model, StepProgramCompiler compiler, string path)
    {
        var checks = new List<Validation<Unit>>();
        if (resource.Permission is { } permission)
        {
            checks.Add(Validation.Check(model.Permissions.ContainsKey(permission), $"{path}.permissions", $"Unknown permission set '{permission}'."));
        }

        switch (resource.Kind)
        {
            case ResourceKind.Collection or ResourceKind.Singleton:
                checks.Add(resource.TypeName is null
                    ? Validation.Error(path, $"A {resource.Kind.ToString().ToLowerInvariant()} needs an entity type.")
                    : CheckType(resource.TypeName, model, path));
                break;
            case ResourceKind.View:
                if (resource.TypeName is not null)
                {
                    checks.Add(CheckType(resource.TypeName, model, $"{path}.view.type"));
                }

                checks.Add(compiler.CheckExpression(resource.ViewWhere is null ? null : JsonValue.Create(resource.ViewWhere), $"{path}.view.where"));
                checks.Add(compiler.CheckTemplate(resource.ViewDefaults, $"{path}.view.defaults"));
                break;
            case ResourceKind.Alias:
                checks.Add(compiler.CheckTemplate(JsonValue.Create(resource.AliasTarget), $"{path}.alias"));
                break;
            case ResourceKind.Action or ResourceKind.Function:
                var section = resource.Kind == ResourceKind.Action ? "action" : "function";
                checks.Add(compiler.Compile(resource.Steps, $"{path}.{section}.steps").Map(static _ => Unit.Value));
                break;
            case ResourceKind.Media:
                checks.Add(compiler.CheckExpression((resource.Raw["media"] as JsonObject)?["expression"], $"{path}.media.expression"));
                break;
        }

        foreach (var (mediaType, converter) in resource.Raw["requestBody"] as JsonObject ?? [])
        {
            checks.Add(compiler.CheckExpression(converter, $"{path}.requestBody.{mediaType}"));
        }

        checks.Add(ValidateHooks(resource.Hooks, compiler, $"{path}.hooks"));
        if (resource.Raw["guard"] is { } guard)
        {
            checks.Add(compiler.Compile(guard, $"{path}.guard").Map(static _ => Unit.Value));
        }
        checks.AddRange(resource.Children.Values.Select(child => ValidateResource(child, model, compiler, $"{path}.children.{child.Name}")));
        checks.AddRange(resource.CollectionChildren.Values.Select(child => ValidateResource(child, model, compiler, $"{path}.collectionChildren.{child.Name}")));
        return Validation.Combine(checks);
    }

    private static Validation<Unit> CheckType(string typeName, SimulationModel model, string path) =>
        Validation.Check(model.Types.ContainsKey(typeName), path, $"Unknown type '{typeName}'.");
}
