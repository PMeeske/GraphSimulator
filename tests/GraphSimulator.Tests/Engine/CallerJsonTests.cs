using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Auth;

namespace GraphSimulator.Tests.Engine;

/// <summary>The DSL `caller` object: token claims the packs may base decisions on.</summary>
public sealed class CallerJsonTests
{
    [Fact]
    public void Wids_of_a_user_token_are_exposed_as_strings()
    {
        var caller = JwtClaimsReader.FromClaims(new JsonObject
        {
            ["oid"] = "u1",
            ["scp"] = "User.Read",
            ["wids"] = new JsonArray("11648597-926c-4cf3-9c36-bcebb0ba8dcc", 42, null, "b79fbf4d-3ef9-4689-8143-76b194e85509"),
        });

        var json = OperationContext.CallerToJson(caller);

        Assert.Equal(["11648597-926c-4cf3-9c36-bcebb0ba8dcc", "b79fbf4d-3ef9-4689-8143-76b194e85509"],
            (json["wids"] as JsonArray)!.Select(w => w!.GetValue<string>()));
    }

    [Fact]
    public void Callers_without_wids_get_an_empty_array()
    {
        Assert.Empty((OperationContext.CallerToJson(CallerContext.System)["wids"] as JsonArray)!);
        var appOnly = JwtClaimsReader.FromClaims(new JsonObject { ["oid"] = "sp1", ["idtyp"] = "app", ["roles"] = new JsonArray("Sites.Read.All") });
        Assert.Empty((OperationContext.CallerToJson(appOnly)["wids"] as JsonArray)!);
    }
}
