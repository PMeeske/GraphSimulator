using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Modules.Identity;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Teams;

/// <summary>
/// Microsoft Teams as a Bot Framework / Microsoft 365 Agents SDK channel. Protocol primitives only — which messages
/// reach which bot, the activity JSON, and how connector calls change Teams state are DSL (<c>packs/teams-bots.yaml</c>):
/// <list type="bullet">
/// <item><c>protocol: botframework-openid</c> — <c>login.botframework.com/v1/.well-known/openidconfiguration</c> and
/// <c>/keys</c>: the channel's signing key, endorsed for the service's <c>endorsements</c> (default <c>msteams</c>).</item>
/// <item><c>botframeworktoken(botAppId, serviceUrl)</c> — the channel → bot bearer token (<c>iss</c>
/// <c>https://api.botframework.com</c>, <c>aud</c> = the bot's app id, <c>serviceurl</c> claim), RS256 with that key.</item>
/// <item><c>protocol: botconnector</c> — the Bot Connector REST API (<c>{serviceUrl}v3/conversations/...</c>,
/// <c>v3/teams/...</c>): authenticates the bot's app-only token for the service <c>audiences</c> and runs the DSL program
/// <c>services.{name}.operations.{operation}</c>.</item>
/// </list>
/// Delivering activities to a bot uses the generic <c>http</c> step (store gate released while the bot works).
/// </summary>
public sealed class TeamsModule : ISimulationModule, IDisposable
{
    public string Name => "teams";

    /// <summary>The Bot Framework channel's token-signing key (separate from the Entra tenant key, as in production).</summary>
    public SigningKeys ChannelKeys { get; } = new("CN=GraphSimulator Bot Framework Channel");

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.AddHandler(new BotFrameworkOpenIdHandler(engine, ChannelKeys));
        engine.AddHandler(new BotConnectorProtocolHandler(engine));
        engine.AddValidator(BotConnectorProtocolHandler.Validate);

        // botframeworktoken(botAppId, serviceUrl[, lifetimeSeconds]). Wall-clock times on purpose: the bot validates
        // nbf/exp against its own clock, not the simulation clock.
        engine.Functions.Register("botframeworktoken", (_, a) =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var lifetime = (long)(GraphJson.AsNumber(a.ElementAtOrDefault(2)) ?? 3600);
            return JsonValue.Create(ChannelKeys.Sign(new JsonObject
            {
                ["serviceurl"] = GraphJson.ToText(a.ElementAtOrDefault(1)),
                ["nbf"] = now - 300,
                ["exp"] = now + lifetime,
                ["iss"] = BotFrameworkOpenIdHandler.Issuer,
                ["aud"] = GraphJson.ToText(a.ElementAtOrDefault(0)),
            }));
        });

        // teamsid('29:', userId) → reversible opaque Teams id (29: users, a: personal conversations);
        // teamsidvalue(id) → the value back (null when the id was not minted here, e.g. a raw AAD object id).
        engine.Functions.Register("teamsid", (_, a) =>
            JsonValue.Create(GraphJson.ToText(a.ElementAtOrDefault(0)) + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(GraphJson.ToText(a.ElementAtOrDefault(1))))));
        engine.Functions.Register("teamsidvalue", (_, a) => TeamsIdValue(GraphJson.ToText(a.ElementAtOrDefault(0))) is { } value ? JsonValue.Create(value) : null);

        // teamstext(html) → Bot Framework activity text: <at id="0">Name</at> → <at>Name</at>, other markup dropped.
        engine.Functions.Register("teamstext", (_, a) => JsonValue.Create(TeamsMarkup.ToActivityText(GraphJson.ToText(a.ElementAtOrDefault(0)))));

        // teamshtml(text, entities) → { html, mentions: [{ id, mentionText, mentioned }] } for a chatMessage body:
        // text is escaped, <at>Name</at> becomes <at id="n">Name</at> paired with the activity's mention entity.
        engine.Functions.Register("teamshtml", (_, a) => TeamsMarkup.ToMessageHtml(GraphJson.ToText(a.ElementAtOrDefault(0)), a.ElementAtOrDefault(1) as JsonArray ?? []));

        // teamsmessageid() → Teams message id: epoch milliseconds as a string, strictly increasing.
        long last = 0;
        engine.Functions.Register("teamsmessageid", (_, _) =>
        {
            var next = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Interlocked.Read(ref last) + 1);
            Interlocked.Exchange(ref last, next);
            return JsonValue.Create(next.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });

        engine.SetFeature(this);
    }

    public void Dispose() => ChannelKeys.Dispose();

    private static string? TeamsIdValue(string id)
    {
        var colon = id.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return null;
        }

        try
        {
            var value = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(id.AsSpan(colon + 1)));
            return value.Length > 0 && value.All(c => !char.IsControl(c)) ? value : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Conversions between Teams message HTML (Graph <c>chatMessage.body</c>) and Bot Framework activity text.</summary>
internal static partial class TeamsMarkup
{
    [System.Text.RegularExpressions.GeneratedRegex("<at\\b[^>]*>(.*?)</at>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline, 200)]
    private static partial System.Text.RegularExpressions.Regex HtmlMention();

    [System.Text.RegularExpressions.GeneratedRegex("<at>(.*?)</at>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline, 200)]
    private static partial System.Text.RegularExpressions.Regex TextMention();

    [System.Text.RegularExpressions.GeneratedRegex("<br\\s*/?>|</p>\\s*<p[^>]*>|</div>\\s*<div[^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase, 200)]
    private static partial System.Text.RegularExpressions.Regex LineBreak();

    [System.Text.RegularExpressions.GeneratedRegex("<[^>]+>", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex Tag();

    public static string ToActivityText(string html)
    {
        // Keep mentions as <at>Name</at> (placeholders survive tag stripping), turn block/line breaks into newlines.
        var mentions = new List<string>();
        var text = HtmlMention().Replace(html, m =>
        {
            mentions.Add(WebUtility.HtmlDecode(Tag().Replace(m.Groups[1].Value, string.Empty)));
            return $"\u0001{mentions.Count - 1}\u0001";
        });
        text = WebUtility.HtmlDecode(Tag().Replace(LineBreak().Replace(text, "\n"), string.Empty));
        for (var i = 0; i < mentions.Count; i++)
        {
            text = text.Replace($"\u0001{i}\u0001", $"<at>{mentions[i]}</at>", StringComparison.Ordinal);
        }

        return text.Trim();
    }

    public static JsonObject ToMessageHtml(string text, JsonArray entities)
    {
        var mentionEntities = entities.OfType<JsonObject>()
            .Where(e => string.Equals(GraphJson.AsString(e["type"]), "mention", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var mentions = new JsonArray();
        var html = new StringBuilder();
        var last = 0;
        foreach (System.Text.RegularExpressions.Match match in TextMention().Matches(text))
        {
            html.Append(Escape(text[last..match.Index]));
            var name = match.Groups[1].Value;
            var entity = mentionEntities.FirstOrDefault(e => string.Equals(GraphJson.AsString(e["text"]), match.Value, StringComparison.OrdinalIgnoreCase))
                         ?? mentionEntities.FirstOrDefault(e => string.Equals(GraphJson.AsString(e["mentioned"]?["name"]), name, StringComparison.OrdinalIgnoreCase));
            var id = mentions.Count;
            html.Append(CultureInfoInvariant($"<at id=\"{id}\">")).Append(WebUtility.HtmlEncode(name)).Append("</at>");
            mentions.Add(new JsonObject { ["id"] = id, ["mentionText"] = name, ["mentioned"] = entity?["mentioned"]?.DeepClone() });
            last = match.Index + match.Length;
        }

        html.Append(Escape(text[last..]));
        return new JsonObject { ["html"] = html.ToString(), ["mentions"] = mentions };
    }

    private static string Escape(string text) => WebUtility.HtmlEncode(text).Replace("\r\n", "<br>", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal);

    private static string CultureInfoInvariant(FormattableString value) => FormattableString.Invariant(value);
}

/// <summary>OpenID metadata + JWKS of the Bot Framework channel (<c>login.botframework.com/v1/.well-known/...</c>).</summary>
public sealed class BotFrameworkOpenIdHandler(SimulationEngine engine, SigningKeys keys) : IProtocolHandler
{
    public const string Issuer = "https://api.botframework.com";

    public string Name => "botframework-openid";

    public int Priority => 50;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Service(request) is not null;
    }

    public ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var service = Service(request)!;
        var path = request.Uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        var root = $"https://{request.Uri.Authority}/v1/.well-known";
        GraphResult result = path switch
        {
            "/v1/.well-known/openidconfiguration" or "/v1/.well-known/openid-configuration" => GraphResult.Ok(new JsonObject
            {
                ["issuer"] = Issuer,
                ["authorization_endpoint"] = "https://invalid.botframework.com",
                ["jwks_uri"] = $"{root}/keys",
                ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
                ["token_endpoint_auth_methods_supported"] = new JsonArray("private_key_jwt"),
            }),
            "/v1/.well-known/keys" => GraphResult.Ok(Jwks(service)),
            _ => GraphResult.Error(HttpStatusCode.NotFound, "NotFound", $"No such endpoint: {request.Uri.AbsolutePath}"),
        };
        return new(result.WithHeader("Content-Type", "application/json; charset=utf-8"));
    }

    private JsonObject Jwks(ServiceDefinition service)
    {
        var jwks = keys.Jwks();
        foreach (var key in (jwks["keys"] as JsonArray ?? []).OfType<JsonObject>())
        {
            key.Remove("issuer");
            key["endorsements"] = service.Raw["endorsements"]?.DeepClone() ?? new JsonArray("msteams");
        }

        return jwks;
    }

    private ServiceDefinition? Service(SimRequest request) =>
        engine.Model.FindService(request.Uri) is { } service && service.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) ? service : null;
}

/// <summary>
/// Bot Connector REST API v3 (plus the Teams extensions under <c>v3/teams</c>) for services declared with
/// <c>protocol: botconnector</c>. The service URL is everything before <c>/v3/</c>, so any Teams form works
/// (<c>/teams/</c>, <c>/amer/</c>, <c>/amer/{tenantId}/</c>, ...). Each route maps to an operation name; the operation's
/// DSL program sees <c>bot</c> (<c>appId</c>, <c>tenantId</c>), <c>serviceUrl</c>, <c>conversationId</c>,
/// <c>activityId</c>, <c>memberId</c>, <c>teamId</c>, <c>activity</c> (request body) and <c>query</c>, and answers with
/// <c>respond</c>/<c>return</c>. Errors use the connector's <c>{ "error": { "code", "message" } }</c> shape.
/// </summary>
public sealed class BotConnectorProtocolHandler(SimulationEngine engine) : IProtocolHandler
{
    /// <summary>Operation names, as in the Bot Framework Connector API reference / Teams SDK.</summary>
    public static readonly IReadOnlySet<string> Operations = new HashSet<string>(StringComparer.Ordinal)
    {
        "getConversations", "createConversation", "sendToConversation", "sendConversationHistory", "replyToActivity",
        "updateActivity", "deleteActivity", "getActivityMembers", "getConversationMembers", "getConversationMember",
        "deleteConversationMember", "getConversationPagedMembers", "uploadAttachment", "fetchTeamDetails", "fetchChannelList",
    };

    public string Name => "botconnector";

    public int Priority => 50;

    public bool CanHandle(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Service(request) is not null;
    }

    public async ValueTask<GraphResult> HandleAsync(SimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var service = Service(request)!;
        var raw = request.Uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var v3 = Array.FindIndex(raw, s => s.Equals("v3", StringComparison.OrdinalIgnoreCase));
        if (v3 < 0)
        {
            return Error(HttpStatusCode.NotFound, "BadArgument", $"Unknown Bot Connector endpoint {request.Uri.AbsolutePath}.");
        }

        var serviceUrl = $"https://{request.Uri.Authority}/{string.Concat(raw[..v3].Select(s => s + "/"))}";
        var s = raw[(v3 + 1)..].Select(Uri.UnescapeDataString).ToArray();
        var route = Route(request.Method, s);
        if (route is not { } matched)
        {
            return Error(HttpStatusCode.NotFound, "BadArgument", $"The Bot Connector does not support {request.Method} {request.Uri.AbsolutePath}.");
        }

        // Only app-only Bot Framework tokens (aud = a service audience, e.g. https://api.botframework.com).
        if (string.IsNullOrWhiteSpace(request.Header("Authorization")) ||
            !engine.TryAuthenticate(request, service, out var caller, out _) || !caller.IsAppOnly || string.IsNullOrEmpty(caller.AppId))
        {
            return Error(HttpStatusCode.Unauthorized, "Unauthorized", "Authorization has been denied for this request.");
        }

        JsonNode? body = null;
        if (!string.IsNullOrWhiteSpace(request.Body))
        {
            try
            {
                body = JsonNode.Parse(request.Body);
            }
            catch (JsonException ex)
            {
                return Error(HttpStatusCode.BadRequest, "BadSyntax", $"Invalid JSON: {ex.Message}");
            }
        }

        if (OperationProgram(service, matched.Operation) is not { } program)
        {
            return Error(HttpStatusCode.NotImplemented, "NotImplemented", $"'{matched.Operation}' is not simulated.");
        }

        // Operations are business logic over Teams state, so their programs resolve paths against the Graph service
        // (query('/chats'), create(in='/chats/{id}/messages')) as the authenticated bot.
        var model = engine.Model;
        var graph = model.Services.GetValueOrDefault(GraphJson.AsString(model.Setting("defaultService")) ?? "graph") ?? service;
        var version = graph.Versions.FirstOrDefault();
        var operation = new OperationContext
        {
            Engine = engine,
            Service = graph,
            Method = request.Method,
            Uri = request.Uri,
            Body = body,
            Caller = caller,
            Version = version,
            ServiceRoot = engine.ServiceRootFor(graph, version),
            Cancellation = cancellationToken,
        };
        var scope = operation.CreateScope()
            .Set("bot", new JsonObject { ["appId"] = caller.AppId, ["tenantId"] = caller.TenantId, ["objectId"] = caller.ObjectId })
            .Set("serviceUrl", serviceUrl)
            .Set("operation", matched.Operation)
            .Set("conversationId", matched.ConversationId)
            .Set("activityId", matched.ActivityId)
            .Set("memberId", matched.MemberId)
            .Set("teamId", matched.TeamId)
            .Set("activity", body?.DeepClone())
            .Set("query", Query(request.Uri));
        var outcome = await engine.Programs.GetOrCompile(program, ProgramPath(service, matched.Operation))(
            new StepContext { Engine = engine, Operation = operation, Scope = scope }).ConfigureAwait(false);
        engine.Log?.Invoke($"botconnector {matched.Operation} [{caller.AppId}] {matched.ConversationId ?? matched.TeamId} -> {(int)(outcome.Halted?.StatusCode ?? HttpStatusCode.OK)}");
        return outcome.Halted switch
        {
            null => GraphResult.Json(HttpStatusCode.OK, null),
            { IsSuccess: true } ok => ok,
            { } failed => Error(failed.StatusCode,
                GraphJson.AsString(failed.Body?["error"]?["code"]) ?? "ServiceError",
                GraphJson.AsString(failed.Body?["error"]?["message"]) ?? failed.Text ?? $"HTTP {(int)failed.StatusCode}"),
        };
    }

    private sealed record Matched(string Operation, string? ConversationId = null, string? ActivityId = null, string? MemberId = null, string? TeamId = null);

    private static Matched? Route(string method, string[] s) => (method, s) switch
    {
        ("GET", ["conversations"]) => new("getConversations"),
        ("POST", ["conversations"]) => new("createConversation"),
        ("POST", ["conversations", var c, "activities"]) => new("sendToConversation", c),
        ("POST", ["conversations", var c, "activities", "history"]) => new("sendConversationHistory", c),
        ("POST", ["conversations", var c, "activities", var a]) => new("replyToActivity", c, a),
        // Teams SDK (experimental): post into the thread of a root activity.
        ("POST", ["conversations", var c, "replyChains", var a]) => new("replyToActivity", c, a),
        ("PUT", ["conversations", var c, "activities", var a]) => new("updateActivity", c, a),
        ("DELETE", ["conversations", var c, "activities", var a]) => new("deleteActivity", c, a),
        ("GET", ["conversations", var c, "activities", var a, "members"]) => new("getActivityMembers", c, a),
        ("GET", ["conversations", var c, "members"]) => new("getConversationMembers", c),
        ("GET", ["conversations", var c, "members", var m]) => new("getConversationMember", c, MemberId: m),
        ("DELETE", ["conversations", var c, "members", var m]) => new("deleteConversationMember", c, MemberId: m),
        ("GET", ["conversations", var c, "pagedmembers"]) => new("getConversationPagedMembers", c),
        ("POST", ["conversations", var c, "attachments"]) => new("uploadAttachment", c),
        ("GET", ["teams", var t]) => new("fetchTeamDetails", TeamId: t),
        ("GET", ["teams", var t, "conversations"]) => new("fetchChannelList", TeamId: t),
        _ => null,
    };

    private static JsonObject Query(Uri uri)
    {
        var query = new JsonObject();
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            query[name] = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }

        return query;
    }

    private static GraphResult Error(HttpStatusCode status, string code, string message) =>
        GraphResult.Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    private static JsonNode? OperationProgram(ServiceDefinition service, string operation) =>
        service.Raw["operations"]?[operation] is JsonObject { } op && op.ContainsKey("steps") ? op["steps"] : service.Raw["operations"]?[operation];

    private static string ProgramPath(ServiceDefinition service, string operation) => $"services.{service.Name}.operations.{operation}";

    private ServiceDefinition? Service(SimRequest request) =>
        engine.Model.FindService(request.Uri) is { } service && service.Protocol.Equals(Name, StringComparison.OrdinalIgnoreCase) ? service : null;

    /// <summary>Load-time checks: known operation names, every program compiles.</summary>
    internal static Validation<Unit> Validate(SimulationEngine engine) =>
        Validation.Combine(engine.Model.Services.Values
            .Where(s => s.Protocol.Equals("botconnector", StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => (s.Raw["operations"] as JsonObject ?? []).Select(op => Validation.Combine(
                Validation.Check(Operations.Contains(op.Key), $"{ProgramPath(s, op.Key)}", $"Unknown Bot Connector operation '{op.Key}'. Known: {string.Join(", ", Operations.Order(StringComparer.Ordinal))}."),
                engine.Programs.Compile(OperationProgram(s, op.Key), ProgramPath(s, op.Key)).Map(static _ => Unit.Value)))));
}
