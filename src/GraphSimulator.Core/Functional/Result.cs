using System.Diagnostics.CodeAnalysis;
using GraphSimulator.Core.Abstractions;

namespace GraphSimulator.Core.Functional;

/// <summary>The single value of a computation that only matters for its effect or success.</summary>
public readonly record struct Unit
{
    public static Unit Value => default;
}

/// <summary>
/// <c>Either&lt;GraphResult, T&gt;</c>: either a value that continues the pipeline, or a halt that ends it.
/// A halt carries the response to send (an error, or an explicit early response from a DSL <c>respond</c>).
/// <c>Bind</c> short-circuits on halt, so Kleisli arrows <c>A → Result&lt;B&gt;</c> compose with <see cref="Kleisli.Then{TA,TB,TC}"/>.
/// LINQ query syntax works through <c>Select</c>/<c>SelectMany</c>.
/// </summary>
/// <remarks><c>default(Result&lt;T&gt;)</c> is uninitialized and throws on use instead of posing as success.</remarks>
public readonly struct Result<T>
{
    private const byte StateOk = 1;
    private const byte StateHalt = 2;

    private readonly T? _value;
    private readonly GraphResult? _halt;
    private readonly byte _state;

    private Result(T? value, GraphResult? halt, byte state)
    {
        _value = value;
        _halt = halt;
        _state = state;
    }

    public bool IsOk => State == StateOk;

    public bool IsHalt => State == StateHalt;

    /// <summary>The halting response, or null when the result is a value.</summary>
    public GraphResult? Halted => State == StateHalt ? _halt : null;

    private byte State => _state != 0 ? _state : throw new InvalidOperationException("Uninitialized Result<T> (default value).");

    public static Result<T> Ok(T value) => new(value, null, StateOk);

    public static Result<T> Halt(GraphResult response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new(default, response, StateHalt);
    }

    public bool TryGetValue([MaybeNullWhen(false)] out T value, [NotNullWhen(false)] out GraphResult? halt)
    {
        if (IsOk)
        {
            value = _value!;
            halt = null;
            return true;
        }

        value = default;
        halt = _halt!;
        return false;
    }

    public TOut Match<TOut>(Func<T, TOut> ok, Func<GraphResult, TOut> halt)
    {
        ArgumentNullException.ThrowIfNull(ok);
        ArgumentNullException.ThrowIfNull(halt);
        return IsOk ? ok(_value!) : halt(_halt!);
    }

    public Result<TOut> Map<TOut>(Func<T, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return IsOk ? Result<TOut>.Ok(map(_value!)) : Result<TOut>.Halt(_halt!);
    }

    public Result<TOut> Bind<TOut>(Func<T, Result<TOut>> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);
        return IsOk ? bind(_value!) : Result<TOut>.Halt(_halt!);
    }

    /// <summary>Halts with <paramref name="onFailure"/> when the value does not satisfy <paramref name="predicate"/>.</summary>
    public Result<T> Ensure(Func<T, bool> predicate, Func<T, GraphResult> onFailure)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(onFailure);
        if (!IsOk)
        {
            return this;
        }

        return predicate(_value!) ? this : Halt(onFailure(_value!));
    }

    /// <summary>Runs a side effect on success and keeps the value.</summary>
    public Result<T> Tap(Action<T> effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (IsOk)
        {
            effect(_value!);
        }

        return this;
    }

    // LINQ support: from x in a from y in f(x) select g(x, y)
    public Result<TOut> Select<TOut>(Func<T, TOut> map) => Map(map);

    public Result<TOut> SelectMany<TMid, TOut>(Func<T, Result<TMid>> bind, Func<T, TMid, TOut> project)
    {
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(project);
        if (!IsOk)
        {
            return Result<TOut>.Halt(_halt!);
        }

        var value = _value!;
        return bind(value).Map(mid => project(value, mid));
    }

    public override string ToString() => _state switch
    {
        StateOk => $"Ok({_value})",
        StateHalt => $"Halt({(int)_halt!.StatusCode})",
        _ => "Uninitialized",
    };
}

public static class Result
{
    public static Result<T> Ok<T>(T value) => Result<T>.Ok(value);

    public static Result<Unit> Ok() => Result<Unit>.Ok(Unit.Value);

    public static Result<T> Halt<T>(GraphResult response) => Result<T>.Halt(response);

    /// <summary>Lifts the "null = continue" convention: a non-null response halts.</summary>
    public static Result<Unit> HaltIf(GraphResult? response) => response is null ? Ok() : Halt<Unit>(response);

    /// <summary>Lifts a nullable lookup: null halts with <paramref name="onMissing"/>.</summary>
    public static Result<T> FromNullable<T>(T? value, Func<GraphResult> onMissing)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(onMissing);
        return value is null ? Halt<T>(onMissing()) : Ok(value);
    }

    /// <summary>A pipeline that produces a response either way: the value or the halt.</summary>
    public static GraphResult Collapse(this Result<GraphResult> result) => result.Match(static r => r, static h => h);
}

/// <summary>Kleisli composition for <see cref="Result{T}"/> arrows (<c>&gt;=&gt;</c>).</summary>
public static class Kleisli
{
    /// <summary>The identity arrow (<c>pure</c>/<c>return</c>).</summary>
    public static Func<T, Result<T>> Identity<T>() => static value => Result<T>.Ok(value);

    /// <summary><c>first &gt;=&gt; second</c>: runs <paramref name="second"/> only if <paramref name="first"/> continued.</summary>
    public static Func<TA, Result<TC>> Then<TA, TB, TC>(this Func<TA, Result<TB>> first, Func<TB, Result<TC>> second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return value => first(value).Bind(second);
    }

    /// <summary>Left-to-right composition of endo-arrows; the empty sequence is <see cref="Identity{T}"/>.</summary>
    public static Func<T, Result<T>> Sequence<T>(IEnumerable<Func<T, Result<T>>> arrows)
    {
        ArgumentNullException.ThrowIfNull(arrows);
        var list = arrows.ToArray();
        return list.Length switch
        {
            0 => Identity<T>(),
            1 => list[0],
            _ => value =>
            {
                var current = Result<T>.Ok(value);
                foreach (var arrow in list)
                {
                    current = current.Bind(arrow);
                    if (!current.IsOk)
                    {
                        break;
                    }
                }

                return current;
            },
        };
    }

    /// <summary>Guards an arrow: when <paramref name="condition"/> is false the input passes through unchanged.</summary>
    public static Func<T, Result<T>> When<T>(this Func<T, Result<T>> arrow, Func<T, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(arrow);
        ArgumentNullException.ThrowIfNull(condition);
        return value => condition(value) ? arrow(value) : Result<T>.Ok(value);
    }
}
