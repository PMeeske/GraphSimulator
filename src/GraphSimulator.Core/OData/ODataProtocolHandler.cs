using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Ast;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.Visitors;

namespace GraphSimulator.Core.OData;

/// <summary>
/// Serves every service declared with <c>protocol: odata</c> (Microsoft Graph, Copilot APIs on Graph,
/// SharePoint REST, Azure data planes such as Key Vault): version routing, JSON batching, <c>$count</c>,
/// the service document, authentication, AST parsing and visitor dispatch.
/// </summary>
public sealed partial class ODataProtocolHandler(SimulationEngine engine) : IProtocolHandler
{
    private const int MaxBatchRequests = 20;

    /// <summary>The caller of a request without a token, until its path is known (see <see cref="Authenticate"/>).</summary>
    private static readonly CallerContext Unauthenticated = CallerContext.Anonymous(null);

    public string Name => "odata";

    public int Priority => 100;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return engine.Model.FindService(request.Uri) is { } service &&
               string.Equals(service.Protocol, "odata", StringComparison.OrdinalIgnoreCase);
    }

    public async ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var service = engine.Model.FindService(request.Uri)!;
        var requestId = Guid.NewGuid().ToString();
        var result = await HandleCoreAsync(request, service, requestId, cancellationToken).ConfigureAwait(false);
        if (result is { IsRouteNotImplemented: true, UnknownSegment: { } segment } && service.UnknownSegment is { } answer)
        {
            result = GraphErrors.UnknownSegment(segment, answer);
        }

        if (request.Method == "HEAD" && result.IsSuccess)
        {
            result = GraphResult.Json(result.StatusCode, null);
        }

        return SimulationEngine.Finalize(result, request, requestId, engine.Now);
    }

    /// <summary>Parsed request route: version, service root, remaining resource segments and special endpoints.</summary>
    private sealed record Route(string? Version, string ServiceRoot, IReadOnlyList<string> Segments, bool CountOnly, bool IsBatch)
    {
        /// <summary>Inline function parameters (<c>search(q='budget')</c>) as extra query parameters.</summary>
        public string FunctionQuery { get; init; } = string.Empty;
    }

    /// <summary>The request pipeline as an async Kleisli comprehension: the first failing stage halts with its error.</summary>
    private ValueTask<GraphResult> HandleCoreAsync(SimRequest request, ServiceDefinition service, string requestId, CancellationToken cancellationToken) =>
        (from route in ParseRoute(request, service)
         from response in route.IsBatch
             ? BatchAsync(request, service, route.ServiceRoot, cancellationToken)
             : ServeAsync(request, service, route, requestId, cancellationToken)
         select response).Collapse();

    private ValueTask<Result<GraphResult>> ServeAsync(SimRequest request, ServiceDefinition service, Route route, string requestId, CancellationToken cancellationToken) =>
        from query in ProtocolPipeline.Query(WithFunctionParameters(route.CountOnly ? WithCount(request.Uri.Query) : request.Uri.Query, route.FunctionQuery))
        from body in ProtocolPipeline.Body(request)
        from caller in Authenticate(request, service)
        let operation = new OperationContext
        {
            Engine = engine,
            Service = service,
            Method = request.Method == "HEAD" ? "GET" : request.Method,
            Uri = request.Uri,
            Query = query,
            Body = body.Json,
            RawBody = body.Raw,
            RawBodyBytes = body.Bytes,
            ContentType = request.Header("Content-Type"),
            Headers = request.Headers,
            Caller = caller,
            Version = route.Version,
            ServiceRoot = route.ServiceRoot,
            RequestId = requestId,
            Partition = GraphJson.AsBool(service.Raw["partitionByHost"]) == true ? request.Uri.Host.ToLowerInvariant() : null,
            Cancellation = cancellationToken,
        }
        from response in route.Segments.Count > 0
            ? VisitAsync(operation, route)
            : (ReferenceEquals(caller, Unauthenticated) ? Result.Halt<GraphResult>(engine.MissingToken(service)) : Result.Ok(ServiceDocument(operation))).AsAsync()
        select route.CountOnly ? AsCount(response) : response;

    /// <summary>
    /// A request without a token is refused, unless it addresses a resource marked <c>anonymous: true</c> (a
    /// pre-authenticated URL such as the <c>uploadUrl</c> of an upload session). Only the parsed path tells, so a service
    /// that has such resources lets the request through to <see cref="VisitAsync"/>, which refuses every other path.
    /// </summary>
    private Result<CallerContext> Authenticate(SimRequest request, ServiceDefinition service) =>
        request.CallerOverride is null && !service.Anonymous && service.HasAnonymousResources &&
        string.IsNullOrWhiteSpace(request.Header("Authorization")) && engine.RequiresToken(service)
            ? Result.Ok(Unauthenticated)
            : ProtocolPipeline.Authenticate(engine, request, service);

    private static bool AddressesAnonymousResource(ParsedPath parsed)
    {
        for (IGraphNode? node = parsed.Root; node is not null; node = node.Next)
        {
            if (node.Definition is { Anonymous: true })
            {
                return true;
            }
        }

        return false;
    }

    private static Result<Route> ParseRoute(SimRequest request, ServiceDefinition service)
    {
        var segments = request.Uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToList();

        // Optional fixed prefix (e.g. SharePoint "_api").
        var basePath = GraphJson.AsString(service.Raw["basePath"])?.Trim('/');
        foreach (var prefix in (basePath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segments.Count == 0 || !string.Equals(segments[0], prefix, StringComparison.OrdinalIgnoreCase))
            {
                return Result.Halt<Route>(GraphErrors.RouteNotImplemented(request.Uri.AbsolutePath, $"Expected the '/{prefix}' prefix."));
            }

            segments.RemoveAt(0);
        }

        string? version = null;
        if (service.Versions.Count > 0)
        {
            version = segments.Count == 0
                ? null
                : service.Versions.FirstOrDefault(v => string.Equals(v, segments[0], StringComparison.OrdinalIgnoreCase));
            if (version is not null)
            {
                segments.RemoveAt(0);
            }
            else if (!service.VersionOptional)
            {
                return Result.Halt<Route>(GraphErrors.BadRequest(segments.Count == 0 ? "Invalid version." : $"Invalid version: {segments[0]}"));
            }
        }

        var serviceRoot = request.Uri.GetLeftPart(UriPartial.Authority) +
                          (basePath is { Length: > 0 } ? "/" + basePath : string.Empty) +
                          (version is null ? string.Empty : "/" + version);
        var isBatch = segments is ["$batch"] && request.Method == "POST";
        var countOnly = !isBatch && segments.Count > 0 && segments[^1] == "$count";
        if (countOnly)
        {
            segments.RemoveAt(segments.Count - 1);
        }

        var functionQuery = new System.Text.StringBuilder();

        // Path-based addressing (OneDrive/SharePoint): /root:/folder/file.txt:/content → /root/{method}ContentByPath?path=/folder/file.txt
        var open = segments.FindIndex(s => s.Length > 1 && s.EndsWith(':'));
        if (open >= 0)
        {
            var close = open + 1;
            while (close < segments.Count && !segments[close].EndsWith(':'))
            {
                close++;
            }

            var end = Math.Min(close, segments.Count - 1);
            var pathParts = segments.Skip(open + 1).Take(end - open).Select(p => p.TrimEnd(':')).ToList();
            var suffix = close < segments.Count - 1 ? segments[close + 1] : "item";
            var rest = close < segments.Count - 1 ? segments.Skip(close + 2).ToList() : [];
            var anchor = segments[open].TrimEnd(':');
            var name = $"{request.Method.ToLowerInvariant()}{char.ToUpperInvariant(suffix[0])}{suffix[1..]}ByPath";
            segments = [.. segments.Take(open), anchor, name, .. rest];
            functionQuery.Append("&path=").Append(Uri.EscapeDataString("/" + string.Join('/', pathParts)));
        }

        // Namespace-qualified operation segments (`microsoft.graph.delta`, `Microsoft.Dynamics.CRM.PvaPublish`) address the
        // same bound operation as the bare name; the namespaces come from the service (`namespaces:`).
        var namespaces = (service.Raw["namespaces"] as JsonArray ?? []).Select(GraphJson.ToText).Where(n => n.Length > 0).ToList();
        for (var i = 0; i < segments.Count && namespaces.Count > 0; i++)
        {
            var qualified = namespaces.FirstOrDefault(n => segments[i].Length > n.Length + 1 &&
                                                           segments[i].StartsWith(n + ".", StringComparison.OrdinalIgnoreCase));
            if (qualified is not null)
            {
                segments[i] = segments[i][(qualified.Length + 1)..];
            }
        }

        for (var i = 0; i < segments.Count; i++)
        {
            // OData key predicate: `bots(<guid>)`, `users('id')`, `items(42)` → the collection segment, then the key.
            var key = KeyPredicate().Match(segments[i]);
            if (key.Success)
            {
                var value = key.Groups["key"].Value;
                if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
                {
                    value = value[1..^1].Replace("''", "'", StringComparison.Ordinal);
                }

                segments[i] = key.Groups["name"].Value;
                segments.Insert(i + 1, value);
                i++;
                continue;
            }

            var call = FunctionCall().Match(segments[i]);
            if (!call.Success)
            {
                continue;
            }

            segments[i] = call.Groups["name"].Value;
            var arguments = SplitArguments(call.Groups["args"].Value).ToList();

            // Alternate keys: /applications(appId='…'), /servicePrincipals(appId='…'), /users(userPrincipalName='…').
            // A named key (/directoryRoles(roleTemplateId='…')) is addressed by its documented segment form
            // (/directoryRoles/roleTemplateId=…), which the model declares as a key of the resource.
            if (arguments.Count == 1 && arguments[0].Split('=', 2) is [var keyName, var keyValue] &&
                AlternateKeys.Contains(keyName.Trim()))
            {
                var keyText = keyValue.Trim().Trim('\'').Replace("''", "'", StringComparison.Ordinal);
                segments.Insert(i + 1, NamedKeys.TryGetValue(keyName.Trim(), out var named) ? $"{named}={keyText}" : keyText);
                continue;
            }

            foreach (var argument in arguments.Where(a => a.Contains('=', StringComparison.Ordinal)))
            {
                var pair = argument.Split('=', 2);
                var value = pair[1].Trim();
                if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
                {
                    value = value[1..^1].Replace("''", "'", StringComparison.Ordinal);
                }

                functionQuery.Append('&').Append(Uri.EscapeDataString(pair[0].Trim())).Append('=').Append(Uri.EscapeDataString(value));
            }
        }

        return Result.Ok(new Route(version, serviceRoot, segments, countOnly, isBatch) { FunctionQuery = functionQuery.ToString() });
    }

    private static readonly HashSet<string> AlternateKeys = new(StringComparer.OrdinalIgnoreCase) { "appId", "id", "userPrincipalName", "uniqueName", "key", "roleTemplateId" };

    /// <summary>Alternate keys whose path segment keeps the key name (<c>roleTemplateId={id}</c>).</summary>
    private static readonly HashSet<string> NamedKeys = new(StringComparer.OrdinalIgnoreCase) { "roleTemplateId" };

    /// <summary>
    /// JSON batching rules (learn.microsoft.com/graph/json-batching): every request needs an id that is unique in the
    /// batch, a method and a url; a request with a body must carry a Content-Type header; <c>dependsOn</c> must name
    /// other requests of the batch and defines execution order (a dependency runs first even when listed later).
    /// Returns the execution order, or the 400 the service answers.
    /// </summary>
    private static Result<List<JsonObject>> OrderBatch(JsonArray requests)
    {
        var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in requests)
        {
            if (item is not JsonObject request || GraphJson.AsString(request["id"]) is not { Length: > 0 } id ||
                GraphJson.AsString(request["method"]) is null || GraphJson.AsString(request["url"]) is null)
            {
                return Result.Halt<List<JsonObject>>(GraphErrors.BadRequest("Invalid batch payload: each request needs an 'id', a 'method' and a 'url'."));
            }

            if (!byId.TryAdd(id, request))
            {
                return Result.Halt<List<JsonObject>>(GraphErrors.BadRequest($"Batch request contains duplicate request id '{id}'. Request ids must be unique."));
            }

            var hasContentType = (request["headers"] as JsonObject ?? []).Any(h => string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase));
            if (request["body"] is not null && !hasContentType)
            {
                return Result.Halt<List<JsonObject>>(GraphErrors.BadRequest($"Write request id : {id} does not contain Content-Type header or body."));
            }
        }

        var ordered = new List<JsonObject>();
        var marks = new Dictionary<string, bool>(StringComparer.Ordinal); // false = visiting, true = done
        string? Visit(string id)
        {
            if (marks.TryGetValue(id, out var done))
            {
                return done ? null : $"Request id '{id}' has a circular dependency.";
            }

            marks[id] = false;
            foreach (var dependency in (byId[id]["dependsOn"] as JsonArray ?? []).Select(GraphJson.ToText))
            {
                if (!byId.ContainsKey(dependency))
                {
                    return $"Request id '{id}' depends on '{dependency}', which is not part of the batch.";
                }

                if (Visit(dependency) is { } problem)
                {
                    return problem;
                }
            }

            marks[id] = true;
            ordered.Add(byId[id]);
            return null;
        }

        foreach (var id in byId.Keys)
        {
            if (Visit(id) is { } problem)
            {
                return Result.Halt<List<JsonObject>>(GraphErrors.BadRequest(problem));
            }
        }

        return Result.Ok(ordered);
    }

    private static string WithFunctionParameters(string query, string functionQuery) =>
        functionQuery.Length == 0 ? query : (query.Length > 1 ? query + functionQuery : "?" + functionQuery[1..]);

    private static IEnumerable<string> SplitArguments(string text)
    {
        var start = 0;
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\'')
            {
                quoted = !quoted;
            }
            else if (text[i] == ',' && !quoted)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }

        yield return text[start..];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?<name>[A-Za-z_]\w*)\((?<key>'(?:[^']|'')*'|[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}|-?\d+)\)$")]
    private static partial System.Text.RegularExpressions.Regex KeyPredicate();

    // `name(a=1,b='x')` and the parameterless call syntax `name()` (e.g. `/me/mailFolders/delta()`, as Thunderbird sends it).
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?<name>[A-Za-z_][\w.]*)\((?<args>(?:[A-Za-z_]\w*\s*=.*)?)\)$")]
    private static partial System.Text.RegularExpressions.Regex FunctionCall();

    private async ValueTask<Result<GraphResult>> VisitAsync(OperationContext operation, Route route)
    {
        var parsed = PathParser.Parse(operation.Service, route.Version, route.Segments, definition => engine.RenderAlias(operation, definition));
        if (ReferenceEquals(operation.Caller, Unauthenticated) && !AddressesAnonymousResource(parsed))
        {
            return Result.Halt<GraphResult>(engine.MissingToken(operation.Service));
        }

        if (!parsed.Success)
        {
            return Result.Halt<GraphResult>(parsed.Error!);
        }

        GraphVisitorBase? visitor = operation.Method switch
        {
            "GET" => new GetGraphVisitor(),
            "POST" => new PostGraphVisitor(),
            "PATCH" => new PatchGraphVisitor(),
            "PUT" => new PutGraphVisitor(),
            "DELETE" => new DeleteGraphVisitor(),
            _ => null,
        };

        if (visitor is null)
        {
            return Result.Halt<GraphResult>(GraphResult.Error(HttpStatusCode.MethodNotAllowed, "Request_BadRequest", $"Method '{operation.Method}' is not supported."));
        }

        return Result.Ok(await parsed.Root!.Accept(visitor, new TraversalState { Operation = operation }).ConfigureAwait(false));
    }

    private static string WithCount(string query) => (query.Length > 1 ? query + "&" : "?") + "$count=true";

    private static GraphResult AsCount(GraphResult response) =>
        response.IsSuccess && response.Body?["@odata.count"] is { } count
            ? GraphResult.Content(HttpStatusCode.OK, GraphJson.ToText(count), "text/plain")
            : response;

    private static GraphResult ServiceDocument(OperationContext operation)
    {
        var value = new JsonArray();
        foreach (var (name, definition) in operation.Service.Resources.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            value.Add(new JsonObject
            {
                ["name"] = name,
                ["kind"] = definition.Kind is ResourceKind.Singleton or ResourceKind.Alias ? "Singleton" : "EntitySet",
                ["url"] = name,
            });
        }

        return GraphResult.Ok(new JsonObject
        {
            ["@odata.context"] = $"{operation.ServiceRoot}/$metadata",
            ["value"] = value,
        });
    }

    /// <summary>
    /// JSON batching (<c>POST /$batch</c>): sequential execution honoring <c>dependsOn</c> order. Each inner request is
    /// awaited on this call flow (the store gate is re-entrant), never run concurrently: forks would share the hold.
    /// </summary>
    private async ValueTask<Result<GraphResult>> BatchAsync(SimRequest request, ServiceDefinition service, string serviceRoot, CancellationToken cancellationToken)
    {
        // A batch without a token is refused as a whole, before any of its steps runs.
        if (request.CallerOverride is null && !service.Anonymous && string.IsNullOrWhiteSpace(request.Header("Authorization")) && engine.RequiresToken(service))
        {
            return Result.Halt<GraphResult>(engine.MissingToken(service));
        }

        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(request.Body ?? string.Empty) as JsonObject;
        }
        catch (JsonException)
        {
            payload = null;
        }

        if (payload?["requests"] is not JsonArray requests)
        {
            return Result.Halt<GraphResult>(GraphErrors.BadRequest("Invalid batch payload: 'requests' array expected."));
        }

        if (requests.Count > MaxBatchRequests)
        {
            return Result.Halt<GraphResult>(GraphErrors.BadRequest($"Number of batch request steps exceeds the maximum value of {MaxBatchRequests}."));
        }

        if (!OrderBatch(requests).TryGetValue(out var ordered, out var invalid))
        {
            return Result.Halt<GraphResult>(invalid);
        }

        var responses = new JsonArray();
        var failed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in ordered)
        {
            var id = GraphJson.ToText(item["id"]);
            var dependsOn = (item["dependsOn"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [];
            if (dependsOn.Any(failed.Contains))
            {
                failed.Add(id);
                responses.Add(new JsonObject
                {
                    ["id"] = id,
                    ["status"] = 424,
                    ["body"] = GraphResult.Error((HttpStatusCode)424, "FailedDependency", "A dependent request failed.").Body,
                });
                continue;
            }

            var relative = GraphJson.ToText(item["url"]);
            var url = relative.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? relative : $"{serviceRoot}/{relative.TrimStart('/')}";
            var headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in item["headers"] as JsonObject ?? [])
            {
                headers[name] = GraphJson.ToText(value);
            }

            var inner = new SimRequest((GraphJson.AsString(item["method"]) ?? "GET").ToUpperInvariant(), new Uri(url))
            {
                Headers = headers,
                Body = item["body"] is { } body ? (body is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : GraphJson.Serialize(body)) : null,
                CallerOverride = request.CallerOverride,
            };
            var result = await engine.HandleAsync(inner, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                failed.Add(id);
            }

            var responseHeaders = new JsonObject();
            foreach (var (name, value) in result.Headers)
            {
                if (name is "Content-Type" or "Location" or "ETag" || name.StartsWith("x-ms", StringComparison.OrdinalIgnoreCase))
                {
                    responseHeaders[name] = value;
                }
            }

            responses.Add(new JsonObject
            {
                ["id"] = id,
                ["status"] = (int)result.StatusCode,
                ["headers"] = responseHeaders,
                // Non-JSON bodies: text as a string, binary content base64-encoded (json-batching).
                ["body"] = result.Body?.DeepClone() ?? (result.Text is null && result.Bytes is null ? null : JsonValue.Create(result.SerializeBody())),
            });
        }

        return Result.Ok(GraphResult.Ok(new JsonObject { ["responses"] = responses }));
    }
}
