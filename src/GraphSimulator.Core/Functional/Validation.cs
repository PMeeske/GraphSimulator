using System.Collections.Immutable;

namespace GraphSimulator.Core.Functional;

/// <summary>A DSL problem located by its path in the merged model (e.g. <c>types.message.hooks.beforeCreate[2].create.in</c>).</summary>
public sealed record DslError(string Path, string Message)
{
    public override string ToString() => $"{Path}: {Message}";
}

/// <summary>Thrown at load time with every problem found in the simulation model.</summary>
public sealed class DslValidationException(IReadOnlyList<DslError> errors)
    : Exception(Format(errors))
{
    public IReadOnlyList<DslError> Errors { get; } = errors;

    private static string Format(IReadOnlyList<DslError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return $"The simulation model has {errors.Count} error(s):{Environment.NewLine}  " +
               string.Join(Environment.NewLine + "  ", errors);
    }
}

/// <summary>
/// Error-accumulating applicative used while compiling the DSL. Unlike <see cref="Result{T}"/>,
/// independent checks combined with <see cref="Validation.All{T}"/> or <see cref="Validation.Zip{TA,TB}"/>
/// report <em>all</em> errors; <see cref="Bind{TOut}"/> is for dependent checks and short-circuits.
/// </summary>
public readonly struct Validation<T>
{
    private readonly T? _value;
    private readonly ImmutableArray<DslError> _errors;

    private Validation(T? value, ImmutableArray<DslError> errors)
    {
        _value = value;
        _errors = errors;
    }

    public bool IsValid => _errors.IsDefaultOrEmpty;

    public IReadOnlyList<DslError> Errors => _errors.IsDefault ? [] : _errors;

    /// <summary>The value; throws <see cref="DslValidationException"/> when invalid.</summary>
    public T Value => IsValid ? _value! : throw new DslValidationException(Errors);

    public static Validation<T> Valid(T value) => new(value, ImmutableArray<DslError>.Empty);

    public static Validation<T> Invalid(IEnumerable<DslError> errors)
    {
        var list = errors.ToImmutableArray();
        if (list.IsEmpty)
        {
            throw new ArgumentException("An invalid validation needs at least one error.", nameof(errors));
        }

        return new(default, list);
    }

    public static Validation<T> Invalid(string path, string message) => Invalid([new DslError(path, message)]);

    public Validation<TOut> Map<TOut>(Func<T, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return IsValid ? Validation<TOut>.Valid(map(_value!)) : Validation<TOut>.Invalid(_errors);
    }

    /// <summary>Dependent check: <paramref name="bind"/> is not executed when this is invalid.</summary>
    public Validation<TOut> Bind<TOut>(Func<T, Validation<TOut>> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);
        return IsValid ? bind(_value!) : Validation<TOut>.Invalid(_errors);
    }

    public Validation<TOut> Select<TOut>(Func<T, TOut> map) => Map(map);

    public Validation<TOut> SelectMany<TMid, TOut>(Func<T, Validation<TMid>> bind, Func<T, TMid, TOut> project)
    {
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(project);
        if (!IsValid)
        {
            return Validation<TOut>.Invalid(_errors);
        }

        var value = _value!;
        return bind(value).Map(mid => project(value, mid));
    }
}

public static class Validation
{
    public static Validation<T> Valid<T>(T value) => Validation<T>.Valid(value);

    public static Validation<Unit> Ok() => Validation<Unit>.Valid(Unit.Value);

    public static Validation<Unit> Error(string path, string message) => Validation<Unit>.Invalid(path, message);

    public static Validation<Unit> Check(bool condition, string path, string message) =>
        condition ? Ok() : Error(path, message);

    /// <summary>Traverse with accumulation: valid only if every item is valid; collects every error otherwise.</summary>
    public static Validation<IReadOnlyList<T>> All<T>(IEnumerable<Validation<T>> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var values = new List<T>();
        var errors = ImmutableArray.CreateBuilder<DslError>();
        foreach (var item in items)
        {
            if (item.IsValid)
            {
                values.Add(item.Value);
            }
            else
            {
                errors.AddRange(item.Errors);
            }
        }

        return errors.Count == 0
            ? Validation<IReadOnlyList<T>>.Valid(values)
            : Validation<IReadOnlyList<T>>.Invalid(errors.ToImmutable());
    }

    /// <summary>Combines independent checks, accumulating errors of both.</summary>
    public static Validation<(TA, TB)> Zip<TA, TB>(Validation<TA> first, Validation<TB> second)
    {
        if (first.IsValid && second.IsValid)
        {
            return Validation<(TA, TB)>.Valid((first.Value, second.Value));
        }

        return Validation<(TA, TB)>.Invalid(first.Errors.Concat(second.Errors));
    }

    /// <summary>Combines independent unit checks, accumulating all errors.</summary>
    public static Validation<Unit> Combine(params IEnumerable<Validation<Unit>> checks) =>
        All(checks).Map(static _ => Unit.Value);
}
