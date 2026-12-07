using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Model;

public enum ResourceKind
{
    /// <summary>Static path segment grouping children (e.g. <c>/copilot</c>).</summary>
    Namespace,

    /// <summary>Entity collection with its own storage; next segment is a key.</summary>
    Collection,

    /// <summary>Single entity with its own storage (e.g. <c>/me/drive</c>).</summary>
    Singleton,

    /// <summary>Path rewrite (e.g. <c>/me</c> → <c>/users/${caller.oid}</c>).</summary>
    Alias,

    /// <summary>Filtered projection of another collection (e.g. drive item <c>children</c>).</summary>
    View,

    /// <summary>Side-effecting operation (POST) implemented by DSL steps.</summary>
    Action,

    /// <summary>Side-effect free operation (GET) implemented by DSL steps.</summary>
    Function,

    /// <summary>Raw content stream of the parent entity (e.g. <c>/content</c>).</summary>
    Media,
}

/// <summary>A node of a service's resource tree, parsed from the <c>resources:</c> DSL section.</summary>
public sealed class ResourceDefinition
{
    private ResourceDefinition(string name, JsonObject raw, ResourceDefinition? parent)
    {
        Name = name;
        Raw = raw;
        Parent = parent;
    }

    public string Name { get; }

    public JsonObject Raw { get; }

    public ResourceDefinition? Parent { get; }

    public ResourceKind Kind { get; private set; }

    /// <summary>Entity type of a collection, singleton, view or media parent.</summary>
    public string? TypeName { get; private set; }

    /// <summary>Item-level children for collections; direct children otherwise.</summary>
    public IReadOnlyDictionary<string, ResourceDefinition> Children { get; private set; } = Empty;

    /// <summary>Children addressed on the collection itself (e.g. <c>/users/delta</c>).</summary>
    public IReadOnlyDictionary<string, ResourceDefinition> CollectionChildren { get; private set; } = Empty;

    public string? AliasTarget { get; private set; }

    public bool DelegatedOnly { get; private set; }

    /// <summary>
    /// <c>anonymous: true</c>: the URL is pre-authenticated and is served without a token (the <c>uploadUrl</c> of an
    /// upload session). A request that carries a token is authenticated as usual.
    /// </summary>
    public bool Anonymous { get; private set; }

    public string? ViewSource { get; private set; }

    public string? ViewWhere { get; private set; }

    public JsonObject? ViewDefaults { get; private set; }

    /// <summary>Permission set name (see <c>permissions:</c>); inherited from ancestors when absent.</summary>
    public string? Permission { get; private set; }

    /// <summary>Access kind for operations (read/write/send/...); defaults by HTTP method.</summary>
    public string? Access { get; private set; }

    public string? Method { get; private set; }

    /// <summary>Business logic program: a YAML step list and/or pipe strings (compiled to Kleisli arrows at load).</summary>
    public JsonNode? Steps { get; private set; }

    public JsonObject? Hooks { get; private set; }

    /// <summary>Properties that may be used as the key segment (first is canonical).</summary>
    public IReadOnlyList<string> Keys { get; private set; } = ["id"];

    public int? PageSize { get; private set; }

    public IReadOnlyList<OrderByClause> DefaultOrderBy { get; private set; } = [];

    public string ContextName { get; private set; } = string.Empty;

    public string? MediaProperty { get; private set; }

    public string? MediaContentType { get; private set; }

    /// <summary>Disallowed HTTP methods on this node (e.g. a read-only collection).</summary>
    public IReadOnlySet<string> DeniedMethods { get; private set; } = new HashSet<string>();

    public string Path => Parent is null ? $"/{Name}" : $"{Parent.Path}/{Name}";

    private static readonly IReadOnlyDictionary<string, ResourceDefinition> Empty =
        new Dictionary<string, ResourceDefinition>(StringComparer.OrdinalIgnoreCase);

    public ResourceDefinition? FindChild(string segment) =>
        Children.TryGetValue(segment, out var child) ? child : null;

    public ResourceDefinition? FindCollectionChild(string segment) =>
        CollectionChildren.TryGetValue(segment, out var child) ? child : null;

    internal static Dictionary<string, ResourceDefinition> ParseMap(JsonObject? map, ResourceDefinition? parent)
    {
        var result = new Dictionary<string, ResourceDefinition>(StringComparer.OrdinalIgnoreCase);
        if (map is null)
        {
            return result;
        }

        foreach (var (name, node) in map)
        {
            if (node is JsonObject raw)
            {
                result[name] = Parse(name, raw, parent);
            }
        }

        return result;
    }

    private static ResourceDefinition Parse(string name, JsonObject raw, ResourceDefinition? parent)
    {
        var def = new ResourceDefinition(name, raw, parent);
        def.Kind = raw switch
        {
            _ when raw.ContainsKey("collection") => ResourceKind.Collection,
            _ when raw.ContainsKey("singleton") => ResourceKind.Singleton,
            _ when raw.ContainsKey("alias") => ResourceKind.Alias,
            _ when raw.ContainsKey("view") => ResourceKind.View,
            _ when raw.ContainsKey("action") => ResourceKind.Action,
            _ when raw.ContainsKey("function") => ResourceKind.Function,
            _ when raw.ContainsKey("media") => ResourceKind.Media,
            _ => ResourceKind.Namespace,
        };

        def.ContextName = Str(raw, "contextName") ?? name;
        def.Permission = Str(raw, "permissions");
        def.Access = Str(raw, "access");
        def.Hooks = raw["hooks"] as JsonObject;
        def.PageSize = (int?)GraphJson.AsNumber(raw["pageSize"]);
        def.DelegatedOnly = GraphJson.AsBool(raw["delegatedOnly"]) ?? false;
        def.Anonymous = GraphJson.AsBool(raw["anonymous"]) ?? false;
        if (raw["keys"] is JsonArray keys)
        {
            def.Keys = [.. keys.Select(GraphJson.ToText)];
        }

        if (Str(raw, "orderBy") is { } orderBy)
        {
            def.DefaultOrderBy = [.. orderBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(OrderByClause.Parse)];
        }

        if (raw["deny"] is JsonArray deny)
        {
            def.DeniedMethods = new HashSet<string>(deny.Select(d => GraphJson.ToText(d).ToUpperInvariant()), StringComparer.OrdinalIgnoreCase);
        }

        switch (def.Kind)
        {
            case ResourceKind.Collection:
                def.TypeName = Str(raw, "collection");
                break;
            case ResourceKind.Singleton:
                def.TypeName = Str(raw, "singleton");
                break;
            case ResourceKind.Alias:
                def.AliasTarget = Str(raw, "alias");
                break;
            case ResourceKind.View:
                var view = raw["view"] as JsonObject ?? throw new DslException($"View '{name}' must be an object.");
                def.TypeName = Str(view, "type");
                def.ViewSource = Str(view, "source") ?? throw new DslException($"View '{name}' requires 'source'.");
                def.ViewWhere = Str(view, "where");
                def.ViewDefaults = view["defaults"] as JsonObject;
                break;
            case ResourceKind.Action:
            case ResourceKind.Function:
                var op = raw[def.Kind == ResourceKind.Action ? "action" : "function"] as JsonObject ?? [];
                def.Steps = op["steps"];
                def.Method = (Str(op, "method") ?? (def.Kind == ResourceKind.Action ? "POST" : "GET")).ToUpperInvariant();
                def.Access ??= Str(op, "access");
                def.Permission ??= Str(op, "permissions");
                break;
            case ResourceKind.Media:
                var media = raw["media"] as JsonObject ?? [];
                def.MediaProperty = Str(media, "property") ?? "_content";
                def.MediaContentType = Str(media, "contentTypeProperty");
                break;
        }

        def.Children = ParseMap(raw["children"] as JsonObject, def);
        var collectionChildren = ParseMap(raw["collectionChildren"] as JsonObject, def);

        // `delta: true` on a collection or view adds Graph's `/delta` function (change tracking, see DeltaWriter).
        if (def.Kind is ResourceKind.Collection or ResourceKind.View && GraphJson.AsBool(raw["delta"]) == true && !collectionChildren.ContainsKey("delta"))
        {
            collectionChildren["delta"] = Parse("delta", new JsonObject { ["function"] = new JsonObject { ["delta"] = true } }, def);
        }

        def.CollectionChildren = collectionChildren;
        return def;
    }

    private static string? Str(JsonObject obj, string name) => GraphJson.AsString(obj[name]);
}

public sealed class PropertyDefinition
{
    public required string Name { get; init; }

    /// <summary><c>string</c>, <c>boolean</c>, <c>number</c>, <c>integer</c>, <c>datetime</c>, <c>object</c>, <c>array</c>, <c>any</c>.</summary>
    public string Type { get; init; } = "any";

    public bool ReadOnly { get; init; }

    public bool Required { get; init; }

    /// <summary>Allowed values for enum-like strings.</summary>
    public IReadOnlyList<string> Enum { get; init; } = [];
}

/// <summary>Entity type from the <c>types:</c> DSL section.</summary>
public sealed class TypeDefinition
{
    public required string Name { get; init; }

    public string? ODataType { get; init; }

    /// <summary>Id generator kind passed to <c>newId()</c> (guid, exchange, drive, ...).</summary>
    public string IdFormat { get; init; } = "guid";

    public string KeyProperty { get; init; } = "id";

    /// <summary>Open types accept any property on write.</summary>
    public bool Open { get; init; }

    /// <summary>Entities of this type are security principals (users): they own data beneath them.</summary>
    public bool Principal { get; init; }

    /// <summary><c>entity</c> (200 + body) or <c>noContent</c> (204) for PATCH.</summary>
    public string UpdateResponse { get; init; } = "entity";

    public IReadOnlyDictionary<string, PropertyDefinition> Properties { get; init; } =
        new Dictionary<string, PropertyDefinition>(StringComparer.OrdinalIgnoreCase);

    public JsonObject Defaults { get; init; } = [];

    public IReadOnlyDictionary<string, string> Computed { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// <c>annotate: true</c>: every representation carries <c>@odata.type</c> (Graph does this for derived types in
    /// collections of a base type, e.g. <c>aadUserConversationMember</c> items of <c>conversationMember</c> lists).
    /// </summary>
    public bool Annotate { get; init; }

    /// <summary>
    /// Navigation properties returned only on <c>$expand</c> (<c>navigation: { name: expression }</c>, evaluated with
    /// <c>item</c>), e.g. a chat's <c>lastMessagePreview</c>. Child collections under the entity expand without this.
    /// </summary>
    public IReadOnlyDictionary<string, string> Navigation { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public JsonObject Hooks { get; init; } = [];

    public static TypeDefinition CreateOpen(string name) => new() { Name = name, Open = true };
}

public sealed class PermissionDefinition
{
    public required string Name { get; init; }

    public string DenyCode { get; init; } = "Authorization_RequestDenied";

    public string DenyMessage { get; init; } = "Insufficient privileges to complete the operation.";

    /// <summary>access (read/write/send/...) → principal (self/other/app) → accepted permissions (any one suffices).</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> Rules { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>();

    public IReadOnlyList<string> Accepted(string access, string principal) =>
        Rules.TryGetValue(access, out var byPrincipal) && byPrincipal.TryGetValue(principal, out var accepted) ? accepted : [];

    /// <summary>
    /// <c>restrict:</c> — narrower permissions that grant access to fewer properties (Mail.ReadBasic: no body;
    /// User.ReadBasic.All: the basic profile only). Applies when every granted permission that satisfied the check is in
    /// the restriction's list.
    /// </summary>
    public IReadOnlyList<PropertyRestriction> Restrictions { get; init; } = [];

    /// <summary>The restriction that applies when access was granted by <paramref name="satisfying"/>, if any.</summary>
    public PropertyRestriction? RestrictionFor(IReadOnlyCollection<string> satisfying) =>
        satisfying.Count == 0 ? null : Restrictions.FirstOrDefault(r => satisfying.All(r.Permissions.Contains));
}

/// <summary>Properties a restricted permission hides: <c>omit</c> removes the listed ones, <c>only</c> keeps just those.</summary>
public sealed class PropertyRestriction
{
    public required IReadOnlySet<string> Permissions { get; init; }

    public IReadOnlySet<string> Omit { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string>? Only { get; init; }

    /// <summary>Removes what the restriction hides from a response object (annotations and the key always stay).</summary>
    public JsonObject Apply(JsonObject row, string keyProperty)
    {
        ArgumentNullException.ThrowIfNull(row);
        foreach (var name in row.Select(p => p.Key).ToList())
        {
            if (name.StartsWith('@') || string.Equals(name, keyProperty, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Omit.Contains(name) || (Only is not null && !Only.Contains(name)))
            {
                row.Remove(name);
            }
        }

        return row;
    }
}

public sealed class ServiceDefinition
{
    public required string Name { get; init; }

    public IReadOnlyList<string> Hosts { get; init; } = [];

    /// <summary>Protocol handler that serves the service (<c>odata</c>, <c>arm</c>, <c>entra</c>, <c>workiq</c>, ...).</summary>
    public string Protocol { get; init; } = "odata";

    public IReadOnlyList<string> Versions { get; init; } = [];

    /// <summary>Accepted token audiences (aud claim). Empty = any.</summary>
    public IReadOnlyList<string> Audiences { get; init; } = [];

    public IReadOnlyDictionary<string, ResourceDefinition> Resources { get; init; } =
        new Dictionary<string, ResourceDefinition>(StringComparer.OrdinalIgnoreCase);

    public JsonObject Raw { get; init; } = [];

    /// <summary>Fixed path prefix that selects this service on a shared host (e.g. Work IQ <c>mcp</c>, <c>a2a</c>, <c>rest</c>).</summary>
    public string? BasePath => GraphJson.AsString(Raw["basePath"])?.Trim('/') is { Length: > 0 } path ? path : null;

    /// <summary>When true, the version segment may be omitted (e.g. Work IQ <c>/rest/conversations</c> vs <c>/rest/beta/...</c>).</summary>
    public bool VersionOptional => GraphJson.AsBool(Raw["versionOptional"]) ?? false;

    /// <summary>
    /// The service takes no token: its URLs are pre-authenticated (e.g. the monitor URL of a long-running Graph action).
    /// A request runs as the system caller whatever <c>settings.auth.requireToken</c> says, and an Authorization header is ignored.
    /// </summary>
    public bool Anonymous => GraphJson.AsBool(Raw["anonymous"]) ?? false;

    /// <summary>
    /// <c>requireToken</c> of the service; overrides <c>settings.auth.requireToken</c>. <c>false</c> is for a service whose
    /// pack answers the request without a token itself, with the challenge of the real service (Key Vault, Dataverse).
    /// </summary>
    public bool? RequireToken => GraphJson.AsBool(Raw["requireToken"]);

    /// <summary>
    /// <c>missingToken: { code, message, challenge }</c>: the service's 401 for a request without a token
    /// (<c>challenge</c> is its <c>WWW-Authenticate</c> header, also sent with the 401 for a token it does not accept).
    /// Default: Microsoft Graph's <c>InvalidAuthenticationToken</c> "Access token is empty.".
    /// </summary>
    public JsonObject? MissingToken => Raw["missingToken"] as JsonObject;

    /// <summary>Whether any resource of the service is <c>anonymous: true</c>.</summary>
    public bool HasAnonymousResources => _hasAnonymousResources ??= AnyAnonymous(Resources.Values, new HashSet<ResourceDefinition>(ReferenceEqualityComparer.Instance));

    private bool? _hasAnonymousResources;

    private static bool AnyAnonymous(IEnumerable<ResourceDefinition> resources, HashSet<ResourceDefinition> seen) =>
        resources.Any(resource => seen.Add(resource) &&
                                  (resource.Anonymous || AnyAnonymous(resource.Children.Values, seen) || AnyAnonymous(resource.CollectionChildren.Values, seen)));

    /// <summary>
    /// <c>unknownSegment: { status: 400, code: BadRequest, message: "Resource not found for the segment '{segment}'." }</c>:
    /// the real service's answer to a URL segment it does not have. Without it the simulator's own 404
    /// <c>RouteNotImplemented</c> stands. Either way the result stays marked as not simulated.
    /// </summary>
    public JsonObject? UnknownSegment => Raw["unknownSegment"] as JsonObject;

    /// <summary>OData control annotations (<c>@odata.context</c>, <c>@odata.nextLink</c>); false for plain JSON REST APIs.</summary>
    public bool Annotations => GraphJson.AsBool(Raw["annotations"]) ?? true;

    public bool MatchesHost(string host) => Hosts.Any(h => HostMatches(h, host));

    /// <summary>Host matches and, when a base path is declared, the request path starts with it (segment-wise).</summary>
    public bool Matches(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!MatchesHost(uri.Host))
        {
            return false;
        }

        if (BasePath is not { } basePath)
        {
            return true;
        }

        var path = uri.AbsolutePath.Trim('/');
        return path.Equals(basePath, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HostMatches(string pattern, string host) =>
        pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(pattern, host, StringComparison.OrdinalIgnoreCase);
}

public sealed class TenantInfo
{
    public string Id { get; init; } = "00000000-0000-0000-0000-000000000000";

    public string Domain { get; init; } = "contoso.onmicrosoft.com";

    public string DisplayName { get; init; } = "Contoso";

    public JsonObject Raw { get; init; } = [];
}
