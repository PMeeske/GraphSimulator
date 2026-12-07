using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Azure;

/// <summary>
/// Azure Resource Manager (management.azure.com). Every resource provider and type works statefully through the
/// generic ARM grammar; <see cref="ArmCatalog"/> adds per-type defaults, DSL hooks (<c>beforePut</c>, <c>afterPut</c>,
/// <c>beforeDelete</c>, <c>afterDelete</c>) and POST actions. Authorization is Azure RBAC: role assignments are
/// <c>Microsoft.Authorization/roleAssignments</c> resources at any scope, inherited down the hierarchy and through
/// Microsoft Graph group membership. <c>Microsoft.Resources/deployments</c> deploy ARM templates.
/// </summary>
public sealed partial class ArmProtocolHandler(SimulationEngine engine, ArmCatalog catalog) : IProtocolHandler
{
    private const string Resources = "arm:/resources";
    private const string Subscriptions = "arm:/subscriptions";
    private const string Operations = "arm:/operations";
    private const string Registrations = "arm:/registrations";
    private const string Host = "https://management.azure.com";
    private const string RoleAssignmentType = "Microsoft.Authorization/roleAssignments";
    private const string TagsType = "Microsoft.Resources/tags";
    private const string PermissionsType = "Microsoft.Authorization/permissions";
    private const string DeploymentType = "Microsoft.Resources/deployments";

    public string Name => "arm";

    public int Priority => 60;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return engine.Model.FindService(request.Uri) is { } service && string.Equals(service.Protocol, Name, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ArmContext(SimRequest Request, ServiceDefinition Service, CallerContext Caller, JsonNode? Body, ArmPath Path, string ApiVersion)
    {
        public string Method => Request.Method;

        public CancellationToken Cancellation { get; init; }
    }

    public async ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var service = engine.Model.FindService(request.Uri)!;
        var result = await (
            from apiVersion in ApiVersion(request)
            from body in ProtocolPipeline.Body(request)
            from caller in ProtocolPipeline.Authenticate(engine, request, service)
            from path in Result.FromNullable(ArmPath.Parse(request.Uri.AbsolutePath, request.Method), () => Error(HttpStatusCode.NotFound, "InvalidResourceNamespace",
                $"The resource path '{request.Uri.AbsolutePath}' is not a valid Azure Resource Manager path."))
            from response in Dispatch(new ArmContext(request, service, caller, body.Json, path, apiVersion) { Cancellation = cancellationToken })
            select response).Collapse().ConfigureAwait(false);

        var correlation = request.Header("x-ms-client-request-id") ?? Guid.NewGuid().ToString();
        result.WithHeader("x-ms-request-id", Guid.NewGuid().ToString())
              .WithHeader("x-ms-correlation-request-id", correlation)
              .WithHeader("x-ms-routing-request-id", $"WESTEUROPE:{engine.Now:yyyyMMddTHHmmss}Z:{correlation}");
        result.WithHeader(request.Method == "GET" ? "x-ms-ratelimit-remaining-subscription-reads" : "x-ms-ratelimit-remaining-subscription-writes", "11999");
        if (result.Body is not null && !result.Headers.ContainsKey("Content-Type"))
        {
            result.WithHeader("Content-Type", "application/json; charset=utf-8");
        }

        return result;
    }

    private static Result<string> ApiVersion(SimRequest request)
    {
        var version = request.Uri.Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2))
            .FirstOrDefault(p => p[0].Equals("api-version", StringComparison.OrdinalIgnoreCase))?.ElementAtOrDefault(1);
        return string.IsNullOrEmpty(version)
            ? Result.Halt<string>(Error(HttpStatusCode.BadRequest, "MissingApiVersionParameter", "The api-version query parameter (?api-version=) is required for all requests."))
            : Result.Ok(Uri.UnescapeDataString(version));
    }

    // Writes and actions may run DSL programs (hooks, actions, nested template resources) and are awaited.
    private ValueTask<Result<GraphResult>> Dispatch(ArmContext c) => (c.Path.Target, c.Method) switch
    {
        (ArmTarget.Resource, _) when c.Path.FullType.Equals(TagsType, StringComparison.OrdinalIgnoreCase) => Tags(c).AsAsync(),
        (ArmTarget.ResourceAction, "POST") when c.Path.FullType.Equals(DeploymentType, StringComparison.OrdinalIgnoreCase) &&
                                                string.Equals(c.Path.Action, "validate", StringComparison.OrdinalIgnoreCase) => ValidateDeployment(c).AsAsync(),
        (ArmTarget.Resource, "PUT") => Put(c, c.Path, c.Body),
        (ArmTarget.Resource, "PATCH") => Patch(c),
        (ArmTarget.Resource, "DELETE") => Delete(c),
        (ArmTarget.ResourceAction, "POST") => Action(c),
        _ => DispatchPlain(c).AsAsync(),
    };

    // Reads, resource groups and providers run no DSL and complete synchronously.
    private Result<GraphResult> DispatchPlain(ArmContext c) => (c.Path.Target, c.Method) switch
    {
        (ArmTarget.Tenants, "GET") => Result.Ok(List([new JsonObject
        {
            ["id"] = $"/tenants/{engine.Model.Tenant.Id}",
            ["tenantId"] = engine.Model.Tenant.Id,
            ["tenantCategory"] = "Home",
            ["displayName"] = engine.Model.Tenant.DisplayName,
            ["defaultDomain"] = engine.Model.Tenant.Domain,
            ["domains"] = new JsonArray(engine.Model.Tenant.Domain),
        }])),
        // A subscription is listed for callers with access to it or to anything inside it (az account list shows the
        // subscription of a resource-group Reader).
        (ArmTarget.SubscriptionList, "GET") => Result.Ok(List(engine.Store.List(Subscriptions)
            .Where(s => Authorize(c, "Microsoft.Resources/subscriptions/read", GraphJson.ToText(s["id"])).IsOk ||
                        HasAssignmentWithin(c.Caller, GraphJson.ToText(s["id"]))))),
        (ArmTarget.Subscription, "GET") =>
            from subscription in Subscription(c.Path.SubscriptionId!)
            from allowed in Authorize(c, "Microsoft.Resources/subscriptions/read", c.Path.Id)
            select GraphResult.Ok(Public(subscription)),
        (ArmTarget.ResourceGroupList, "GET") =>
            from subscription in Subscription(c.Path.SubscriptionId!)
            select List(All().Where(r => IsType(r, "Microsoft.Resources/resourceGroups") && Eq(r["_sub"], c.Path.SubscriptionId) &&
                                          Authorize(c, "Microsoft.Resources/subscriptions/resourceGroups/read", GraphJson.ToText(r["id"])).IsOk)),
        (ArmTarget.ResourceGroup, _) => ResourceGroup(c),
        (ArmTarget.ResourceList, "GET") =>
            from subscription in Subscription(c.Path.SubscriptionId!)
            from allowed in Authorize(c, "Microsoft.Resources/subscriptions/resources/read", c.Path.Id)
            select List(Filter(c, All().Where(r => !IsType(r, "Microsoft.Resources/resourceGroups") && !IsType(r, RoleAssignmentType) &&
                                                   r["_parent"] is null && Within(GraphJson.ToText(r["id"]), c.Path.Id)))),
        (ArmTarget.ProviderList, "GET") => Subscription(c.Path.SubscriptionId!).Map(_ =>
            List(Providers().Select(ns => Provider(c.Path.SubscriptionId!, ns)))),
        (ArmTarget.Provider, "GET") => Subscription(c.Path.SubscriptionId!).Map(_ => GraphResult.Ok(Provider(c.Path.SubscriptionId!, c.Path.Namespace!))),
        (ArmTarget.ProviderAction, "POST") =>
            from subscription in Subscription(c.Path.SubscriptionId!)
            from allowed in Authorize(c, $"{c.Path.Namespace}/register/action", c.Path.Scope)
            select RegisterProvider(c.Path.SubscriptionId!, c.Path.Namespace!, c.Path.Action == "register"),
        (ArmTarget.OperationStatus, "GET") => Result.FromNullable(engine.Store.Get(Operations, c.Path.Action!.ToLowerInvariant()),
                () => Error(HttpStatusCode.NotFound, "OperationNotFound", $"The operation '{c.Path.Action}' was not found."))
            .Map(op => GraphResult.Ok(Public(op))),
        (ArmTarget.ResourceCollection, "GET") when c.Path.FullType.Equals("Microsoft.Authorization/roleDefinitions", StringComparison.OrdinalIgnoreCase) =>
            Result.Ok(List(Filter(c, catalog.RoleDefinitions.Select(r => RoleDefinitionResource(c.Path.Scope, r))))),
        // Permissions - List (subscription / resource group / resource): the caller's effective permissions at the scope,
        // one entry per role assigned to it (or its groups) at or above the scope.
        (ArmTarget.ResourceCollection, "GET") when c.Path.FullType.Equals(PermissionsType, StringComparison.OrdinalIgnoreCase) =>
            Result.Ok(GraphResult.Ok(new JsonObject { ["value"] = EffectivePermissions(c.Caller, c.Path.Scope) })),
        // Role assignments at, above and below the scope (Role Assignments - List For Scope); $filter atScope() keeps those
        // at or above it.
        (ArmTarget.ResourceCollection, "GET") when c.Path.FullType.Equals(RoleAssignmentType, StringComparison.OrdinalIgnoreCase) =>
            from allowed in Authorize(c, $"{RoleAssignmentType}/read", c.Path.Id)
            select List(Filter(c, All().Where(r => IsType(r, RoleAssignmentType) &&
                (InCollection(r, c.Path) || Within(c.Path.Scope, GraphJson.ToText(r["properties"]?["scope"])))))),
        (ArmTarget.Resource, "GET") when c.Path.FullType.Equals("Microsoft.Authorization/roleDefinitions", StringComparison.OrdinalIgnoreCase) =>
            Result.FromNullable(catalog.FindRole(c.Path.Name!), () => Error(HttpStatusCode.NotFound, "RoleDefinitionDoesNotExist", $"The specified role definition with ID '{c.Path.Name}' does not exist."))
                .Map(r => GraphResult.Ok(RoleDefinitionResource(c.Path.Scope, r))),
        (ArmTarget.Resource, "GET" or "HEAD") =>
            from allowed in Authorize(c, $"{c.Path.FullType}/read", c.Path.Id)
            from resource in Find(c.Path)
            select c.Method == "HEAD" ? GraphResult.NoContent() : GraphResult.Ok(Public(resource)),
        (ArmTarget.ResourceCollection, "GET") =>
            from allowed in Authorize(c, $"{c.Path.FullType}/read", c.Path.Id)
            select List(Filter(c, All().Where(r => IsType(r, c.Path.FullType) && InCollection(r, c.Path)))),
        _ => Result.Halt<GraphResult>(Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", $"The method '{c.Method}' is not supported for '{c.Path.Target}'.")),
    };

    // ------------------------------------------------------------------ resource groups

    private Result<GraphResult> ResourceGroup(ArmContext c)
    {
        var path = c.Path;
        var existing = engine.Store.Get(Resources, path.Id.ToLowerInvariant());
        const string Type = "Microsoft.Resources/subscriptions/resourceGroups";
        return c.Method switch
        {
            "GET" or "HEAD" =>
                from allowed in Authorize(c, $"{Type}/read", path.Id)
                from rg in Result.FromNullable(existing, () => RgNotFound(path.ResourceGroup!))
                select c.Method == "HEAD" ? GraphResult.NoContent() : GraphResult.Ok(Public(rg)),
            "PUT" =>
                from subscription in Subscription(path.SubscriptionId!)
                from allowed in Authorize(c, $"{Type}/write", path.Id)
                from body in RequireObject(c.Body)
                from location in Location(body, required: true)
                select StoreResourceGroup(c, path, body, location, existing),
            "PATCH" =>
                from allowed in Authorize(c, $"{Type}/write", path.Id)
                from rg in Result.FromNullable(existing, () => RgNotFound(path.ResourceGroup!))
                from body in RequireObject(c.Body)
                select GraphResult.Ok(Public(Merge(rg, body))),
            "DELETE" =>
                from allowed in Authorize(c, $"{Type}/delete", path.Id)
                from rg in Result.FromNullable(existing, () => RgNotFound(path.ResourceGroup!))
                select DeleteTree(path.Id, path.SubscriptionId!, asyncLocation: true),
            _ => Result.Halt<GraphResult>(Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", $"'{c.Method}' is not supported on resource groups.")),
        };
    }

    private GraphResult StoreResourceGroup(ArmContext c, ArmPath path, JsonObject body, string location, JsonObject? existing)
    {
        var rg = new JsonObject
        {
            ["id"] = path.Id,
            ["name"] = path.ResourceGroup,
            ["type"] = "Microsoft.Resources/resourceGroups",
            ["location"] = location,
            ["managedBy"] = body["managedBy"]?.DeepClone(),
            ["tags"] = body["tags"]?.DeepClone() ?? existing?["tags"]?.DeepClone() ?? new JsonObject(),
            ["properties"] = new JsonObject { ["provisioningState"] = "Succeeded" },
            ["_sub"] = path.SubscriptionId,
        };
        engine.Store.Put(Resources, path.Id.ToLowerInvariant(), rg);
        return GraphResult.Json(existing is null ? HttpStatusCode.Created : HttpStatusCode.OK, Public(rg));
    }

    // ------------------------------------------------------------------ resources

    private ValueTask<Result<GraphResult>> Put(ArmContext c, ArmPath path, JsonNode? rawBody)
    {
        var definition = catalog.Find(path.FullType);
        var existing = engine.Store.Get(Resources, path.Id.ToLowerInvariant());
        return
            from body in RequireObject(rawBody)
            from container in Container(path)
            from type in KnownType(c, path, definition)
            from registered in Registered(path)
            from allowed in Authorize(c, $"{path.FullType}/write", path.Id)
            from location in Location(body, required: (definition?.Tracked ?? true) && path.Types.Count == 1 && !path.Scope.Contains("/providers/", StringComparison.OrdinalIgnoreCase), definition)
            from built in Build(c, path, definition, body, existing, container, location)
            from special in Special(c, path, built)
            from before in Hook(c, definition, "beforePut", built, body, existing, container)
            let stored = engine.Store.Put(Resources, path.Id.ToLowerInvariant(), built)
            from after in Hook(c, definition, "afterPut", stored, body, existing, container)
            select Accepted(c, path, definition, stored, existing is null ? HttpStatusCode.Created : HttpStatusCode.OK);
    }

    private Result<JsonObject> Build(ArmContext c, ArmPath path, ArmTypeDefinition? definition, JsonObject body, JsonObject? existing, JsonObject? container, string? location)
    {
        var item = new JsonObject
        {
            ["id"] = path.Id,
            ["name"] = path.Name,
            ["type"] = path.FullType,
        };
        if (location is not null)
        {
            item["location"] = location;
        }

        var operation = Operation(c);
        var scope = operation.CreateScope().Set("item", item.DeepClone()).Set("input", body.DeepClone()).Set("existing", existing?.DeepClone()).Set("parent", container?.DeepClone());
        var result = Template.Render(definition?.Defaults ?? [], operation.CreateEvalContext(scope)) as JsonObject ?? [];
        if (existing is not null)
        {
            GraphJson.DeepMerge(result, GraphJson.PublicCopy(existing));
        }

        GraphJson.DeepMerge(result, body);
        GraphJson.DeepMerge(result, item);
        if (definition?.Raw["provisioningState"] is not JsonValue flag || GraphJson.AsBool(flag) != false)
        {
            if (result["properties"] is not JsonObject properties)
            {
                properties = [];
                result["properties"] = properties;
            }

            properties["provisioningState"] = "Succeeded";
        }

        var now = Iso(engine.Now);
        var who = c.Caller.UserPrincipalName ?? c.Caller.AppId ?? c.Caller.DisplayName ?? "GraphSimulator";
        var byType = c.Caller.IsAppOnly ? "Application" : c.Caller.BypassPermissionChecks ? "Application" : "User";
        result["systemData"] = new JsonObject
        {
            ["createdBy"] = existing?["systemData"]?["createdBy"]?.DeepClone() ?? who,
            ["createdByType"] = existing?["systemData"]?["createdByType"]?.DeepClone() ?? byType,
            ["createdAt"] = existing?["systemData"]?["createdAt"]?.DeepClone() ?? now,
            ["lastModifiedBy"] = who,
            ["lastModifiedByType"] = byType,
            ["lastModifiedAt"] = now,
        };
        result["_sub"] = path.SubscriptionId;
        result["_rg"] = path.ResourceGroup;
        result["_scope"] = path.Scope;
        result["_parent"] = path.ParentId;
        return Result.Ok(result);
    }

    /// <summary>Type-specific behaviour implemented in C#: role assignment validation and template deployments.</summary>
    private ValueTask<Result<JsonObject>> Special(ArmContext c, ArmPath path, JsonObject resource)
    {
        if (path.FullType.Equals(RoleAssignmentType, StringComparison.OrdinalIgnoreCase))
        {
            var properties = resource["properties"] as JsonObject ?? [];
            var roleId = GraphJson.ToText(properties["roleDefinitionId"]);
            if (catalog.FindRole(roleId) is null)
            {
                return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "RoleDefinitionDoesNotExist", $"The specified role definition with ID '{roleId.Split('/')[^1]}' does not exist.")).AsAsync();
            }

            if (GraphJson.AsString(properties["principalId"]) is null)
            {
                return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidPrincipalId", "A valid principal ID must be provided for role assignment.")).AsAsync();
            }

            properties["scope"] = path.Scope;
            properties.Remove("provisioningState");
            return Result.Ok(resource).AsAsync();
        }

        return path.FullType.Equals("Microsoft.Resources/deployments", StringComparison.OrdinalIgnoreCase)
            ? DeployAsync(c, path, resource)
            : Result.Ok(resource).AsAsync();
    }

    private ValueTask<Result<GraphResult>> Patch(ArmContext c) =>
        from allowed in Authorize(c, $"{c.Path.FullType}/write", c.Path.Id)
        from resource in Find(c.Path)
        from body in RequireObject(c.Body)
        from before in Hook(c, catalog.Find(c.Path.FullType), "beforePut", resource, body, resource, null)
        select GraphResult.Ok(Public(Merge(resource, body)));

    private ValueTask<Result<GraphResult>> Delete(ArmContext c)
    {
        var definition = catalog.Find(c.Path.FullType);
        var existing = engine.Store.Get(Resources, c.Path.Id.ToLowerInvariant());
        if (existing is null)
        {
            return Authorize(c, $"{c.Path.FullType}/delete", c.Path.Id).Map(_ => GraphResult.NoContent()).AsAsync();
        }

        return
            from allowed in Authorize(c, $"{c.Path.FullType}/delete", c.Path.Id)
            from before in Hook(c, definition, "beforeDelete", existing, null, existing, null)
            let deleted = DeleteTree(c.Path.Id, c.Path.SubscriptionId!, asyncLocation: definition?.Async ?? false)
            from after in Hook(c, definition, "afterDelete", existing, null, existing, null)
            select deleted;
    }

    private ValueTask<Result<GraphResult>> Action(ArmContext c)
    {
        var definition = catalog.Find(c.Path.FullType);
        var program = definition?.Actions[c.Path.Action!] ?? definition?.Actions.FirstOrDefault(a => a.Key.Equals(c.Path.Action, StringComparison.OrdinalIgnoreCase)).Value;
        return
            from allowed in Authorize(c, $"{c.Path.FullType}/{c.Path.Action}/action", c.Path.Id)
            from resource in Find(c.Path)
            from known in program is null
                ? Result.Halt<Unit>(Error(HttpStatusCode.NotFound, "InvalidResourceType", $"The resource type '{c.Path.FullType}' does not support the action '{c.Path.Action}'."))
                : Result.Ok()
            from response in RunProgram(c, program!, $"azure.providers.{c.Path.FullType.Replace('/', '.')}.actions.{c.Path.Action}", resource, c.Body, resource, null)
            select response ?? GraphResult.Json(HttpStatusCode.OK, null);
    }

    private GraphResult Accepted(ArmContext c, ArmPath path, ArmTypeDefinition? definition, JsonObject resource, HttpStatusCode status)
    {
        var result = GraphResult.Json(status, Public(resource));
        if (definition?.Async == true && status == HttpStatusCode.Created)
        {
            var operation = RecordOperation(path.SubscriptionId!, "Succeeded");
            var location = GraphJson.AsString(resource["location"]) ?? "global";
            result.WithHeader("Azure-AsyncOperation", $"{Host}/subscriptions/{path.SubscriptionId}/providers/{path.Namespace}/locations/{location}/asyncoperations/{operation}?api-version={c.ApiVersion}")
                  .WithHeader("Retry-After", "0");
        }

        return result;
    }

    private GraphResult DeleteTree(string id, string subscriptionId, bool asyncLocation)
    {
        var prefix = id.ToLowerInvariant();
        foreach (var resource in All().Where(r => Within(GraphJson.ToText(r["id"]), id)).ToList())
        {
            engine.Store.Remove(Resources, GraphJson.ToText(resource["id"]).ToLowerInvariant());
        }

        engine.Store.Remove(Resources, prefix);
        if (!asyncLocation)
        {
            return GraphResult.Json(HttpStatusCode.OK, null);
        }

        var operation = RecordOperation(subscriptionId, "Succeeded");
        return GraphResult.Accepted()
            .WithHeader("Location", $"{Host}/subscriptions/{subscriptionId}/providers/Microsoft.Resources/locations/global/operationresults/{operation}?api-version=2021-04-01")
            .WithHeader("Retry-After", "0");
    }

    // ------------------------------------------------------------------ deployments (ARM templates)

    private async ValueTask<Result<JsonObject>> DeployAsync(ArmContext c, ArmPath path, JsonObject deployment)
    {
        var properties = deployment["properties"] as JsonObject ?? [];
        if (properties["template"] is not JsonObject template)
        {
            return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidTemplate", "Deployment template is missing ('properties.template'). templateLink is not supported by the simulator."));
        }

        var rgId = path.ResourceGroup is null ? null : $"/subscriptions/{path.SubscriptionId}/resourceGroups/{path.ResourceGroup}";
        var evaluator = Evaluator(path, template, properties, rgId);

        var outputResources = new JsonArray();
        JsonObject? failure = null;
        try
        {
            foreach (var resource in (template["resources"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (resource.ContainsKey("condition") && !GraphJson.IsTruthy(evaluator.Evaluate(resource["condition"])))
                {
                    continue;
                }

                var evaluated = (JsonObject)evaluator.Evaluate(resource)!;
                var type = GraphJson.ToText(evaluated["type"]);
                var name = GraphJson.ToText(evaluated["name"]);
                var typeParts = type.Split('/');
                var nameParts = name.Split('/');
                var id = $"{rgId ?? $"/subscriptions/{path.SubscriptionId}"}/providers/{typeParts[0]}/{ArmPath.Interleave(typeParts.Skip(1), nameParts)}";
                var resourcePath = ArmPath.Parse(id, "PUT")!;
                var body = new JsonObject();
                foreach (var key in new[] { "location", "tags", "sku", "kind", "identity", "properties", "zones", "plan", "managedBy" })
                {
                    if (evaluated[key] is { } value)
                    {
                        body[key] = value.DeepClone();
                    }
                }

                var apiVersion = GraphJson.AsString(evaluated["apiVersion"]) ?? c.ApiVersion;
                var created = await Put(c with { Path = resourcePath, ApiVersion = apiVersion }, resourcePath, body).ConfigureAwait(false);
                if (created.Halted is { } halt)
                {
                    failure = new JsonObject { ["code"] = "DeploymentFailed", ["message"] = $"Resource '{id}' failed.", ["details"] = new JsonArray(halt.Body?["error"]?.DeepClone()) };
                    break;
                }

                outputResources.Add(new JsonObject { ["id"] = id });
            }
        }
        catch (DslException ex)
        {
            failure = new JsonObject { ["code"] = "InvalidTemplate", ["message"] = ex.Message };
        }

        var outputs = new JsonObject();
        if (failure is null)
        {
            foreach (var (name, output) in template["outputs"] as JsonObject ?? [])
            {
                outputs[name] = new JsonObject { ["type"] = output?["type"]?.DeepClone(), ["value"] = evaluator.Evaluate(output?["value"]) };
            }
        }

        properties.Remove("template");
        properties["provisioningState"] = failure is null ? "Succeeded" : "Failed";
        properties["timestamp"] = Iso(engine.Now);
        properties["duration"] = "PT1S";
        properties["correlationId"] = Guid.NewGuid().ToString();
        properties["outputResources"] = outputResources;
        properties["outputs"] = outputs;
        properties["mode"] ??= "Incremental";
        if (failure is not null)
        {
            properties["error"] = failure;
        }

        return Result.Ok(deployment);
    }

    private static JsonObject MergedParameters(JsonObject template, JsonObject? supplied)
    {
        var result = new JsonObject();
        foreach (var (name, definition) in template["parameters"] as JsonObject ?? [])
        {
            if (definition?["defaultValue"] is { } defaultValue)
            {
                result[name] = new JsonObject { ["value"] = defaultValue.DeepClone() };
            }
        }

        foreach (var (name, value) in supplied ?? [])
        {
            result[name] = value?.DeepClone();
        }

        return result;
    }

    // ------------------------------------------------------------------ RBAC

    private static JsonObject RoleDefinitionResource(string scope, RoleDefinition role) => new()
    {
        ["id"] = $"{scope}/providers/Microsoft.Authorization/roleDefinitions/{role.Id}",
        ["name"] = role.Id,
        ["type"] = "Microsoft.Authorization/roleDefinitions",
        ["properties"] = new JsonObject
        {
            ["roleName"] = role.RoleName,
            ["type"] = role.Raw["type"]?.DeepClone() ?? "BuiltInRole",
            ["description"] = role.Raw["description"]?.DeepClone() ?? string.Empty,
            ["assignableScopes"] = new JsonArray("/"),
            ["permissions"] = new JsonArray(new JsonObject
            {
                ["actions"] = role.Raw["actions"]?.DeepClone() ?? new JsonArray(),
                ["notActions"] = role.Raw["notActions"]?.DeepClone() ?? new JsonArray(),
                ["dataActions"] = role.Raw["dataActions"]?.DeepClone() ?? new JsonArray(),
                ["notDataActions"] = role.Raw["notDataActions"]?.DeepClone() ?? new JsonArray(),
            }),
        },
    };

    /// <summary>
    /// The <c>permissions</c> blocks of every role the caller (or its groups) holds at or above <paramref name="scopeId"/>,
    /// as Permissions - List returns them (an empty list when the caller has no access there).
    /// </summary>
    private JsonArray EffectivePermissions(CallerContext caller, string scopeId)
    {
        var principals = Principals(caller);
        var roles = All()
            .Where(r => IsType(r, RoleAssignmentType))
            .Select(r => r["properties"] as JsonObject ?? [])
            .Where(p => principals.Contains(GraphJson.ToText(p["principalId"])) && Within(scopeId, GraphJson.ToText(p["scope"])))
            .Select(p => catalog.FindRole(GraphJson.ToText(p["roleDefinitionId"])))
            .OfType<RoleDefinition>()
            .DistinctBy(r => r.Id);
        return new JsonArray([.. roles.Select(role => (JsonNode?)new JsonObject
        {
            ["actions"] = role.Raw["actions"]?.DeepClone() ?? new JsonArray(),
            ["notActions"] = role.Raw["notActions"]?.DeepClone() ?? new JsonArray(),
            ["dataActions"] = role.Raw["dataActions"]?.DeepClone() ?? new JsonArray(),
            ["notDataActions"] = role.Raw["notDataActions"]?.DeepClone() ?? new JsonArray(),
        })]);
    }

    /// <summary>Azure RBAC decision: any role assignment of the caller (or its groups) at or above the scope allows the operation.</summary>
    internal bool IsAllowed(CallerContext caller, string operation, string scopeId, bool dataAction)
    {
        if (!catalog.EnforceRbac || caller.BypassPermissionChecks)
        {
            return true;
        }

        var principals = Principals(caller);
        return All()
            .Where(r => IsType(r, RoleAssignmentType))
            .Select(r => r["properties"] as JsonObject ?? [])
            .Where(p => principals.Contains(GraphJson.ToText(p["principalId"])) && Within(scopeId, GraphJson.ToText(p["scope"])))
            .Select(p => catalog.FindRole(GraphJson.ToText(p["roleDefinitionId"])))
            .Any(role => role?.Allows(operation, dataAction) == true);
    }

    /// <summary>First stored ARM resource of a type with the given name (case-insensitive), or null.</summary>
    internal JsonObject? FindByName(string fullType, string name) =>
        All().FirstOrDefault(r => IsType(r, fullType) && string.Equals(GraphJson.ToText(r["name"]), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every stored ARM resource of a type (e.g. all <c>Microsoft.BotService/botServices</c>).</summary>
    internal IEnumerable<JsonObject> FindByType(string fullType) => All().Where(r => IsType(r, fullType));

    private Result<Unit> Authorize(ArmContext c, string operation, string scopeId)
    {
        if (IsAllowed(c.Caller, operation, scopeId, dataAction: false))
        {
            return Result.Ok();
        }

        var client = c.Caller.UserPrincipalName ?? c.Caller.AppId ?? c.Caller.ObjectId;
        return Result.Halt<Unit>(Error(HttpStatusCode.Forbidden, "AuthorizationFailed",
            $"The client '{client}' with object id '{c.Caller.ObjectId}' does not have authorization to perform action '{operation}' over scope '{scopeId}' or the scope is invalid. If access was recently granted, please refresh your credentials."));
    }

    /// <summary>The caller's object id plus the Graph groups it belongs to (direct membership).</summary>
    private HashSet<string> Principals(CallerContext caller)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (caller.ObjectId is not { } oid)
        {
            return result;
        }

        result.Add(oid);
        if (engine.Model.Services.TryGetValue("graph", out var graph))
        {
            var operation = engine.SystemOperation(graph);
            foreach (var group in engine.Resolver.QueryCollection(operation, "/groups"))
            {
                var groupId = GraphJson.ToText(group["id"]);
                if (engine.Resolver.QueryCollection(operation, $"/groups/{groupId}/members").Any(m => Eq(m["id"], oid)))
                {
                    result.Add(groupId);
                }
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ DSL integration

    private OperationContext Operation(ArmContext c) => new()
    {
        Engine = engine,
        Service = c.Service,
        Method = c.Method,
        Uri = c.Request.Uri,
        Body = c.Body,
        Caller = c.Caller,
        ServiceRoot = Host,
        Cancellation = c.Cancellation,
    };

    private ValueTask<Result<Unit>> Hook(ArmContext c, ArmTypeDefinition? definition, string hook, JsonObject item, JsonNode? input, JsonObject? existing, JsonObject? parent)
    {
        var program = definition?.Hooks[hook];
        return program is null
            ? Result.Ok().AsAsync()
            : RunProgram(c, program, $"azure.providers.{definition!.FullType.Replace('/', '.')}.hooks.{hook}", item, input, existing, parent)
                .Bind(response => (response is null ? Result.Ok() : Result.Halt<Unit>(response)).AsAsync());
    }

    /// <summary>Runs a DSL program; returns the halting response (if any) as the value.</summary>
    private async ValueTask<Result<GraphResult?>> RunProgram(ArmContext c, JsonNode program, string path, JsonObject item, JsonNode? input, JsonObject? existing, JsonObject? parent)
    {
        var operation = Operation(c);
        var scope = operation.CreateScope()
            .Set("item", item)
            .Set("input", input?.DeepClone())
            .Set("existing", existing?.DeepClone())
            .Set("parent", parent?.DeepClone())
            .Set("resourceGroup", c.Path.ResourceGroup)
            .Set("subscriptionId", c.Path.SubscriptionId);
        var outcome = await engine.Programs.GetOrCompile(program, path)(new StepContext { Engine = engine, Operation = operation, Scope = scope }).ConfigureAwait(false);
        return Result.Ok(outcome.Halted);
    }

    // ------------------------------------------------------------------ seeding

    internal async ValueTask SeedAsync(CancellationToken cancellationToken)
    {
        foreach (var subscription in (catalog.Section["subscriptions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = GraphJson.ToText(subscription["subscriptionId"]);
            engine.Store.Put(Subscriptions, id.ToLowerInvariant(), new JsonObject
            {
                ["id"] = $"/subscriptions/{id}",
                ["subscriptionId"] = id,
                ["tenantId"] = engine.Model.Tenant.Id,
                ["displayName"] = subscription["displayName"]?.DeepClone() ?? id,
                ["state"] = subscription["state"]?.DeepClone() ?? "Enabled",
                ["subscriptionPolicies"] = new JsonObject { ["locationPlacementId"] = "Public_2014-09-01", ["quotaId"] = "PayAsYouGo_2014-09-01", ["spendingLimit"] = "Off" },
                ["authorizationSource"] = "RoleBased",
            });
        }

        var system = new ArmContext(
            new SimRequest("PUT", new Uri($"{Host}/")), engine.Model.Services.Values.First(s => s.Protocol == Name),
            CallerContext.System, null, new ArmPath(ArmTarget.Resource), "seed")
        {
            Cancellation = cancellationToken,
        };
        var operation = Operation(system);
        var index = 0;
        foreach (var entry in (catalog.Section["seed"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = Template.RenderText(GraphJson.ToText(entry["id"]), operation.CreateEvalContext(operation.CreateScope()));
            var body = Template.Render(entry["body"] ?? new JsonObject(), operation.CreateEvalContext(operation.CreateScope()));
            var path = ArmPath.Parse(id, "PUT") ?? throw new DslException($"azure.seed[{index}]: '{id}' is not a resource id.");
            var context = system with { Path = path, Body = body };
            var result = path.Target == ArmTarget.ResourceGroup ? ResourceGroup(context) : await Put(context, path, body).ConfigureAwait(false);
            if (result.Halted is { } failure)
            {
                throw new DslException($"azure.seed[{index}] ({id}) failed: {failure.SerializeBody()}");
            }

            index++;
        }
    }

    // ------------------------------------------------------------------ helpers

    private IEnumerable<JsonObject> All() => engine.Store.List(Resources);

    private Result<JsonObject> Find(ArmPath path) => Result.FromNullable(engine.Store.Get(Resources, path.Id.ToLowerInvariant()), () =>
        path.ResourceGroup is { } rg && engine.Store.Get(Resources, $"/subscriptions/{path.SubscriptionId}/resourceGroups/{rg}".ToLowerInvariant()) is null
            ? RgNotFound(rg)
            : Error(HttpStatusCode.NotFound, "ResourceNotFound",
                $"The Resource '{path.FullType}/{path.Name}' under resource group '{path.ResourceGroup}' was not found. For more details please go to https://aka.ms/ARMResourceNotFoundFix"));

    private Result<JsonObject> Subscription(string id) => Result.FromNullable(engine.Store.Get(Subscriptions, id.ToLowerInvariant()),
        () => Error(HttpStatusCode.NotFound, "SubscriptionNotFound", $"The subscription '{id}' could not be found."));

    /// <summary>The containing resource group / parent resource / extension scope must exist.</summary>
    private Result<JsonObject?> Container(ArmPath path)
    {
        if (path.ResourceGroup is { } rg && engine.Store.Get(Resources, $"/subscriptions/{path.SubscriptionId}/resourceGroups/{rg}".ToLowerInvariant()) is null)
        {
            return Result.Halt<JsonObject?>(RgNotFound(rg));
        }

        if (path.SubscriptionId is { } sub && engine.Store.Get(Subscriptions, sub.ToLowerInvariant()) is null)
        {
            return Result.Halt<JsonObject?>(Error(HttpStatusCode.NotFound, "SubscriptionNotFound", $"The subscription '{sub}' could not be found."));
        }

        var containerId = path.ParentId ?? (path.Scope.Contains("/providers/", StringComparison.OrdinalIgnoreCase) ? path.Scope : null);
        if (containerId is null)
        {
            return Result.Ok<JsonObject?>(null);
        }

        var container = engine.Store.Get(Resources, containerId.ToLowerInvariant());
        return container is null
            ? Result.Halt<JsonObject?>(Error(HttpStatusCode.NotFound, "ParentResourceNotFound",
                $"Can not perform requested operation on nested resource. Parent resource '{containerId.Split('/')[^1]}' not found."))
            : Result.Ok<JsonObject?>(container);
    }

    private Result<Unit> KnownType(ArmContext c, ArmPath path, ArmTypeDefinition? definition)
    {
        if (definition is null)
        {
            return catalog.AllowUnknownTypes || path.FullType.Equals(RoleAssignmentType, StringComparison.OrdinalIgnoreCase) ||
                   path.FullType.Equals("Microsoft.Resources/deployments", StringComparison.OrdinalIgnoreCase)
                ? Result.Ok()
                : Result.Halt<Unit>(Error(HttpStatusCode.BadRequest, "NoRegisteredProviderFound", $"No registered resource provider found for type '{path.FullType}'."));
        }

        return definition.ApiVersions.Count == 0 || definition.ApiVersions.Contains(c.ApiVersion, StringComparer.OrdinalIgnoreCase) || c.ApiVersion == "seed"
            ? Result.Ok()
            : Result.Halt<Unit>(Error(HttpStatusCode.BadRequest, "NoRegisteredProviderFound",
                $"No registered resource provider found for location and API version '{c.ApiVersion}' for type '{path.FullType}'. The supported api-versions are '{string.Join(", ", definition.ApiVersions)}'."));
    }

    private Result<Unit> Registered(ArmPath path)
    {
        var state = engine.Store.Get(Registrations, $"{path.SubscriptionId}/{path.Namespace}".ToLowerInvariant());
        return state is null || GraphJson.AsString(state["registrationState"]) != "NotRegistered"
            ? Result.Ok()
            : Result.Halt<Unit>(Error(HttpStatusCode.Conflict, "MissingSubscriptionRegistration",
                $"The subscription is not registered to use namespace '{path.Namespace}'. See https://aka.ms/rps-not-found for how to register subscriptions."));
    }

    private IEnumerable<string> Providers() =>
        catalog.Namespaces
            .Concat(All().Select(r => GraphJson.ToText(r["type"]).Split('/')[0]))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);

    private JsonObject Provider(string subscriptionId, string ns)
    {
        var state = engine.Store.Get(Registrations, $"{subscriptionId}/{ns}".ToLowerInvariant());
        var types = new JsonArray();
        foreach (var type in catalog.Types.Where(t => t.FullType.StartsWith(ns + "/", StringComparison.OrdinalIgnoreCase)))
        {
            types.Add(new JsonObject
            {
                ["resourceType"] = type.FullType[(ns.Length + 1)..],
                ["locations"] = new JsonArray([.. (type.Locations ?? catalog.Locations).Select(l => (JsonNode?)l)]),
                ["apiVersions"] = new JsonArray([.. type.ApiVersions.Select(v => (JsonNode?)v)]),
            });
        }

        return new JsonObject
        {
            ["id"] = $"/subscriptions/{subscriptionId}/providers/{ns}",
            ["namespace"] = ns,
            ["registrationState"] = state?["registrationState"]?.DeepClone() ?? "Registered",
            ["registrationPolicy"] = "RegistrationRequired",
            ["resourceTypes"] = types,
        };
    }

    private GraphResult RegisterProvider(string subscriptionId, string ns, bool register)
    {
        engine.Store.Put(Registrations, $"{subscriptionId}/{ns}".ToLowerInvariant(), new JsonObject { ["registrationState"] = register ? "Registered" : "NotRegistered" });
        return GraphResult.Ok(Provider(subscriptionId, ns));
    }

    private string RecordOperation(string subscriptionId, string status)
    {
        var id = Guid.NewGuid().ToString();
        engine.Store.Put(Operations, id, new JsonObject
        {
            ["id"] = $"/subscriptions/{subscriptionId}/providers/Microsoft.Resources/operations/{id}",
            ["name"] = id,
            ["status"] = status,
            ["startTime"] = Iso(engine.Now),
            ["endTime"] = Iso(engine.Now),
            ["percentComplete"] = 100,
        });
        return id;
    }

    private IEnumerable<JsonObject> Filter(ArmContext c, IEnumerable<JsonObject> resources)
    {
        var query = c.Request.Uri.Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2 && (p[0].Equals("$filter", StringComparison.OrdinalIgnoreCase) || p[0].Equals("%24filter", StringComparison.OrdinalIgnoreCase)))
            .Select(p => Uri.UnescapeDataString(p[1].Replace('+', ' ')))
            .FirstOrDefault();
        if (query is null)
        {
            return resources;
        }

        // Microsoft.Authorization filters: assignedTo('{id}') is the principal's assignments; atScope() keeps those at or
        // above the requested scope.
        query = AssignedTo().Replace(query, m => $"principalId eq '{m.Groups["id"].Value}'");
        if (AtScope().IsMatch(query))
        {
            var scope = c.Path.Scope;
            resources = resources.Where(r => Within(scope, GraphJson.ToText(r["properties"]?["scope"])));
            query = AtScope().Replace(query, string.Empty).Trim();
            if (query.Length == 0)
            {
                return resources;
            }
        }

        if (!ODataFilter.TryParse(query, out var filter, out _))
        {
            return resources;
        }

        return resources.Where(r =>
        {
            var view = GraphJson.PublicCopy(r);
            view["resourceType"] = r["type"]?.DeepClone();

            // Role definitions and assignments filter on their properties (roleName, type, principalId, scope).
            if (GraphJson.AsString(r["type"])?.StartsWith("Microsoft.Authorization/", StringComparison.OrdinalIgnoreCase) == true)
            {
                foreach (var (name, value) in r["properties"] as JsonObject ?? [])
                {
                    view[name] = value?.DeepClone();
                }
            }

            foreach (var (tag, value) in r["tags"] as JsonObject ?? [])
            {
                if (query.Contains(tag, StringComparison.OrdinalIgnoreCase))
                {
                    view["tagName"] = tag;
                    view["tagValue"] = value?.DeepClone();
                }
            }

            return filter.Evaluate(view, engine.Functions);
        });
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"assignedTo\('(?<id>[^']*)'\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AssignedTo();

    [System.Text.RegularExpressions.GeneratedRegex(@"(\s+and\s+)?atScope\(\)(\s+and\s+)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex AtScope();

    /// <summary>
    /// True when the caller (or one of its groups) holds a role assignment at or inside <paramref name="scopeId"/> whose
    /// role grants control-plane actions (Reader and up; data-plane-only roles such as Key Vault Secrets User do not
    /// make a subscription visible).
    /// </summary>
    private bool HasAssignmentWithin(CallerContext caller, string scopeId)
    {
        if (!catalog.EnforceRbac || caller.BypassPermissionChecks)
        {
            return true;
        }

        var principals = Principals(caller);
        return All()
            .Where(r => IsType(r, RoleAssignmentType))
            .Select(r => r["properties"] as JsonObject ?? [])
            .Where(p => principals.Contains(GraphJson.ToText(p["principalId"])) && Within(GraphJson.ToText(p["scope"]), scopeId))
            .Any(p => catalog.FindRole(GraphJson.ToText(p["roleDefinitionId"]))?.Raw["actions"] is JsonArray { Count: > 0 });
    }

    // ------------------------------------------------------------------ tags at scope (Microsoft.Resources/tags/default)

    /// <summary>
    /// Tags - Get / Create Or Update / Update / Delete At Scope: the <c>default</c> tags resource of a subscription,
    /// resource group or resource reads and writes that scope's tags. PATCH takes <c>operation: Merge | Replace | Delete</c>.
    /// </summary>
    private Result<GraphResult> Tags(ArmContext c)
    {
        var marker = c.Path.Id.LastIndexOf("/providers/" + TagsType, StringComparison.OrdinalIgnoreCase);
        var scopeId = marker > 0 ? c.Path.Id[..marker] : c.Path.Id;
        var isSubscription = string.Equals(scopeId, $"/subscriptions/{c.Path.SubscriptionId}", StringComparison.OrdinalIgnoreCase);
        var store = isSubscription ? Subscriptions : Resources;
        var key = isSubscription ? c.Path.SubscriptionId!.ToLowerInvariant() : scopeId.ToLowerInvariant();
        var target = engine.Store.Get(store, key);
        if (target is null || !string.Equals(c.Path.Name, "default", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Halt<GraphResult>(Error(HttpStatusCode.NotFound, "ResourceNotFound", $"The Resource '{scopeId}' was not found."));
        }

        var access = c.Method switch { "GET" => "read", "DELETE" => "delete", _ => "write" };
        return
            from allowed in Authorize(c, $"{TagsType}/{access}", scopeId)
            from tags in c.Method switch
            {
                "GET" => Result.Ok(target["tags"] as JsonObject ?? []),
                "DELETE" => Result.Ok(new JsonObject()),
                "PUT" => RequireObject(c.Body).Map(body => (JsonObject)(body["properties"]?["tags"]?.DeepClone() as JsonObject ?? [])),
                "PATCH" => RequireObject(c.Body).Bind(body => PatchTags(target["tags"] as JsonObject ?? [], body)),
                _ => Result.Halt<JsonObject>(Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", $"'{c.Method}' is not supported on tags.")),
            }
            select StoreTags(store, key, target, tags, scopeId, c.Method);
    }

    private static Result<JsonObject> PatchTags(JsonObject current, JsonObject body)
    {
        var given = body["properties"]?["tags"] as JsonObject ?? [];
        var result = (JsonObject)current.DeepClone();
        switch (GraphJson.AsString(body["operation"])?.ToLowerInvariant())
        {
            case "merge":
                foreach (var (name, value) in given)
                {
                    result[name] = value?.DeepClone();
                }

                return Result.Ok(result);
            case "replace":
                return Result.Ok((JsonObject)given.DeepClone());
            case "delete":
                foreach (var (name, value) in given)
                {
                    // A name deletes the tag; a name/value pair deletes it only when the value matches.
                    if (result.TryGetPropertyValue(name, out var existing) &&
                        (string.IsNullOrEmpty(GraphJson.AsString(value)) || string.Equals(GraphJson.ToText(existing), GraphJson.ToText(value), StringComparison.Ordinal)))
                    {
                        result.Remove(name);
                    }
                }

                return Result.Ok(result);
            default:
                return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidRequestContent",
                    "The request content was invalid: 'operation' must be one of Merge, Replace or Delete."));
        }
    }

    private GraphResult StoreTags(string store, string key, JsonObject target, JsonObject tags, string scopeId, string method)
    {
        if (method != "GET")
        {
            target["tags"] = tags.DeepClone();
            engine.Store.Put(store, key, target);
        }

        return GraphResult.Ok(new JsonObject
        {
            ["id"] = $"{scopeId}/providers/{TagsType}/default",
            ["name"] = "default",
            ["type"] = TagsType,
            ["properties"] = new JsonObject { ["tags"] = tags.DeepClone() },
        });
    }

    // ------------------------------------------------------------------ deployment preflight (validate)

    /// <summary>
    /// Deployments - Validate: the template is evaluated (parameters, variables, conditions, resource ids) and checked
    /// against the known resource types, but nothing is deployed. 200 with <c>validatedResources</c>, or 400 InvalidTemplate.
    /// </summary>
    private Result<GraphResult> ValidateDeployment(ArmContext c)
    {
        var path = c.Path;
        return
            from allowed in Authorize(c, $"{DeploymentType}/validate/action", path.Id)
            from body in RequireObject(c.Body)
            from validated in Preflight(path, body)
            select GraphResult.Ok(validated);
    }

    private Result<JsonObject> Preflight(ArmPath path, JsonObject deployment)
    {
        var properties = deployment["properties"] as JsonObject ?? [];
        if (properties["template"] is not JsonObject template)
        {
            return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidTemplate", "Deployment template is missing ('properties.template'). templateLink is not supported by the simulator."));
        }

        var rgId = path.ResourceGroup is null ? null : $"/subscriptions/{path.SubscriptionId}/resourceGroups/{path.ResourceGroup}";
        var evaluator = Evaluator(path, template, properties, rgId);
        var validated = new JsonArray();
        try
        {
            foreach (var resource in (template["resources"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (resource.ContainsKey("condition") && !GraphJson.IsTruthy(evaluator.Evaluate(resource["condition"])))
                {
                    continue;
                }

                var evaluated = (JsonObject)evaluator.Evaluate(resource)!;
                var type = GraphJson.ToText(evaluated["type"]);
                var name = GraphJson.ToText(evaluated["name"]);
                if (catalog.Find(type) is null)
                {
                    return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidTemplate",
                        $"Deployment template validation failed: 'The resource type '{type}' could not be found in the namespace '{type.Split('/')[0]}'.'"));
                }

                var typeParts = type.Split('/');
                validated.Add(new JsonObject
                {
                    ["id"] = $"{rgId ?? $"/subscriptions/{path.SubscriptionId}"}/providers/{typeParts[0]}/{ArmPath.Interleave(typeParts.Skip(1), name.Split('/'))}",
                });
            }
        }
        catch (DslException ex)
        {
            return Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidTemplate", $"Deployment template validation failed: '{ex.Message}'."));
        }

        return Result.Ok(new JsonObject
        {
            ["id"] = path.Id,
            ["name"] = path.Name,
            ["type"] = DeploymentType,
            ["properties"] = new JsonObject
            {
                ["templateHash"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(GraphJson.Serialize(template))))[..20],
                ["parameters"] = properties["parameters"]?.DeepClone(),
                ["mode"] = properties["mode"]?.DeepClone() ?? "Incremental",
                ["provisioningState"] = "Succeeded",
                ["timestamp"] = Iso(engine.Now),
                ["duration"] = "PT0S",
                ["correlationId"] = Guid.NewGuid().ToString(),
                ["validatedResources"] = validated,
            },
        });
    }

    private ArmTemplateEvaluator Evaluator(ArmPath path, JsonObject template, JsonObject properties, string? rgId)
    {
        var rg = rgId is null ? null : engine.Store.Get(Resources, rgId.ToLowerInvariant());
        return new ArmTemplateEvaluator(
            MergedParameters(template, properties["parameters"] as JsonObject),
            template["variables"] as JsonObject ?? [],
            rg is null ? new JsonObject() : new JsonObject { ["id"] = rgId, ["name"] = path.ResourceGroup, ["location"] = rg["location"]?.DeepClone(), ["type"] = "Microsoft.Resources/resourceGroups" },
            new JsonObject { ["id"] = $"/subscriptions/{path.SubscriptionId}", ["subscriptionId"] = path.SubscriptionId, ["tenantId"] = engine.Model.Tenant.Id },
            new JsonObject { ["name"] = path.Name },
            reference => engine.Store.Get(Resources, (reference.StartsWith('/') ? reference : $"{rgId}/providers/{reference}").ToLowerInvariant()),
            engine.Now);
    }

    private static bool InCollection(JsonObject resource, ArmPath path)
    {
        var parent = GraphJson.AsString(resource["_parent"]);
        if (path.Types.Count > 1)
        {
            return string.Equals(parent, path.Id, StringComparison.OrdinalIgnoreCase);
        }

        return parent is null && Within(GraphJson.ToText(resource["id"]), path.Scope);
    }

    private static Result<JsonObject> RequireObject(JsonNode? body) => body is JsonObject obj
        ? Result.Ok(obj)
        : Result.Halt<JsonObject>(Error(HttpStatusCode.BadRequest, "InvalidRequestContent", "The request content was invalid and could not be deserialized: a JSON object is required."));

    private Result<string?> Location(JsonObject body, bool required, ArmTypeDefinition? definition = null)
    {
        var available = definition?.Locations ?? catalog.Locations;
        var location = GraphJson.AsString(body["location"])?.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (location is null)
        {
            return required
                ? Result.Halt<string?>(Error(HttpStatusCode.BadRequest, "LocationRequired", "The location property is required for this definition."))
                : Result.Ok<string?>(null);
        }

        return location == "global" || available.Contains(location, StringComparer.OrdinalIgnoreCase)
            ? Result.Ok<string?>(location)
            : Result.Halt<string?>(Error(HttpStatusCode.BadRequest, "LocationNotAvailableForResourceType",
                $"The provided location '{location}' is not available for resource type '{definition?.FullType}'. List of available regions is '{string.Join(",", available)}'."));
    }

    private static JsonObject Merge(JsonObject resource, JsonObject patch)
    {
        foreach (var key in new[] { "tags" })
        {
            if (patch[key] is JsonObject replacement)
            {
                resource[key] = replacement.DeepClone(); // ARM PATCH replaces the tags object
                patch = (JsonObject)patch.DeepClone();
                patch.Remove(key);
            }
        }

        GraphJson.DeepMerge(resource, patch);
        return resource;
    }

    private static GraphResult List(IEnumerable<JsonObject> items) =>
        GraphResult.Ok(new JsonObject { ["value"] = new JsonArray([.. items.Select(i => (JsonNode?)Public(i))]) });

    private static JsonObject Public(JsonObject resource) => GraphJson.PublicCopy(resource);

    private static bool IsType(JsonObject resource, string type) => string.Equals(GraphJson.ToText(resource["type"]), type, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="id"/> is <paramref name="scope"/> or lies beneath it.</summary>
    private static bool Within(string id, string scope)
    {
        var normalizedScope = scope.TrimEnd('/');
        return normalizedScope.Length == 0 ||
               id.Equals(normalizedScope, StringComparison.OrdinalIgnoreCase) ||
               id.StartsWith(normalizedScope + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Eq(JsonNode? node, string? value) => value is not null && string.Equals(GraphJson.ToText(node), value, StringComparison.OrdinalIgnoreCase);

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static GraphResult RgNotFound(string rg) => Error(HttpStatusCode.NotFound, "ResourceGroupNotFound", $"Resource group '{rg}' could not be found.");

    private static GraphResult Error(HttpStatusCode status, string code, string message) =>
        GraphResult.Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });
}
