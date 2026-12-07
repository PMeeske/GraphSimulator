using System.Net;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Functional;

namespace GraphSimulator.Tests.Functional;

/// <summary>
/// Monad and Kleisli laws for the production <see cref="Result{T}"/> / <see cref="Kleisli"/> operators,
/// observed on value, exact halt identity and ordered effects (not on delegate identity).
/// </summary>
public sealed class ResultLawTests
{
    private static readonly GraphResult HaltA = GraphResult.Error(HttpStatusCode.BadRequest, "A", "first");
    private static readonly GraphResult HaltB = GraphResult.Error(HttpStatusCode.Forbidden, "B", "second");

    public static TheoryData<int> Inputs => [0, 1, 5, 7, 42];

    private sealed class Log
    {
        public List<string> Effects { get; } = [];

        public Func<int, Result<int>> F => x => { Effects.Add($"f{x}"); return x == 5 ? Result.Halt<int>(HaltA) : Result.Ok(x + 1); };

        public Func<int, Result<int>> G => x => { Effects.Add($"g{x}"); return x == 7 ? Result.Halt<int>(HaltB) : Result.Ok(x * 2); };

        public Func<int, Result<int>> H => x => { Effects.Add($"h{x}"); return Result.Ok(x - 3); };
    }

    private static (bool Ok, int Value, GraphResult? Halt) Observe(Result<int> result) =>
        result.Match(v => (true, v, (GraphResult?)null), h => (false, 0, h));

    [Theory]
    [MemberData(nameof(Inputs))]
    public void LeftIdentity_ReturnThenBind_EqualsApplication(int a)
    {
        var left = new Log();
        var right = new Log();

        var bound = Result.Ok(a).Bind(left.F);
        var applied = right.F(a);

        Assert.Equal(Observe(applied), Observe(bound));
        Assert.Equal(right.Effects, left.Effects);
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void RightIdentity_BindReturn_IsNoOp(int a)
    {
        var log = new Log();
        var m = log.F(a);

        Assert.Equal(Observe(m), Observe(m.Bind(Result.Ok)));
        Assert.Equal(Observe(Result.Halt<int>(HaltA)), Observe(Result.Halt<int>(HaltA).Bind(Result.Ok)));
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Associativity_HoldsForValuesHaltsAndEffectOrder(int a)
    {
        var leftLog = new Log();
        var rightLog = new Log();

        var left = leftLog.F(a).Bind(leftLog.G).Bind(leftLog.H);
        var right = rightLog.F(a).Bind(x => rightLog.G(x).Bind(rightLog.H));

        Assert.Equal(Observe(left), Observe(right));
        Assert.Equal(leftLog.Effects, rightLog.Effects);
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void KleisliIdentity_IsNeutralOnBothSides(int a)
    {
        var plain = new Log();
        var leftId = new Log();
        var rightId = new Log();

        var expected = plain.F(a);
        var withLeftIdentity = Kleisli.Identity<int>().Then(leftId.F)(a);
        var withRightIdentity = rightId.F.Then(Kleisli.Identity<int>())(a);

        Assert.Equal(Observe(expected), Observe(withLeftIdentity));
        Assert.Equal(Observe(expected), Observe(withRightIdentity));
        Assert.Equal(plain.Effects, leftId.Effects);
        Assert.Equal(plain.Effects, rightId.Effects);
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void KleisliComposition_IsAssociative(int a)
    {
        var leftLog = new Log();
        var rightLog = new Log();

        var left = leftLog.F.Then(leftLog.G).Then(leftLog.H)(a);
        var right = rightLog.F.Then(rightLog.G.Then(rightLog.H))(a);

        Assert.Equal(Observe(left), Observe(right));
        Assert.Equal(leftLog.Effects, rightLog.Effects);
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Sequence_MatchesNestedThen_AndEmptyIsIdentity(int a)
    {
        var sequenced = new Log();
        var nested = new Log();

        var viaSequence = Kleisli.Sequence<int>([sequenced.F, sequenced.G, sequenced.H])(a);
        var viaThen = nested.F.Then(nested.G).Then(nested.H)(a);

        Assert.Equal(Observe(viaThen), Observe(viaSequence));
        Assert.Equal(nested.Effects, sequenced.Effects);
        Assert.Equal(Observe(Result.Ok(a)), Observe(Kleisli.Sequence<int>([])(a)));
    }

    [Fact]
    public void Halt_ShortCircuits_AndPreservesTheExactHaltInstance()
    {
        var continuations = 0;
        var projections = 0;

        var result =
            from x in Result.Halt<int>(HaltA)
            from y in Count(x)
            select Project(x, y);

        Assert.True(result.IsHalt);
        Assert.Same(HaltA, result.Halted);
        Assert.Equal(0, continuations);
        Assert.Equal(0, projections);

        // Success control: the same comprehension runs both stages exactly once.
        var ok = from x in Result.Ok(2) from y in Count(x) select Project(x, y);
        Assert.Equal(2 + 20, ok.Match(v => v, _ => -1));
        Assert.Equal(1, continuations);
        Assert.Equal(1, projections);

        Result<int> Count(int x)
        {
            continuations++;
            return Result.Ok(x * 10);
        }

        int Project(int x, int y)
        {
            projections++;
            return x + y;
        }
    }

    [Fact]
    public void SecondStageHalt_StopsLaterStages()
    {
        var third = 0;
        var arrow = Kleisli.Identity<int>()
            .Then(_ => Result.Halt<int>(HaltB))
            .Then(x => { third++; return Result.Ok(x); });

        var result = arrow(1);

        Assert.Same(HaltB, result.Halted);
        Assert.Equal(0, third);
    }

    [Fact]
    public void When_FalseGuard_PassesInputThroughWithoutRunningArrow()
    {
        var runs = 0;
        var guarded = ((Func<int, Result<int>>)(x => { runs++; return Result.Ok(x + 100); })).When(x => x > 10);

        Assert.Equal(1, guarded(1).Match(v => v, _ => -1));
        Assert.Equal(0, runs);
        Assert.Equal(111, guarded(11).Match(v => v, _ => -1));
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Ensure_RejectsWithoutLosingUpstreamHalt()
    {
        var predicateCalls = 0;
        var upstream = Result.Halt<int>(HaltA).Ensure(_ => { predicateCalls++; return true; }, _ => HaltB);
        Assert.Same(HaltA, upstream.Halted);
        Assert.Equal(0, predicateCalls);

        Assert.Same(HaltB, Result.Ok(3).Ensure(x => x > 5, _ => HaltB).Halted);
        Assert.True(Result.Ok(9).Ensure(x => x > 5, _ => HaltB).IsOk);
    }

    [Fact]
    public void DefaultResult_IsNotMistakenForSuccess()
    {
        var uninitialized = default(Result<int>);
        Assert.Throws<InvalidOperationException>(() => uninitialized.IsOk);
        Assert.Throws<InvalidOperationException>(() => uninitialized.Bind(Result.Ok));
    }
}
