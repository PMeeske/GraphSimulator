using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// End-to-end through the real pipeline (auth → AST parse → visitors → DSL programs → OData writer).
/// Business logic runs in both DSL syntaxes; every scenario must behave identically.
/// </summary>
public sealed class ODataEndToEndTests
{
    private const string Root = "https://graph.microsoft.com/v1.0";
    private static readonly string Megan = TestHost.Token("u1", "User.Read", "Mail.ReadWrite", "Mail.Send");
    private static readonly string AdeleReader = TestHost.Token("u2", "User.Read", "Mail.Read");

    public static TheoryData<string> Syntaxes => ["list", "pipe"];

    private static ValueTask<SimulationEngine> CreateAsync(string syntax) =>
        TestHost.EngineAsync(MailModel.Yaml(syntax == "list" ? MailModel.SendMailAsList : MailModel.SendMailAsPipe));

    [Fact]
    public async Task GetMe_ResolvesAliasFromTokenOid_AndProjectsSelect()
    {
        var engine = await CreateAsync("pipe");
        var result = await engine.SendAsync("GET", $"{Root}/me?$select=displayName", Megan);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var body = Assert.IsType<JsonObject>(result.Body);
        Assert.Equal($"{Root}/$metadata#users(displayName)/$entity", body["@odata.context"]!.GetValue<string>());
        Assert.Equal("Megan Bowen", body["displayName"]!.GetValue<string>());
        Assert.Equal(new[] { "@odata.context", "id", "displayName" }, body.Select(p => p.Key));
    }

    [Fact]
    public async Task MissingScope_Returns403_WithRequiredPermissions()
    {
        var engine = await CreateAsync("pipe");
        var result = await engine.SendAsync("GET", $"{Root}/me/messages", TestHost.Token("u1", "User.Read"));

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        var inner = result.Body!["error"]!["innerError"]!;
        Assert.Contains("Mail.Read", inner["requiredAnyOf"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("self", inner["principal"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnknownRoute_WithoutAServiceAnswer_Returns404RouteNotImplemented()
    {
        var engine = await CreateAsync("pipe");
        var result = await engine.SendAsync("GET", $"{Root}/me/notARealSegment", Megan);

        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.True(result.IsRouteNotImplemented);
        Assert.Equal("RouteNotImplemented", result.Body!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task MissingToken_Returns401()
    {
        var engine = await CreateAsync("pipe");
        var result = await engine.HandleAsync(Core.Abstractions.SimRequest.Create("GET", $"{Root}/me"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
    }

    [Fact]
    public async Task DraftLifecycle_CreatePatchDelete_WithDslHooks()
    {
        var engine = await CreateAsync("pipe");

        // Type hook (pipe): subject is required.
        var rejected = await engine.SendAsync("POST", $"{Root}/me/messages", Megan, new JsonObject { ["importance"] = "high" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("ErrorInvalidRequest", rejected.Body!["error"]!["code"]!.GetValue<string>());

        // Type validation: enum.
        var badEnum = await engine.SendAsync("POST", $"{Root}/me/messages", Megan, new JsonObject { ["subject"] = "x", ["importance"] = "urgent" });
        Assert.Equal(HttpStatusCode.BadRequest, badEnum.StatusCode);

        // Resource hook (pipe + postfix member access on lookup(...)): drafts land in the drafts folder.
        var created = await engine.SendAsync("POST", $"{Root}/me/messages", Megan, new JsonObject { ["subject"] = "Quarterly numbers" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = created.Body!["id"]!.GetValue<string>();
        Assert.Equal("u1-drafts", created.Body!["parentFolderId"]!.GetValue<string>());
        Assert.True(created.Body!["isDraft"]!.GetValue<bool>());
        Assert.Equal("2026-12-04T09:00:00Z", created.Body!["createdDateTime"]!.GetValue<string>());
        Assert.EndsWith($"/me/messages/{Uri.EscapeDataString(id)}", created.Headers["Location"], StringComparison.Ordinal);

        var drafts = await engine.SendAsync("GET", $"{Root}/me/mailFolders/drafts/messages?$select=subject", Megan);
        Assert.Equal("Quarterly numbers", Assert.Single(drafts.Body!["value"]!.AsArray())!["subject"]!.GetValue<string>());

        var patched = await engine.SendAsync("PATCH", $"{Root}/me/messages/{id}", Megan, new JsonObject { ["isRead"] = true });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.True(patched.Body!["isRead"]!.GetValue<bool>());

        var readOnly = await engine.SendAsync("PATCH", $"{Root}/me/messages/{id}", Megan, new JsonObject { ["isDraft"] = false });
        Assert.Equal(HttpStatusCode.BadRequest, readOnly.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await engine.SendAsync("DELETE", $"{Root}/me/messages/{id}", Megan)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await engine.SendAsync("GET", $"{Root}/me/messages/{id}", Megan)).StatusCode);
    }

    [Theory]
    [MemberData(nameof(Syntaxes))]
    public async Task SendMail_DeliversAcrossUsers_IdenticallyInBothSyntaxes(string syntax)
    {
        var engine = await CreateAsync(syntax);
        var request = JsonNode.Parse("""
            {
              "message": {
                "subject": "Lunch?",
                "body": { "contentType": "Text", "content": "12:30 at the usual place" },
                "toRecipients": [ { "emailAddress": { "address": "adele@contoso.com" } },
                                  { "emailAddress": { "address": "nobody@fabrikam.com" } } ]
              }
            }
            """);

        var sent = await engine.SendAsync("POST", $"{Root}/me/sendMail", Megan, request);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        var sentItems = (await engine.SendAsync("GET", $"{Root}/me/mailFolders/sentitems/messages", Megan)).Body!["value"]!.AsArray();
        var copy = Assert.Single(sentItems)!;
        Assert.False(copy["isDraft"]!.GetValue<bool>());
        Assert.Equal("u1-sentitems", copy["parentFolderId"]!.GetValue<string>());

        // Delivered to the second user's inbox, read with *her* token (unknown external recipient skipped by `when`).
        var inbox = await engine.SendAsync("GET", $"{Root}/me/mailFolders/inbox/messages?$filter=subject eq 'Lunch?'", AdeleReader);
        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
        var delivered = Assert.Single(inbox.Body!["value"]!.AsArray())!;
        Assert.Equal("megan@contoso.com", delivered["from"]!["emailAddress"]!["address"]!.GetValue<string>());

        // Business-rule failure halts the program before any write.
        var invalid = await engine.SendAsync("POST", $"{Root}/me/sendMail", Megan, new JsonObject());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("message is required", invalid.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Single((await engine.SendAsync("GET", $"{Root}/me/mailFolders/sentitems/messages", Megan)).Body!["value"]!.AsArray());

        // Mail.Send is enforced on the action.
        var noSend = await engine.SendAsync("POST", $"{Root}/me/sendMail", TestHost.Token("u1", "Mail.ReadWrite"), request);
        Assert.Equal(HttpStatusCode.Forbidden, noSend.StatusCode);
    }

    [Fact]
    public async Task Count_And_Batch()
    {
        var engine = await CreateAsync("pipe");
        await engine.SendAsync("POST", $"{Root}/me/messages", Megan, new JsonObject { ["subject"] = "one" });
        await engine.SendAsync("POST", $"{Root}/me/messages", Megan, new JsonObject { ["subject"] = "two" });

        var count = await engine.SendAsync("GET", $"{Root}/me/messages/$count", Megan);
        Assert.Equal("2", count.Text);

        var batch = (await engine.SendAsync("POST", $"{Root}/$batch", Megan, JsonNode.Parse("""
            { "requests": [
                { "id": "1", "method": "GET", "url": "/me?$select=mail" },
                { "id": "2", "method": "GET", "url": "/me/nope", "dependsOn": ["1"] },
                { "id": "3", "method": "GET", "url": "/me/messages", "dependsOn": ["2"] } ] }
            """)));

        Assert.Equal(HttpStatusCode.OK, batch.StatusCode);
        var statuses = batch.Body!["responses"]!.AsArray().Select(r => r!["status"]!.GetValue<int>()).ToList();
        Assert.Equal(new[] { 200, 404, 424 }, statuses);
    }
}
