using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;

namespace GraphSimulator.Tests.Dsl;

public sealed class PipeParserTests
{
    [Fact]
    public void SplitsOnTopLevelPipes_RespectingQuotesAndParentheses()
    {
        var stages = PipeParser.Parse("log('a | b') | validate(concat('x', '|') ne 'y|z') | return(item)", "p").Value;

        Assert.Equal(3, stages.Count);
        Assert.Equal("a | b", stages[0]["log"]!.GetValue<string>());
        Assert.Equal("${concat('x', '|') ne 'y|z'}", stages[1]["validate"]!.GetValue<string>());
        Assert.Equal("${item}", stages[2]["return"]!.GetValue<string>());
    }

    [Fact]
    public void NamedArgs_BecomeMapping_ModifiersStayOnStep()
    {
        var stage = Assert.Single(PipeParser.Parse(
            "create(in='/users/${owner.id}/messages', value=merge(input, object('isDraft', false)), as='sent', when=input ne null)", "p").Value);

        var create = Assert.IsType<JsonObject>(stage["create"]);
        Assert.Equal("/users/${owner.id}/messages", create["in"]!.GetValue<string>()); // quoted literal keeps its template
        Assert.Equal("${merge(input, object('isDraft', false))}", create["value"]!.GetValue<string>());
        Assert.Equal("sent", stage["as"]!.GetValue<string>());
        Assert.Equal("${input ne null}", stage["when"]!.GetValue<string>());
        Assert.False(create.ContainsKey("as"));
    }

    [Fact]
    public void Literals_StayTyped_EscapedQuotesUnescape()
    {
        var stage = Assert.Single(PipeParser.Parse("fail(status=403, code='Denied', message='it''s locked')", "p").Value);
        Assert.Equal(403, stage["status"]!.GetValue<long>());
        Assert.Equal("Denied", stage["code"]!.GetValue<string>());
        Assert.Equal("it's locked", stage["message"]!.GetValue<string>());
        Assert.Null(stage["fail"]);
    }

    [Theory]
    [InlineData("a | | b", "p|1", "Empty pipe stage")]
    [InlineData("log('unterminated", "p", "Unterminated quote")]
    [InlineData("validate((a)", "p", "Unbalanced")]
    [InlineData("create(x, in='y')", "p|0", "mixes a positional argument")]
    [InlineData("log('a', 'b')", "p|0", "at most one positional")]
    [InlineData("let(a=1, a=2)", "p|0", "Duplicate argument")]
    [InlineData("1abc", "p|0", "Invalid pipe stage")]
    public void RejectsMalformedPipes_WithPath(string text, string path, string message)
    {
        var result = PipeParser.Parse(text, "p");
        var error = Assert.Single(result.Errors);
        Assert.Equal(path, error.Path);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PostfixMemberAccess_OnCallResults()
    {
        var functions = new FunctionRegistry();
        var context = new EvalContext { Scope = new Scope(), Functions = functions };

        Assert.Equal(5, Template.Evaluate("object('a', object('b', 5)).a.b", context)!.GetValue<double>());
        Assert.Equal("x", Template.Evaluate("(object('k', 'x')).k", context)!.GetValue<string>());
        Assert.Contains("concat", Expr.Parse("concat('a', 'b').length").FunctionNames);
    }
}
