using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Tests.Dsl;

/// <summary>Regression: YAML integers are long-backed JsonValues; they must behave as numbers everywhere.</summary>
public sealed class JsonNumberTests
{
    public static TheoryData<string> Backings => ["long", "int", "double", "decimal", "parsed"];

    private static JsonNode Number(string backing, int value) => backing switch
    {
        "long" => JsonValue.Create((long)value),
        "int" => JsonValue.Create(value),
        "double" => JsonValue.Create((double)value),
        "decimal" => JsonValue.Create((decimal)value),
        _ => JsonNode.Parse(value.ToString(System.Globalization.CultureInfo.InvariantCulture))!,
    };

    [Theory]
    [MemberData(nameof(Backings))]
    public void AsNumber_Truthiness_AndFilterComparison_IgnoreBacking(string backing)
    {
        Assert.Equal(202, GraphJson.AsNumber(Number(backing, 202)));
        Assert.True(GraphJson.IsTruthy(Number(backing, 1)));
        Assert.False(GraphJson.IsTruthy(Number(backing, 0)));

        var item = new JsonObject { ["size"] = Number(backing, 5) };
        Assert.True(ODataFilter.TryParse("size eq 5 and size gt 4", out var filter, out _));
        Assert.True(filter.Evaluate(item, new FunctionRegistry()));
    }

    [Fact]
    public void YamlIntegers_AreNumbers()
    {
        var model = SimulationModel.FromYaml("settings: { pageSize: 25 }");
        Assert.Equal(25, GraphJson.AsNumber(model.Setting("pageSize")));
    }
}
