using GraphSimulator.Core.Functional;

namespace GraphSimulator.Tests.Functional;

public sealed class ValidationTests
{
    [Fact]
    public void All_AccumulatesEveryError_InOrder()
    {
        var result = Validation.All<int>(
        [
            Validation.Valid(1),
            Validation<int>.Invalid("a", "first"),
            Validation.Valid(2),
            Validation<int>.Invalid("b", "second"),
        ]);

        Assert.False(result.IsValid);
        Assert.Equal(new[] { "a: first", "b: second" }, result.Errors.Select(e => e.ToString()));
    }

    [Fact]
    public void All_OfValidItems_KeepsValuesInOrder()
    {
        var result = Validation.All<int>([Validation.Valid(1), Validation.Valid(2), Validation.Valid(3)]);
        Assert.Equal(new[] { 1, 2, 3 }, result.Value);
    }

    [Fact]
    public void Zip_AccumulatesBothSides()
    {
        var result = Validation.Zip(Validation<int>.Invalid("x", "left"), Validation<string>.Invalid("y", "right"));
        Assert.Equal(new[] { "x", "y" }, result.Errors.Select(e => e.Path));
    }

    [Fact]
    public void Bind_IsDependent_AndNeverRunsOnInvalidInput()
    {
        var calls = 0;
        var invalid = Validation<int>.Invalid("p", "broken").Bind(x => { calls++; return Validation.Valid(x); });

        Assert.False(invalid.IsValid);
        Assert.Equal(0, calls);
        Assert.Equal("p", Assert.Single(invalid.Errors).Path);

        var valid = Validation.Valid(4).Bind(x => { calls++; return Validation.Valid(x * 2); });
        Assert.Equal(8, valid.Value);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Value_OfInvalid_ThrowsWithAllErrors()
    {
        var invalid = Validation.Combine(Validation.Error("a", "one"), Validation.Error("b", "two"));
        var ex = Assert.Throws<DslValidationException>(() => invalid.Value);
        Assert.Equal(2, ex.Errors.Count);
        Assert.Contains("a: one", ex.Message, StringComparison.Ordinal);
        Assert.Contains("b: two", ex.Message, StringComparison.Ordinal);
    }
}
