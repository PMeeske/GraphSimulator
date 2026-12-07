using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Abstractions;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// Engine primitives the Graph packs build on: binary media, permission-restricted projections, ignorable query options,
/// operation children, stored derived types, Outlook time zones, JSON batching order/validation and 405s.
/// </summary>
public sealed class EnginePrimitivesTests
{
    private const string Root = "https://graph.microsoft.com/v1.0";
    private static readonly string Megan = TestHost.Token("u1", "User.Read.All", "User.ReadWrite.All", "Files.ReadWrite");
    private static readonly string Basic = TestHost.Token("u1", "User.ReadBasic.All");

    private const string Model = """
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: true
        permissions:
          users:
            read: { self: [User.Read, User.ReadBasic.All, User.Read.All], other: [User.ReadBasic.All, User.Read.All] }
            write: { self: [User.ReadWrite.All], other: [User.ReadWrite.All] }
            restrict:
              - permissions: [User.ReadBasic.All]
                only: [displayName, mail]
          files:
            read: { self: [Files.ReadWrite], other: [Files.ReadWrite] }
            write: { self: [Files.ReadWrite], other: [Files.ReadWrite] }
        types:
          user:
            principal: true
            odataType: '#microsoft.graph.user'
            properties:
              id: string readOnly
              displayName: string
              mail: string
              jobTitle: string
              shift: object
          file:
            odataType: '#microsoft.graph.attachment'
            open: true
            properties:
              owner: { type: object, computed: "item._owner" }
        services:
          graph:
            hosts: [graph.microsoft.com]
            versions: [v1.0]
            audiences: [https://graph.microsoft.com]
            resources:
              users:
                collection: user
                permissions: users
                guard:
                  - if: "header('ConsistencyLevel') ne 'eventual'"
                    then:
                      - ignoreQuery: count
                children:
                  # A service that implements $filter itself (BAP / Power Apps style): the guard hands it to the pack.
                  serverFiltered:
                    view:
                      type: file
                      source: files
                      where: "item.id ne null"
                    listWhere: "params.filter eq null or contains(params.filter, item.name)"
                    guard: "ignoreQuery(filter) | ignoreQuery(expand)"
                  manager:
                    function:
                      steps: "return(get(concat('/users/', item._managerId)))"
                    children:
                      $ref:
                        action:
                          method: PUT
                          access: write
                          steps: "update(entity=item, set=object('_managerId', body.managerId), hooks=false)"
                  files:
                    collection: file
                    permissions: files
                    children:
                      $value:
                        media: { property: contentBytes, contentTypeProperty: contentType, encoding: base64 }
        seed:
          - "create(in='/users', value=object('id', 'u1', 'displayName', 'Megan Bowen', 'mail', 'megan@contoso.com', 'jobTitle', 'Marketing Manager', 'shift', object('dateTime', '2026-12-08T10:00:00.0000000', 'timeZone', 'UTC')))"
          - "create(in='/users', value=object('id', 'u2', 'displayName', 'Adele Vance', 'mail', 'adele@contoso.com', 'jobTitle', 'Retail Manager'))"
          - "create(in='/users/u1/files', value=object('id', 'f1', 'name', 'logo.png', 'contentType', 'image/png', '_odataType', '#microsoft.graph.fileAttachment', '_owner', object('id', 'u1')), trusted=true)"
        """;

    private static ValueTask<SimulationEngine> CreateAsync() => TestHost.EngineAsync(Model);

    private static ValueTask<GraphResult> SendAsync(SimulationEngine engine, string method, string url, string token,
        IReadOnlyDictionary<string, string>? headers = null, byte[]? bytes = null, string? json = null)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = $"Bearer {token}" };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            all[name] = value;
        }

        if (json is not null)
        {
            all["Content-Type"] = "application/json";
        }

        var body = bytes is null ? json : Encoding.UTF8.GetString(bytes);
        return engine.HandleAsync(new SimRequest(method, new Uri(url)) { Headers = all, Body = body, BodyBytes = bytes }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BinaryMedia_RoundTripsExactBytes()
    {
        var engine = await CreateAsync();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0xFE, 0x80, 0xC3];
        var put = await SendAsync(engine, "PUT", $"{Root}/users/u1/files/f1/$value", Megan,
            new Dictionary<string, string> { ["Content-Type"] = "image/png" }, bytes: png);
        Assert.True(put.IsSuccess, put.SerializeBody());

        var get = await SendAsync(engine, "GET", $"{Root}/users/u1/files/f1/$value", Megan);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal("image/png", get.Headers["Content-Type"]);
        Assert.Equal(png, get.Bytes!.Value.ToArray());
    }

    [Fact]
    public async Task RestrictedPermission_ProjectsOnlyTheAllowedProperties()
    {
        var engine = await CreateAsync();
        var basic = (await SendAsync(engine, "GET", $"{Root}/users/u2", Basic)).Body!.AsObject();
        Assert.Equal(["@odata.context", "id", "displayName", "mail"], basic.Select(p => p.Key));

        var full = (await SendAsync(engine, "GET", $"{Root}/users/u2", Megan)).Body!.AsObject();
        Assert.Equal("Retail Manager", full["jobTitle"]!.GetValue<string>());

        var list = (await SendAsync(engine, "GET", $"{Root}/users", Basic)).Body!["value"]!.AsArray();
        Assert.All(list, u => Assert.Null(u!["jobTitle"]));
    }

    [Fact]
    public async Task IgnoreQuery_DropsCountUnlessTheGuardAllowsIt()
    {
        var engine = await CreateAsync();
        var ignored = (await SendAsync(engine, "GET", $"{Root}/users?$count=true", Megan)).Body!.AsObject();
        Assert.False(ignored.ContainsKey("@odata.count"));

        var counted = (await SendAsync(engine, "GET", $"{Root}/users?$count=true", Megan,
            new Dictionary<string, string> { ["ConsistencyLevel"] = "eventual" })).Body!.AsObject();
        Assert.Equal(2, counted["@odata.count"]!.GetValue<int>());
    }

    [Fact]
    public async Task OperationChildren_AreReachable_AndFunctionsGetTheirOwnContext()
    {
        var engine = await CreateAsync();
        var put = await SendAsync(engine, "PUT", $"{Root}/users/u1/manager/$ref", Megan, json: """{"managerId":"u2"}""");
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);

        var manager = (await SendAsync(engine, "GET", $"{Root}/users/u1/manager", Megan)).Body!.AsObject();
        Assert.Equal("u2", manager["id"]!.GetValue<string>());
        Assert.Equal($"{Root}/$metadata#users('u1')/manager/$entity", manager["@odata.context"]!.GetValue<string>());
    }

    [Fact]
    public async Task StoredDerivedType_IsEmittedFirst_EvenUnderSelect()
    {
        var engine = await CreateAsync();
        var item = (await SendAsync(engine, "GET", $"{Root}/users/u1/files?$select=name", Megan)).Body!["value"]![0]!.AsObject();
        Assert.Equal(["@odata.type", "id", "name"], item.Select(p => p.Key));
        Assert.Equal("#microsoft.graph.fileAttachment", item["@odata.type"]!.GetValue<string>());
    }

    [Fact]
    public async Task PreferOutlookTimeZone_ConvertsDateTimeTimeZoneValues()
    {
        var engine = await CreateAsync();
        var result = await SendAsync(engine, "GET", $"{Root}/users/u1", Megan,
            new Dictionary<string, string> { ["Prefer"] = "outlook.timezone=\"Pacific Standard Time\"" });
        var shift = result.Body!["shift"]!;
        Assert.Equal("2026-12-08T02:00:00.0000000", shift["dateTime"]!.GetValue<string>());
        Assert.Equal("Pacific Standard Time", shift["timeZone"]!.GetValue<string>());
        Assert.Equal("outlook.timezone=\"Pacific Standard Time\"", result.Headers["Preference-Applied"]);
    }

    [Fact]
    public async Task Batch_RunsDependenciesFirst_AndRejectsDuplicateIdsAndBodiesWithoutContentType()
    {
        var engine = await CreateAsync();
        var ordered = await SendAsync(engine, "POST", $"{Root}/$batch", Megan, json: """
            {"requests":[{"id":"b","dependsOn":["a"],"method":"GET","url":"/users/u1"},{"id":"a","method":"GET","url":"/users/nope"}]}
            """);
        var responses = ordered.Body!["responses"]!.AsArray();
        Assert.Equal(["a", "b"], responses.Select(r => r!["id"]!.GetValue<string>()));
        Assert.Equal(424, responses[1]!["status"]!.GetValue<int>());

        var duplicate = await SendAsync(engine, "POST", $"{Root}/$batch", Megan, json: """
            {"requests":[{"id":"1","method":"GET","url":"/users/u1"},{"id":"1","method":"GET","url":"/users/u2"}]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        var noContentType = await SendAsync(engine, "POST", $"{Root}/$batch", Megan, json: """
            {"requests":[{"id":"1","method":"PATCH","url":"/users/u1","body":{"jobTitle":"x"}}]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, noContentType.StatusCode);
    }

    [Fact]
    public async Task IgnoredFilterAndExpand_AreLeftToThePack()
    {
        var engine = await CreateAsync();
        var result = await SendAsync(engine, "GET", $"{Root}/users/u1/serverFiltered?$filter=environment eq 'logo.png'&$expand=properties.linkedEnvironmentMetadata", Megan);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("logo.png", result.Body!["value"]![0]!["name"]!.GetValue<string>());

        var other = await SendAsync(engine, "GET", $"{Root}/users/u1/serverFiltered?$filter=environment eq 'other'", Megan);
        Assert.Empty(other.Body!["value"]!.AsArray());
    }

    [Fact]
    public async Task ComputedPropertyReturningAStoredNode_IsCloned()
    {
        var engine = await CreateAsync();
        var first = await SendAsync(engine, "GET", $"{Root}/users/u1/files", Megan);
        var second = await SendAsync(engine, "GET", $"{Root}/users/u1/files", Megan);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("u1", first.Body!["value"]![0]!["owner"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task WriteOnACollection_Is405()
    {
        var engine = await CreateAsync();
        var result = await SendAsync(engine, "PATCH", $"{Root}/users", Megan, json: "{}");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, result.StatusCode);
        Assert.False(result.IsRouteNotImplemented);
    }
}
