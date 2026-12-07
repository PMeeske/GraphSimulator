using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Model;

/// <summary>
/// The fully merged simulation description: services and resource trees, types, permissions,
/// tenant, settings, seed steps, plus any module-owned sections (<c>identity</c>, <c>azure</c>, <c>copilot</c>, ...).
/// </summary>
/// <remarks>
/// Files are merged in include order: objects merge recursively, arrays concatenate, scalars are
/// replaced. Packs can therefore extend each other (add children, hooks, seed steps) without copying.
/// </remarks>
public sealed class SimulationModel
{
    private SimulationModel(JsonObject document, string baseDirectory, IReadOnlyList<string> sources)
    {
        Document = document;
        BaseDirectory = baseDirectory;
        Sources = sources;

        var tenant = document["tenant"] as JsonObject ?? [];
        Tenant = new TenantInfo
        {
            Id = GraphJson.AsString(tenant["id"]) ?? "00000000-0000-0000-0000-000000000000",
            Domain = GraphJson.AsString(tenant["domain"]) ?? "contoso.onmicrosoft.com",
            DisplayName = GraphJson.AsString(tenant["displayName"]) ?? "Contoso",
            Raw = tenant,
        };

        ExpandFragments(document["services"], document["fragments"] as JsonObject ?? [], 0);
        Types = ParseTypes(document["types"] as JsonObject);
        Permissions = ParsePermissions(document["permissions"] as JsonObject);
        Services = ParseServices(document["services"] as JsonObject);
        Settings = document["settings"] as JsonObject ?? [];
        Seed = document["seed"] as JsonArray ?? [];
    }

    public JsonObject Document { get; }

    /// <summary>
    /// Resource-tree reuse: any object with <c>use: name</c> (or a list of names) is deep-merged with the
    /// top-level <c>fragments.name</c> section first (fragment, then the object's own keys), recursively.
    /// Lets one driveItem tree serve user, group and site drives across pack files.
    /// </summary>
    private static void ExpandFragments(JsonNode? node, JsonObject fragments, int depth)
    {
        if (depth > 64)
        {
            throw new DslException("Fragment expansion is nested too deeply (cycle in 'use:'?).");
        }

        switch (node)
        {
            case JsonObject obj:
                if (obj["use"] is { } use)
                {
                    obj.Remove("use");
                    var names = use is JsonArray list ? list.Select(GraphJson.ToText).ToList() : [GraphJson.ToText(use)];
                    var merged = new JsonObject();
                    foreach (var name in names)
                    {
                        if (fragments[name] is not JsonObject fragment)
                        {
                            throw new DslException($"Unknown fragment '{name}' in 'use:'. Declare it under 'fragments:'.");
                        }

                        MergeInto(merged, (JsonObject)fragment.DeepClone());
                    }

                    MergeInto(merged, (JsonObject)obj.DeepClone());
                    obj.Clear();
                    foreach (var (key, value) in merged)
                    {
                        obj[key] = value?.DeepClone();
                    }
                }

                foreach (var (_, child) in obj.ToList())
                {
                    ExpandFragments(child, fragments, depth + 1);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    ExpandFragments(item, fragments, depth + 1);
                }

                break;
        }
    }

    public string BaseDirectory { get; }

    /// <summary>Files that contributed to the model, in merge order.</summary>
    public IReadOnlyList<string> Sources { get; }

    public TenantInfo Tenant { get; }

    public IReadOnlyDictionary<string, ServiceDefinition> Services { get; }

    public IReadOnlyDictionary<string, TypeDefinition> Types { get; }

    public IReadOnlyDictionary<string, PermissionDefinition> Permissions { get; }

    public JsonObject Settings { get; }

    public JsonArray Seed { get; }

    /// <summary>A module-owned top-level section (e.g. <c>identity</c>), or null.</summary>
    public JsonObject? Section(string name) => Document[name] as JsonObject;

    public JsonNode? Setting(string path) => Parsing.ODataValues.Resolve(Settings, GraphJson.SplitPath(path));

    public TypeDefinition ResolveType(string? name) =>
        name is not null && Types.TryGetValue(name, out var type) ? type : TypeDefinition.CreateOpen(name ?? "entity");

    public ServiceDefinition? FindServiceByHost(string host) => Services.Values.FirstOrDefault(s => s.MatchesHost(host));

    /// <summary>The service for a request URL: host match, preferring the longest matching base path.</summary>
    public ServiceDefinition? FindService(Uri uri) =>
        Services.Values.Where(s => s.Matches(uri)).OrderByDescending(s => s.BasePath?.Length ?? -1).FirstOrDefault();

    /// <summary>
    /// Loads a manifest and all transitive <c>include</c> entries (globs allowed in file names). A file's
    /// <c>overrides</c> mapping is merged after its includes (see <see cref="MergeInto"/> for the merge rules).
    /// </summary>
    public static SimulationModel Load(string manifestPath)
    {
        var fullPath = Path.GetFullPath(manifestPath);
        var document = new JsonObject();
        var sources = new List<string>();
        LoadInto(document, fullPath, sources, new HashSet<string>(StringComparer.Ordinal));
        return new SimulationModel(document, Path.GetDirectoryName(fullPath)!, sources);
    }

    /// <summary>Builds a model from in-memory YAML documents (tests, embedded packs).</summary>
    public static SimulationModel FromYaml(params string[] yamlDocuments)
    {
        var document = new JsonObject();
        foreach (var yaml in yamlDocuments)
        {
            if (YamlLoader.Parse(yaml) is JsonObject part)
            {
                part.Remove("include");
                MergeInto(document, part);
            }
        }

        return new SimulationModel(document, Directory.GetCurrentDirectory(), ["<memory>"]);
    }

    private static void LoadInto(JsonObject document, string path, List<string> sources, HashSet<string> visited)
    {
        if (!visited.Add(path))
        {
            return;
        }

        if (YamlLoader.Load(path) is not JsonObject part)
        {
            throw new DslException($"'{path}' must contain a YAML mapping.");
        }

        sources.Add(path);
        var includes = part["include"] as JsonArray;
        var overrides = part["overrides"] as JsonObject;
        part.Remove("include");
        part.Remove("overrides");
        part.Remove("apiVersion");
        part.Remove("kind");
        MergeInto(document, part);

        var directory = Path.GetDirectoryName(path)!;
        foreach (var include in includes?.Select(GraphJson.ToText) ?? [])
        {
            foreach (var file in ExpandGlob(directory, include))
            {
                LoadInto(document, file, sources, visited);
            }
        }

        // A file's own content comes before what it includes, so an included pack replaces its scalars. `overrides`
        // is merged after the includes: the place for a per-run manifest to change a setting of the packs it includes.
        if (overrides is not null)
        {
            MergeInto(document, (JsonObject)overrides.DeepClone());
        }
    }

    private static IEnumerable<string> ExpandGlob(string baseDirectory, string pattern)
    {
        var combined = Path.GetFullPath(Path.Combine(baseDirectory, pattern));
        var directory = Path.GetDirectoryName(combined)!;
        var fileName = Path.GetFileName(combined);
        if (!fileName.Contains('*', StringComparison.Ordinal) && !fileName.Contains('?', StringComparison.Ordinal))
        {
            return File.Exists(combined) ? [combined] : throw new DslException($"Included file '{combined}' not found.");
        }

        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, fileName).Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    /// <summary>Objects merge recursively, arrays concatenate, scalars replace.</summary>
    public static void MergeInto(JsonObject target, JsonObject source)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (key, value) in source.ToList())
        {
            switch (value)
            {
                case JsonObject sourceObject when target[key] is JsonObject targetObject:
                    MergeInto(targetObject, sourceObject);
                    break;
                case JsonArray sourceArray when target[key] is JsonArray targetArray:
                    foreach (var item in sourceArray)
                    {
                        targetArray.Add(item?.DeepClone());
                    }

                    break;
                default:
                    target[key] = value?.DeepClone();
                    break;
            }
        }
    }

    private static Dictionary<string, TypeDefinition> ParseTypes(JsonObject? section)
    {
        var raw = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in section ?? [])
        {
            if (node is JsonObject obj)
            {
                raw[name] = obj;
            }
        }

        var result = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in raw.Keys)
        {
            result[name] = BuildType(name, raw, []);
        }

        return result;
    }

    /// <summary>Resolves <c>base:</c> inheritance: the merged raw document of a type (base first).</summary>
    private static JsonObject MergedRaw(string name, Dictionary<string, JsonObject> raw, HashSet<string> chain)
    {
        if (!chain.Add(name))
        {
            throw new DslException($"Type inheritance cycle at '{name}'.");
        }

        var merged = new JsonObject();
        var own = raw[name];
        if (GraphJson.AsString(own["base"]) is { } baseName && raw.ContainsKey(baseName))
        {
            MergeInto(merged, MergedRaw(baseName, raw, chain));
        }

        MergeInto(merged, (JsonObject)own.DeepClone());
        merged.Remove("base");
        chain.Remove(name);
        return merged;
    }

    private static TypeDefinition BuildType(string name, Dictionary<string, JsonObject> raw, HashSet<string> chain)
    {
        var merged = MergedRaw(name, raw, chain);

        var properties = new Dictionary<string, PropertyDefinition>(StringComparer.OrdinalIgnoreCase);
        var computed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (propertyName, spec) in merged["properties"] as JsonObject ?? [])
        {
            switch (spec)
            {
                case JsonObject full:
                    properties[propertyName] = new PropertyDefinition
                    {
                        Name = propertyName,
                        Type = GraphJson.AsString(full["type"]) ?? "any",
                        ReadOnly = GraphJson.AsBool(full["readOnly"]) ?? GraphJson.AsString(full["computed"]) is not null,
                        Required = GraphJson.AsBool(full["required"]) ?? false,
                        Enum = (full["enum"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [],
                    };
                    if (GraphJson.AsString(full["computed"]) is { } expression)
                    {
                        computed[propertyName] = expression;
                    }

                    break;
                default:
                    // Shorthand: "subject: string" or "id: string readOnly"
                    var parts = GraphJson.ToText(spec).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    properties[propertyName] = new PropertyDefinition
                    {
                        Name = propertyName,
                        Type = parts.Length > 0 ? parts[0] : "any",
                        ReadOnly = parts.Contains("readOnly", StringComparer.OrdinalIgnoreCase),
                        Required = parts.Contains("required", StringComparer.OrdinalIgnoreCase),
                    };
                    break;
            }
        }

        chain.Clear();
        return new TypeDefinition
        {
            Name = name,
            ODataType = GraphJson.AsString(merged["odataType"]),
            IdFormat = GraphJson.AsString(merged["idFormat"]) ?? "guid",
            KeyProperty = GraphJson.AsString(merged["key"]) ?? "id",
            Open = GraphJson.AsBool(merged["open"]) ?? false,
            Principal = GraphJson.AsBool(merged["principal"]) ?? false,
            Annotate = GraphJson.AsBool(merged["annotate"]) ?? false,
            UpdateResponse = GraphJson.AsString(merged["updateResponse"]) ?? "entity",
            Properties = properties,
            Computed = computed,
            Navigation = (merged["navigation"] as JsonObject ?? [])
                .Where(p => p.Value is not null)
                .ToDictionary(p => p.Key, p => GraphJson.ToText(p.Value), StringComparer.OrdinalIgnoreCase),
            Defaults = merged["defaults"] as JsonObject ?? [],
            Hooks = merged["hooks"] as JsonObject ?? [],
        };
    }

    private static Dictionary<string, PermissionDefinition> ParsePermissions(JsonObject? section)
    {
        var result = new Dictionary<string, PermissionDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in section ?? [])
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            var rules = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (access, byPrincipal) in obj)
            {
                if (access is "deny" or "restrict" || byPrincipal is not JsonObject principals)
                {
                    continue;
                }

                var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (principal, list) in principals)
                {
                    map[principal] = (list as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [];
                }

                rules[access] = map;
            }

            var deny = obj["deny"] as JsonObject;
            static HashSet<string> Names(JsonNode? node) =>
                new((node as JsonArray)?.Select(GraphJson.ToText) ?? [], StringComparer.OrdinalIgnoreCase);
            result[name] = new PermissionDefinition
            {
                Name = name,
                DenyCode = GraphJson.AsString(deny?["code"]) ?? "Authorization_RequestDenied",
                DenyMessage = GraphJson.AsString(deny?["message"]) ?? "Insufficient privileges to complete the operation.",
                Rules = rules,
                Restrictions = [.. (obj["restrict"] as JsonArray ?? []).OfType<JsonObject>().Select(r => new PropertyRestriction
                {
                    Permissions = Names(r["permissions"]),
                    Omit = Names(r["omit"]),
                    Only = r["only"] is JsonArray ? Names(r["only"]) : null,
                })],
            };
        }

        return result;
    }

    private static Dictionary<string, ServiceDefinition> ParseServices(JsonObject? section)
    {
        var result = new Dictionary<string, ServiceDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in section ?? [])
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            result[name] = new ServiceDefinition
            {
                Name = name,
                Hosts = (obj["hosts"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [],
                Protocol = GraphJson.AsString(obj["protocol"]) ?? "odata",
                Versions = (obj["versions"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [],
                Audiences = (obj["audiences"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [],
                Resources = ResourceDefinition.ParseMap(obj["resources"] as JsonObject, parent: null),
                Raw = obj,
            };
        }

        return result;
    }
}
