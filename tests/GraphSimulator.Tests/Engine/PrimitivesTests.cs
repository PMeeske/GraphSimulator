using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Model;
using Microsoft.Extensions.Time.Testing;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// Engine primitives behind the Teams fidelity work: <c>$expand</c> (child collections and <c>navigation:</c>),
/// <c>listWhere</c> row visibility, guards seeing the addressed entities via <c>route</c>, <c>annotate</c> types,
/// Graph directory <c>$search</c> syntax and millisecond <c>now('ms')</c>.
/// </summary>
public sealed class PrimitivesTests
{
    private const string Root = "https://graph.microsoft.com/v1.0";
    private static readonly string Megan = TestHost.Token("u1", "User.Read", "Chat.ReadWrite");
    private static readonly string Adele = TestHost.Token("u2", "User.Read", "Chat.ReadWrite");

    private const string Yaml = """
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: true
        permissions:
          users:
            read: { self: [User.Read], other: [User.Read], app: [User.Read.All] }
          chats:
            read: { self: [Chat.ReadWrite], other: [Chat.ReadWrite], app: [Chat.Read.All] }
            write: { self: [Chat.ReadWrite], other: [Chat.ReadWrite], app: [Chat.ReadWrite.All] }
        types:
          user:
            principal: true
            odataType: '#microsoft.graph.user'
            properties:
              id: string readOnly
              displayName: string
              mail: string
          chat:
            odataType: '#microsoft.graph.chat'
            open: true
            navigation:
              lastMessagePreview: "item._last"
          member:
            odataType: '#microsoft.graph.aadUserConversationMember'
            annotate: true
            open: true
          message:
            odataType: '#microsoft.graph.chatMessage'
            open: true
            defaults:
              createdDateTime: "${now('ms')}"
        programs:
          membersOnly:
            - validate: "route.chats eq null or contains(route.chats._memberIds, caller.oid)"
              status: 403
              code: Forbidden
              message: "Forbidden: the caller is not a member of this chat."
        services:
          graph:
            hosts: [graph.microsoft.com]
            versions: [v1.0]
            audiences: [https://graph.microsoft.com]
            resources:
              users:
                collection: user
                permissions: users
              chats:
                collection: chat
                permissions: chats
                guard: "run(membersOnly)"
                listWhere: "contains(item._memberIds, caller.oid)"
                children:
                  members:
                    collection: member
                  messages:
                    collection: message
                    orderBy: createdDateTime
        seed:
          - "create(in='/users', value=object('id', 'u1', 'displayName', 'Megan Bowen', 'mail', 'megan@contoso.com'))"
          - "create(in='/users', value=object('id', 'u2', 'displayName', 'Adele Vance', 'mail', 'adele@contoso.com'))"
          - "create(in='/chats', value=object('id', 'c1', 'topic', 'Launch', '_memberIds', array('u1', 'u2'), '_last', object('id', 'm1')))"
          - "create(in='/chats', value=object('id', 'c2', 'topic', 'Private', '_memberIds', array('u2')))"
          - "create(in='/chats/c1/members', value=object('id', 'mm1', 'userId', 'u1'))"
          - "create(in='/chats/c1/messages', value=object('id', 'm1', 'body', object('content', 'hi')))"
        """;

    private static ValueTask<SimulationEngine> CreateAsync() => TestHost.EngineAsync(Yaml);

    private static async Task<JsonObject> OkAsync(SimulationEngine engine, string url, string token)
    {
        var result = await engine.SendAsync("GET", url, token);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        return Assert.IsType<JsonObject>(result.Body);
    }

    private static string[] Ids(JsonObject body, string property = "id") =>
        [.. body["value"]!.AsArray().Select(v => v![property]!.GetValue<string>())];

    [Fact]
    public async Task Expand_InlinesChildCollectionsAndNavigation_OnEntityAndCollection()
    {
        var engine = await CreateAsync();

        var chat = await OkAsync(engine, $"{Root}/chats/c1?$expand=members($select=userId),messages,lastMessagePreview", Megan);
        Assert.Equal("u1", chat["members"]![0]!["userId"]!.GetValue<string>());
        Assert.Equal("hi", chat["messages"]![0]!["body"]!["content"]!.GetValue<string>());
        Assert.Equal("m1", chat["lastMessagePreview"]!["id"]!.GetValue<string>());
        Assert.False(chat.ContainsKey("_last"));

        var list = await OkAsync(engine, $"{Root}/chats?$expand=members&$select=id,topic", Megan);
        Assert.Single(list["value"]![0]!["members"]!.AsArray());
    }

    [Fact]
    public async Task Expand_ResolvesTheSameWay_WhenTheRequestPathHasEmptySegments()
    {
        // A client that joins "https://host/" and "/v1.0/..." sends "//v1.0/...". Routing ignores the empty segment,
        // so $expand has to find the same resource (Dataverse serves "//api/data/v9.2/..." this way).
        var engine = await CreateAsync();
        const string doubled = "https://graph.microsoft.com//v1.0";

        var chat = await OkAsync(engine, $"{doubled}/chats/c1?$expand=members($select=userId),messages,lastMessagePreview", Megan);
        Assert.Equal("u1", chat["members"]![0]!["userId"]!.GetValue<string>());
        Assert.Equal("hi", chat["messages"]![0]!["body"]!["content"]!.GetValue<string>());
        Assert.Equal("m1", chat["lastMessagePreview"]!["id"]!.GetValue<string>());

        var list = await OkAsync(engine, $"{doubled}/chats?$expand=members&$select=id,topic", Megan);
        Assert.Single(list["value"]![0]!["members"]!.AsArray());
    }

    [Fact]
    public async Task Expand_UnknownNavigation_Returns400()
    {
        var engine = await CreateAsync();
        var result = await engine.SendAsync("GET", $"{Root}/chats/c1?$expand=nope", Megan);

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Contains("nope", result.Body!["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListWhere_ShowsOnlyTheCallersRows()
    {
        var engine = await CreateAsync();

        Assert.Equal(["c1"], Ids(await OkAsync(engine, $"{Root}/chats", Megan)));
        Assert.Equal(["c1", "c2"], Ids(await OkAsync(engine, $"{Root}/chats", Adele)).Order());
    }

    [Fact]
    public async Task Guard_SeesTheAddressedEntityViaRoute_OnEntityAndChildPaths()
    {
        var engine = await CreateAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await engine.SendAsync("GET", $"{Root}/chats/c2", Megan)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engine.SendAsync("GET", $"{Root}/chats/c2/messages", Megan)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engine.SendAsync("POST", $"{Root}/chats/c2/messages", Megan, new JsonObject { ["body"] = new JsonObject { ["content"] = "x" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await engine.SendAsync("GET", $"{Root}/chats/c1/messages", Megan)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await engine.SendAsync("GET", $"{Root}/chats/c2/messages", Adele)).StatusCode);
    }

    [Fact]
    public async Task Annotate_PutsODataTypeFirstOnEveryItem()
    {
        var engine = await CreateAsync();
        var members = await OkAsync(engine, $"{Root}/chats/c1/members", Megan);

        var first = members["value"]![0]!.AsObject();
        Assert.Equal("@odata.type", first.First().Key);
        Assert.Equal("#microsoft.graph.aadUserConversationMember", first["@odata.type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("\"displayName:van\"", "u2")]
    [InlineData("\"displayName:Ad\"", "u2")]
    [InlineData("\"displayName:meg\"%20OR%20\"mail:adele\"", "u1,u2")]
    [InlineData("\"displayName:meg\"%20AND%20\"mail:adele\"", "")]
    [InlineData("\"displayName:ele\"", "")]
    [InlineData("\"bowen\"", "u1")]
    public async Task Search_DirectorySyntax_PrefixMatchesWordsOfTheProperty(string search, string expected)
    {
        var engine = await CreateAsync();
        var users = await OkAsync(engine, $"{Root}/users?$search={search}", Megan);

        Assert.Equal(expected, string.Join(',', Ids(users).Order()));
    }

    [Fact]
    public async Task NowMs_StampsMillisecondsFromTheEngineClock()
    {
        var clock = new FakeTimeProvider(TestHost.Now.AddMilliseconds(123));
        var engine = await new SimulationEngine(SimulationModel.FromYaml(Yaml), clock).InitializeAsync(TestContext.Current.CancellationToken);

        var created = await engine.SendAsync("POST", $"{Root}/chats/c1/messages", Megan, new JsonObject { ["body"] = new JsonObject { ["content"] = "later" } });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("2026-12-04T09:00:00.123Z", created.Body!["createdDateTime"]!.GetValue<string>());
    }
}
