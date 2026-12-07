using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;

namespace GraphSimulator.Tests.Dsl;

/// <summary>OData filter literals and the member/lambda metadata the parser records for load-time and request checks.</summary>
public sealed class FilterLiteralTests
{
    private static readonly FunctionRegistry Functions = new();

    [Theory]
    [InlineData("88b9908a-dc27-49a5-90a4-53075956c7dc")] // starts with a digit
    [InlineData("DC27908A-dc27-49a5-90a4-53075956c7dc")] // starts with a letter, mixed case
    public void UnquotedGuid_IsAStringLiteral_ComparedCaseInsensitively(string guid)
    {
        var row = new JsonObject { ["_parentbotid_value"] = guid.ToLowerInvariant() };
        Assert.True(ODataFilter.TryParse($"_parentbotid_value eq {guid}", out var filter, out var error), error);
        Assert.True(filter.Evaluate(row, Functions));
        Assert.Equal(["_parentbotid_value"], filter.RootMembers);
    }

    [Fact]
    public void GuidLikeText_InsideLongerTokens_IsNotAGuid()
    {
        // 37 hex characters in the last group: not a GUID, so it stays a parse error rather than a silent literal.
        Assert.False(ODataFilter.TryParse("x eq 88b9908a-dc27-49a5-90a4-53075956c7dc0", out _, out _));
        Assert.True(ODataFilter.TryParse("size eq 12 and name eq 'a'", out var plain, out _));
        Assert.True(plain.Evaluate(new JsonObject { ["size"] = 12, ["name"] = "a" }, Functions));
    }

    [Fact]
    public void RootMembers_ExcludeLambdaRangeVariables()
    {
        Assert.True(ODataFilter.TryParse("toRecipients/any(r: r/emailAddress/address eq 'a@b.c') and isRead eq false", out var filter, out _));
        Assert.Equal(new[] { "isRead", "toRecipients" }, filter.RootMembers.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LambdaStrings_AreRecordedForValidation()
    {
        var expr = Expr.Parse("concat(filter(items, 'x.a eq 1'), mapitems(items, 'x.b'))");
        Assert.Equal(["x.a eq 1", "x.b"], expr.LambdaSources);
    }
}
