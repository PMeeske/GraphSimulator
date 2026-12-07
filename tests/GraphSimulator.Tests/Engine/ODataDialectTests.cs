using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Auth;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// Protocol primitives the Dataverse / Power Platform packs rely on: OData key predicates (<c>bots(guid)</c>,
/// <c>users('id')</c>), namespace-qualified bound operations (<c>Microsoft.Dynamics.CRM.PvaPublish</c>), host-wildcard
/// token audiences (every Dataverse org is its own resource) and the in-memory <c>unzip</c> DSL function.
/// </summary>
public sealed class ODataDialectTests
{
    private const string Org = "https://org1.crm.dynamics.com/api/data/v9.2";
    private const string BotId = "0b1c2d3e-4f50-4a6b-8c7d-9e0f1a2b3c4d";

    private static string Token(string audience) => TestHost.TokenFor(audience, "u1", "user_impersonation");

    private const string Yaml = """
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: true
            enforcePermissions: false
        types:
          bot:
            open: true
            key: botid
            properties:
              botid: string
              name: string
              publishedon: string readOnly
          role:
            open: true
            key: id
          monitor:
            open: true
            key: id
        services:
          dataverse:
            hosts: ['*.crm.dynamics.com']
            basePath: api/data
            versions: [v9.2]
            audiences: ['https://*.crm.dynamics.com']
            namespaces: [Microsoft.Dynamics.CRM]
            partitionByHost: true
            resources:
              bots:
                collection: bot
                keys: [botid]
                children:
                  PvaPublish:
                    action:
                      status: 204
                      steps: "update(entity=item, set=object('publishedon', '2026-12-04T09:00:00Z'))"
              roles:
                collection: role
                keys: [id, _templateKey]
                hooks:
                  beforeCreate: "set(_templateKey=concat('roleTemplateId=', item.roleTemplateId))"
              monitors:
                collection: monitor
                keys: [id]
                guard:
                  - "respond(status=202, body=object('status', 'completed', 'resourceId', item.resourceId))"
              pack:
                action:
                  status: 200
                  steps:
                    - "let(xml=lines('<a>', array(concat('  <b name=\"', xmlencode(body.name), '\" />'), null, '  <c />'), null, '</a>'))"
                    - "let(packed=zip(array(object('name', 'a.xml', 'text', xml), object('name', 'bom.xml', 'text', '<x />', 'bom', true), object('name', 'icon.png', 'base64', body.icon))))"
                    - "let(entries=unzip(packed))"
                    - "return(object('zip', packed, 'xml', xml, 'names', select(entries, 'name'), 'bom', first(filterby(entries, 'name', 'bom.xml')).text, 'icon', first(filterby(entries, 'name', 'icon.png')).base64, 'textBase64', first(filterby(entries, 'name', 'a.xml')).base64, 'decoded', xmldecode(xmlencode(body.name))))"
              files:
                action:
                  status: 200
                  steps:
                    - "let(entries=unzip(body.zip))"
                    - validate: "entries ne null"
                      status: 400
                      code: "0x80048d19"
                      message: "The import file is not a valid solution archive."
                    - "return(object('names', select(entries, 'name'), 'text', first(filter(entries, 'x.name eq ''a/b.txt''')).text))"
        """;

    [Fact]
    public async Task Key_predicate_addresses_the_entity_like_a_path_segment()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var token = Token("https://org1.crm.dynamics.com");
        var created = await engine.SendAsync("POST", $"{Org}/bots", token, new JsonObject { ["botid"] = BotId, ["name"] = "Echo" });
        Assert.True(created.StatusCode is HttpStatusCode.Created or HttpStatusCode.NoContent, created.ToString());

        var byPredicate = await engine.SendAsync("GET", $"{Org}/bots({BotId})", token);
        Assert.Equal(HttpStatusCode.OK, byPredicate.StatusCode);
        Assert.Equal("Echo", byPredicate.Body?["name"]?.GetValue<string>());

        var quoted = await engine.SendAsync("GET", $"{Org}/bots('{BotId}')", token);
        Assert.Equal(HttpStatusCode.OK, quoted.StatusCode);
    }

    [Fact]
    public async Task Namespace_qualified_bound_action_runs_the_bare_operation()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var token = Token("https://org1.crm.dynamics.com");
        await engine.SendAsync("POST", $"{Org}/bots", token, new JsonObject { ["botid"] = BotId, ["name"] = "Echo" });

        var published = await engine.SendAsync("POST", $"{Org}/bots({BotId})/Microsoft.Dynamics.CRM.PvaPublish", token, new JsonObject());
        Assert.Equal(HttpStatusCode.NoContent, published.StatusCode);
        var bot = await engine.SendAsync("GET", $"{Org}/bots({BotId})?$select=publishedon", token);
        Assert.Equal("2026-12-04T09:00:00Z", bot.Body?["publishedon"]?.GetValue<string>());
    }

    [Fact]
    public async Task Wildcard_audience_accepts_any_org_and_rejects_other_resources()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var ok = await engine.SendAsync("GET", $"{Org}/bots", Token("https://org1.crm.dynamics.com"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var graph = await engine.SendAsync("GET", $"{Org}/bots", Token("https://graph.microsoft.com"));
        Assert.Equal(HttpStatusCode.Unauthorized, graph.StatusCode);
        var lookalike = await engine.SendAsync("GET", $"{Org}/bots", Token("https://crm.dynamics.com.evil.example"));
        Assert.Equal(HttpStatusCode.Unauthorized, lookalike.StatusCode);
    }

    [Theory]
    [InlineData("https://*.crm.dynamics.com", "https://org1.crm.dynamics.com", true)]
    [InlineData("https://*.crm.dynamics.com", "https://org1.crm.dynamics.com/", true)]
    [InlineData("https://*.crm.dynamics.com", "https://a.b.crm.dynamics.com", true)]
    [InlineData("https://*.crm.dynamics.com", "https://crm.dynamics.com", false)]
    [InlineData("https://*.crm.dynamics.com", "https://org1.crm.dynamics.com.evil.example", false)]
    [InlineData("https://*.crm.dynamics.com", "https://evil.example/x.crm.dynamics.com", false)]
    [InlineData("https://*.crm.dynamics.com", "http://org1.crm.dynamics.com", false)]
    [InlineData("https://graph.microsoft.com", "https://graph.microsoft.com/", true)]
    public void Audience_patterns(string pattern, string audience, bool expected) =>
        Assert.Equal(expected, ClaimsTokenValidator.AudienceMatches(pattern, audience));

    [Fact]
    public async Task Unzip_reads_entries_in_memory()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("a/b.txt").Open(), new UTF8Encoding(true)))
            {
                writer.Write("hello");
            }

            zip.CreateEntry("c.xml").Open().Dispose();
        }

        var result = await engine.SendAsync("POST", $"{Org}/files", Token("https://org1.crm.dynamics.com"),
            new JsonObject { ["zip"] = Convert.ToBase64String(buffer.ToArray()) });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("hello", result.Body?["text"]?.GetValue<string>()); // BOM stripped
        Assert.Equal(["a/b.txt", "c.xml"], result.Body?["names"]?.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Zip_writes_what_unzip_reads_and_is_repeatable()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var token = Token("https://org1.crm.dynamics.com");
        byte[] icon = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0xFE, 0x00, 0x80];
        var body = new JsonObject { ["name"] = "Tom & \"Jerry\" <1>", ["icon"] = Convert.ToBase64String(icon) };

        var result = await engine.SendAsync("POST", $"{Org}/pack", token, body.DeepClone());
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        // lines(): arrays are opened, null is left out, one line feed between lines; xmlencode escapes & < > ".
        Assert.Equal("<a>\n  <b name=\"Tom &amp; &quot;Jerry&quot; &lt;1&gt;\" />\n  <c />\n</a>", result.Body?["xml"]?.GetValue<string>());
        Assert.Equal("Tom & \"Jerry\" <1>", result.Body?["decoded"]?.GetValue<string>());
        Assert.Equal(["a.xml", "bom.xml", "icon.png"], result.Body?["names"]?.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("<x />", result.Body?["bom"]?.GetValue<string>());
        // A part that is not text keeps its bytes; a text part carries no base64.
        Assert.Equal(icon, Convert.FromBase64String(result.Body!["icon"]!.GetValue<string>()));
        Assert.Null(result.Body["textBase64"]);

        using var archive = new ZipArchive(new MemoryStream(Convert.FromBase64String(result.Body["zip"]!.GetValue<string>())));
        using var bom = new MemoryStream();
        await archive.GetEntry("bom.xml")!.Open().CopyToAsync(bom, TestContext.Current.CancellationToken);
        Assert.Equal([0xEF, 0xBB, 0xBF, (byte)'<', (byte)'x', (byte)' ', (byte)'/', (byte)'>'], bom.ToArray());

        // The archive depends on its entries only, not on the clock.
        var again = await engine.SendAsync("POST", $"{Org}/pack", token, body.DeepClone());
        Assert.Equal(result.Body["zip"]!.GetValue<string>(), again.Body?["zip"]?.GetValue<string>());
    }

    [Fact]
    public async Task Named_alternate_key_addresses_the_entity()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var token = Token("https://org1.crm.dynamics.com");
        const string template = "11648597-926c-4cf3-9c36-bcebb0ba8dcc";
        var created = await engine.SendAsync("POST", $"{Org}/roles", token,
            new JsonObject { ["id"] = "r1", ["roleTemplateId"] = template });
        Assert.True(created.IsSuccess, created.ToString());

        // /roles(roleTemplateId='…') is the documented segment form /roles/roleTemplateId=…: the entity, not a collection.
        var byKey = await engine.SendAsync("GET", $"{Org}/roles(roleTemplateId='{template}')", token);
        Assert.Equal(HttpStatusCode.OK, byKey.StatusCode);
        Assert.Equal("r1", byKey.Body?["id"]?.GetValue<string>());
        Assert.Null(byKey.Body?["value"]);

        var bySegment = await engine.SendAsync("GET", $"{Org}/roles/roleTemplateId={template}", token);
        Assert.Equal("r1", bySegment.Body?["id"]?.GetValue<string>());

        var unknown = await engine.SendAsync("GET", $"{Org}/roles(roleTemplateId='00000000-0000-0000-0000-000000000000')", token);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Guard_that_responds_answers_in_place_of_the_handler()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var token = Token("https://org1.crm.dynamics.com");
        var created = await engine.SendAsync("POST", $"{Org}/monitors", token, new JsonObject { ["id"] = "m1", ["resourceId"] = "item-7" });
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode); // the guard answered, not the create handler (201)
        Assert.Equal("completed", created.Body?["status"]?.GetValue<string>());

        var read = await engine.SendAsync("GET", $"{Org}/monitors/m1", token);
        Assert.Equal(HttpStatusCode.Accepted, read.StatusCode);
        Assert.Null(read.Body?["resourceId"]); // …so the POST stored nothing
    }

    [Fact]
    public async Task Anonymous_service_takes_no_token_while_the_others_still_ask_for_one()
    {
        const string yaml = """
            tenant:
              id: 11111111-1111-1111-1111-111111111111
            settings:
              auth:
                requireToken: true
                enforcePermissions: false
            types:
              note:
                open: true
                key: id
            services:
              closed:
                hosts: [closed.example]
                audiences: ['https://closed.example']
                resources:
                  notes:
                    collection: note
                    keys: [id]
              open:
                hosts: [open.example]
                anonymous: true
                annotations: false
                resources:
                  notes:
                    collection: note
                    keys: [id]
                  whoami:
                    function:
                      steps: "return(object('system', caller.isSystem, 'oid', caller.oid))"
            """;
        var engine = await TestHost.EngineAsync(yaml);

        var refused = await engine.SendAsync("GET", "https://closed.example/notes", token: null!);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        var served = await engine.SendAsync("GET", "https://open.example/notes", token: null!);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);

        // A token sent along is ignored — even one that would not validate for any service.
        var withToken = await engine.SendAsync("GET", "https://open.example/whoami", "not-a-token");
        Assert.Equal(HttpStatusCode.OK, withToken.StatusCode);
        Assert.True(withToken.Body?["system"]?.GetValue<bool>());
        Assert.Null(withToken.Body?["oid"]);
    }

    [Fact]
    public async Task Unknown_segment_takes_the_service_answer_and_stays_marked_not_simulated()
    {
        const string yaml = """
            tenant:
              id: 11111111-1111-1111-1111-111111111111
            settings:
              auth:
                requireToken: true
                enforcePermissions: false
            types:
              note:
                open: true
                key: id
            services:
              worded:
                hosts: [worded.example]
                audiences: ['https://worded.example']
                unknownSegment: { status: 400, code: BadRequest, message: "Resource not found for the segment '{segment}'." }
                resources:
                  notes:
                    collection: note
                    keys: [id]
              plain:
                hosts: [plain.example]
                audiences: ['https://plain.example']
                resources:
                  notes:
                    collection: note
                    keys: [id]
            """;
        var engine = await TestHost.EngineAsync(yaml);

        var worded = await engine.SendAsync("GET", "https://worded.example/noSuchThing", TestHost.TokenFor("https://worded.example", "u1"));
        Assert.Equal(HttpStatusCode.BadRequest, worded.StatusCode);
        Assert.Equal("BadRequest", worded.Body?["error"]?["code"]?.GetValue<string>());
        Assert.Equal("Resource not found for the segment 'noSuchThing'.", worded.Body?["error"]?["message"]?.GetValue<string>());
        // The answer is the service's; the marker a host uses to report a simulation gap is still set.
        Assert.True(worded.IsRouteNotImplemented);
        Assert.Equal("noSuchThing", worded.UnknownSegment);

        var plain = await engine.SendAsync("GET", "https://plain.example/noSuchThing", TestHost.TokenFor("https://plain.example", "u1"));
        Assert.Equal(HttpStatusCode.NotFound, plain.StatusCode);
        Assert.Equal("RouteNotImplemented", plain.Body?["error"]?["code"]?.GetValue<string>());
        Assert.True(plain.IsRouteNotImplemented);

        // A route the model has is not marked, whatever it answers.
        var known = await engine.SendAsync("GET", "https://worded.example/notes/missing", TestHost.TokenFor("https://worded.example", "u1"));
        Assert.Equal(HttpStatusCode.NotFound, known.StatusCode);
        Assert.False(known.IsRouteNotImplemented);
    }

    [Fact]
    public async Task Request_without_a_token_gets_the_service_challenge_unless_the_service_or_the_resource_takes_none()
    {
        const string yaml = """
            tenant:
              id: 11111111-1111-1111-1111-111111111111
            settings:
              auth:
                requireToken: true
                defaultUser: u1
                enforcePermissions: false
            types:
              note:
                open: true
                key: id
            services:
              strict:
                hosts: [strict.example]
                audiences: ['https://strict.example']
                missingToken:
                  code: AuthenticationFailed
                  message: "The 'Authorization' header is missing."
                  challenge: 'Bearer authorization_uri="https://login.example/"'
                resources:
                  notes:
                    collection: note
                    keys: [id]
                  uploads:
                    anonymous: true
                    function:
                      steps: "return(object('oid', caller.oid, 'system', caller.isSystem))"
              selfanswering:
                hosts: [self.example]
                audiences: ['https://self.example']
                requireToken: false
                resources:
                  whoami:
                    function:
                      steps: "return(object('oid', caller.oid, 'header', header('Authorization')))"
            """;
        var engine = await TestHost.EngineAsync(yaml);
        var token = TestHost.TokenFor("https://strict.example", "u7");

        // No token: the service's own 401 with its challenge, on a resource, on the service root and on $batch.
        foreach (var (method, url) in new[] { ("GET", "https://strict.example/notes"), ("GET", "https://strict.example/"), ("GET", "https://strict.example/noSuchThing"), ("POST", "https://strict.example/$batch") })
        {
            var refused = await engine.SendAsync(method, url, token: null!, method == "POST" ? new JsonObject { ["requests"] = new JsonArray() } : null);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("AuthenticationFailed", refused.Body?["error"]?["code"]?.GetValue<string>());
            Assert.Equal("Bearer authorization_uri=\"https://login.example/\"", refused.Headers["WWW-Authenticate"]);
        }

        // A token that does not validate gets the same challenge.
        var invalid = await engine.SendAsync("GET", "https://strict.example/notes", "not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.True(invalid.Headers.ContainsKey("WWW-Authenticate"));

        // `anonymous: true` on a resource: a pre-authenticated URL is served without a token, as nobody in particular...
        var preAuthenticated = await engine.SendAsync("GET", "https://strict.example/uploads", token: null!);
        Assert.Equal(HttpStatusCode.OK, preAuthenticated.StatusCode);
        Assert.Null(preAuthenticated.Body?["oid"]);
        // ...and a token sent along is still authenticated.
        var withToken = await engine.SendAsync("GET", "https://strict.example/uploads", token);
        Assert.Equal("u7", withToken.Body?["oid"]?.GetValue<string>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await engine.SendAsync("GET", "https://strict.example/uploads", "not-a-token")).StatusCode);

        // `requireToken: false` on a service: the request reaches the pack, which answers it itself.
        var selfAnswered = await engine.SendAsync("GET", "https://self.example/whoami", token: null!);
        Assert.Equal(HttpStatusCode.OK, selfAnswered.StatusCode);
        Assert.Null(selfAnswered.Body?["header"]);
    }

    [Fact]
    public async Task Unzip_rejects_non_zip_input()
    {
        var engine = await TestHost.EngineAsync(Yaml);
        var result = await engine.SendAsync("POST", $"{Org}/files", Token("https://org1.crm.dynamics.com"),
            new JsonObject { ["zip"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("not a zip")) });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("0x80048d19", result.Body?["error"]?["code"]?.GetValue<string>());
    }
}
