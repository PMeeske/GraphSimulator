using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Azure;

/// <summary>Per-type fidelity from <c>azure.providers.{ns}.resourceTypes.{type}</c>; unknown types fall back to generic behaviour.</summary>
public sealed class ArmTypeDefinition(string fullType, JsonObject raw)
{
    public string FullType { get; } = fullType;

    public JsonObject Raw { get; } = raw;

    /// <summary>Tracked resources require a location and carry tags.</summary>
    public bool Tracked => GraphJson.AsBool(Raw["tracked"]) ?? true;

    /// <summary>Long-running: PUT/DELETE answer with Azure-AsyncOperation/Location polling headers.</summary>
    public bool Async => GraphJson.AsBool(Raw["async"]) ?? false;

    public JsonObject Defaults => Raw["defaults"] as JsonObject ?? [];

    public JsonObject Hooks => Raw["hooks"] as JsonObject ?? [];

    public JsonObject Actions => Raw["actions"] as JsonObject ?? [];

    public IReadOnlyList<string> ApiVersions => (Raw["apiVersions"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [];

    /// <summary>
    /// Locations of this resource type when they differ from the Azure regions (e.g. Microsoft.PowerPlatform/accounts
    /// live in Power Platform geographies such as <c>europe</c> or <c>unitedstates</c>); null = the catalog's regions.
    /// </summary>
    public IReadOnlyList<string>? Locations => (Raw["locations"] as JsonArray)?.Select(GraphJson.ToText).ToList();
}

public sealed class RoleDefinition(JsonObject raw)
{
    public JsonObject Raw { get; } = raw;

    public string Id => GraphJson.ToText(Raw["id"]);

    public string RoleName => GraphJson.ToText(Raw["name"]);

    public bool Allows(string operation, bool dataAction)
    {
        var allowed = (Raw[dataAction ? "dataActions" : "actions"] as JsonArray ?? []).Select(GraphJson.ToText);
        var denied = (Raw[dataAction ? "notDataActions" : "notActions"] as JsonArray ?? []).Select(GraphJson.ToText);
        return allowed.Any(p => Match(p, operation)) && !denied.Any(p => Match(p, operation));
    }

    private static bool Match(string pattern, string operation) =>
        Regex.IsMatch(operation, "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
}

/// <summary>The <c>azure:</c> model section: providers/resource types, role definitions, locations, subscriptions, seed.</summary>
public sealed class ArmCatalog
{
    private readonly Dictionary<string, ArmTypeDefinition> _types = new(StringComparer.OrdinalIgnoreCase);

    public ArmCatalog(JsonObject section)
    {
        Section = section;
        foreach (var (ns, provider) in section["providers"] as JsonObject ?? [])
        {
            foreach (var (type, raw) in provider?["resourceTypes"] as JsonObject ?? [])
            {
                if (raw is JsonObject typeRaw)
                {
                    var fullType = $"{ns}/{type}";
                    _types[fullType] = new ArmTypeDefinition(fullType, typeRaw);
                }
            }
        }

        RoleDefinitions = [.. (section["roleDefinitions"] as JsonArray ?? []).OfType<JsonObject>().Select(r => new RoleDefinition(r))];
        Locations = (section["locations"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? ["westeurope", "northeurope", "eastus", "westus2"];
    }

    public JsonObject Section { get; }

    public IReadOnlyCollection<ArmTypeDefinition> Types => _types.Values;

    public IReadOnlyList<RoleDefinition> RoleDefinitions { get; }

    public IReadOnlyList<string> Locations { get; }

    public bool AllowUnknownTypes => GraphJson.AsBool(Section["allowUnknownResourceTypes"]) ?? true;

    public bool EnforceRbac => GraphJson.AsBool(Section["enforceRbac"]) ?? true;

    public IEnumerable<string> Namespaces => (Section["providers"] as JsonObject ?? []).Select(p => p.Key);

    public ArmTypeDefinition? Find(string fullType) => _types.GetValueOrDefault(fullType);

    public RoleDefinition? FindRole(string roleDefinitionId)
    {
        var id = roleDefinitionId.Split('/')[^1];
        return RoleDefinitions.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(r.RoleName, roleDefinitionId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Compiles every hook and action program of the catalog (load-time validation).</summary>
    public Validation<Unit> Validate(StepProgramCompiler compiler)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        var checks = new List<Validation<Unit>>();
        foreach (var type in _types.Values)
        {
            var path = $"azure.providers.{type.FullType.Replace('/', '.')}";
            checks.Add(compiler.CheckTemplate(type.Defaults, $"{path}.defaults"));
            foreach (var (hook, program) in type.Hooks)
            {
                checks.Add(hook is "beforePut" or "afterPut" or "beforeDelete" or "afterDelete"
                    ? compiler.Compile(program, $"{path}.hooks.{hook}").Map(static _ => Unit.Value)
                    : Validation.Error($"{path}.hooks.{hook}", "Unknown ARM hook. Known: beforePut, afterPut, beforeDelete, afterDelete."));
            }

            foreach (var (action, program) in type.Actions)
            {
                checks.Add(compiler.Compile(program, $"{path}.actions.{action}").Map(static _ => Unit.Value));
            }
        }

        foreach (var (role, index) in RoleDefinitions.Select((r, i) => (r, i)))
        {
            checks.Add(Validation.Check(role.Id.Length > 0 && role.RoleName.Length > 0, $"azure.roleDefinitions[{index}]", "Role definitions need 'id' and 'name'."));
        }

        return Validation.Combine(checks);
    }
}
