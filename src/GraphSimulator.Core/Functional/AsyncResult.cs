using GraphSimulator.Core.Abstractions;

namespace GraphSimulator.Core.Functional;

/// <summary>
/// The asynchronous side of <see cref="Result{T}"/>. <c>ValueTask&lt;Result&lt;T&gt;&gt;</c> composes exactly like the
/// synchronous monad, and LINQ query syntax mixes synchronous and asynchronous stages freely, so pipelines that can
/// reach real I/O (LLM calls, DSL programs that make them) stay Kleisli comprehensions and are awaited end to end —
/// never blocked on. Synchronous stages complete without allocating: a <see cref="ValueTask{TResult}"/> wraps the
/// finished result in place.
/// </summary>
public static class AsyncResult
{
    /// <summary>Lifts a finished result into the async monad (<c>pure</c>).</summary>
    public static ValueTask<Result<T>> AsAsync<T>(this Result<T> result) => new(result);

    public static async ValueTask<Result<TOut>> Map<T, TOut>(this ValueTask<Result<T>> source, Func<T, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return (await source.ConfigureAwait(false)).Map(map);
    }

    public static ValueTask<Result<TOut>> Bind<T, TOut>(this Result<T> source, Func<T, ValueTask<Result<TOut>>> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);
        return source.TryGetValue(out var value, out var halt) ? bind(value) : new(Result<TOut>.Halt(halt));
    }

    public static async ValueTask<Result<TOut>> Bind<T, TOut>(this ValueTask<Result<T>> source, Func<T, ValueTask<Result<TOut>>> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);
        var result = await source.ConfigureAwait(false);
        return result.TryGetValue(out var value, out var halt)
            ? await bind(value).ConfigureAwait(false)
            : Result<TOut>.Halt(halt);
    }

    /// <summary>A pipeline that produces a response either way: the value or the halt.</summary>
    public static async ValueTask<GraphResult> Collapse(this ValueTask<Result<GraphResult>> source) =>
        (await source.ConfigureAwait(false)).Collapse();

    // LINQ support. Instance Select/SelectMany on Result<T> handle all-synchronous comprehensions; these overloads take
    // over as soon as one stage is asynchronous (C# only considers extensions when no instance overload applies).

    public static ValueTask<Result<TOut>> Select<T, TOut>(this ValueTask<Result<T>> source, Func<T, TOut> map) => source.Map(map);

    public static ValueTask<Result<TOut>> SelectMany<T, TMid, TOut>(
        this Result<T> source, Func<T, ValueTask<Result<TMid>>> bind, Func<T, TMid, TOut> project)
    {
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(project);
        return source.TryGetValue(out var value, out var halt)
            ? bind(value).Map(mid => project(value, mid))
            : new(Result<TOut>.Halt(halt));
    }

    public static async ValueTask<Result<TOut>> SelectMany<T, TMid, TOut>(
        this ValueTask<Result<T>> source, Func<T, ValueTask<Result<TMid>>> bind, Func<T, TMid, TOut> project)
    {
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(project);
        var first = await source.ConfigureAwait(false);
        if (!first.TryGetValue(out var value, out var halt))
        {
            return Result<TOut>.Halt(halt);
        }

        return (await bind(value).ConfigureAwait(false)).Map(mid => project(value, mid));
    }

    public static async ValueTask<Result<TOut>> SelectMany<T, TMid, TOut>(
        this ValueTask<Result<T>> source, Func<T, Result<TMid>> bind, Func<T, TMid, TOut> project)
    {
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(project);
        return (await source.ConfigureAwait(false)).SelectMany(bind, project);
    }
}

/// <summary>Kleisli composition for async arrows <c>A → ValueTask&lt;Result&lt;B&gt;&gt;</c> (compiled DSL programs).</summary>
public static class AsyncKleisli
{
    /// <summary>The identity arrow; completes synchronously.</summary>
    public static Func<T, ValueTask<Result<T>>> Identity<T>() => static value => new(Result<T>.Ok(value));

    /// <summary>Lifts a synchronous arrow; its results complete synchronously.</summary>
    public static Func<T, ValueTask<Result<T>>> Lift<T>(Func<T, Result<T>> arrow)
    {
        ArgumentNullException.ThrowIfNull(arrow);
        return value => new(arrow(value));
    }

    /// <summary><c>first &gt;=&gt; second</c>: runs <paramref name="second"/> only if <paramref name="first"/> continued.</summary>
    public static Func<TA, ValueTask<Result<TC>>> Then<TA, TB, TC>(this Func<TA, ValueTask<Result<TB>>> first, Func<TB, ValueTask<Result<TC>>> second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return value => first(value).Bind(second);
    }

    /// <summary>Left-to-right composition of endo-arrows; the first halt wins; the empty sequence is <see cref="Identity{T}"/>.</summary>
    public static Func<T, ValueTask<Result<T>>> Sequence<T>(IEnumerable<Func<T, ValueTask<Result<T>>>> arrows)
    {
        ArgumentNullException.ThrowIfNull(arrows);
        var list = arrows.ToArray();
        return list.Length switch
        {
            0 => Identity<T>(),
            1 => list[0],
            _ => value => Run(list, value),
        };
    }

    /// <summary>Guards an arrow: when <paramref name="condition"/> is false the input passes through unchanged.</summary>
    public static Func<T, ValueTask<Result<T>>> When<T>(this Func<T, ValueTask<Result<T>>> arrow, Func<T, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(arrow);
        ArgumentNullException.ThrowIfNull(condition);
        return value => condition(value) ? arrow(value) : new(Result<T>.Ok(value));
    }

    private static async ValueTask<Result<T>> Run<T>(Func<T, ValueTask<Result<T>>>[] arrows, T value)
    {
        var current = Result<T>.Ok(value);
        foreach (var arrow in arrows)
        {
            if (!current.TryGetValue(out var next, out _))
            {
                break;
            }

            current = await arrow(next).ConfigureAwait(false);
        }

        return current;
    }
}
