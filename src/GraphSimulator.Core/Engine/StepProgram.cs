using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core;

/// <summary>Execution context threaded through a compiled step program (the state of the endo-Kleisli arrows).</summary>
public sealed class StepContext
{
    public required SimulationEngine Engine { get; init; }

    public required OperationContext Operation { get; init; }

    /// <summary>Mutable variable scope (<c>let</c>, <c>as</c>, loop variables).</summary>
    public required Scope Scope { get; init; }

    public EvalContext Eval => Operation.CreateEvalContext(Scope);

    public StepContext WithScope(Scope scope) => new() { Engine = Engine, Operation = Operation, Scope = scope };

    public JsonNode? Render(JsonNode? template) => Template.Render(template, Eval);

    public string RenderText(JsonNode? template) => GraphJson.ToText(Render(template));

    /// <summary>Truthiness of a bare expression, a <c>${...}</c> template, or a literal. Absent means true.</summary>
    public bool IsTrue(JsonNode? expression) => expression switch
    {
        null => true,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => GraphJson.IsTruthy(EvaluateExpressionOrTemplate(v.GetValue<string>())),
        _ => GraphJson.IsTruthy(expression),
    };

    /// <summary>Accepts a bare expression (<c>item.isRead eq false</c>) or a <c>${...}</c> template.</summary>
    public JsonNode? EvaluateExpressionOrTemplate(string text) =>
        text.Contains("${", StringComparison.Ordinal) ? Template.Render(JsonValue.Create(text), Eval) : Template.Evaluate(text, Eval);

    /// <summary>Cancellation of the originating request; awaited I/O in steps (LLM calls) observes it.</summary>
    public CancellationToken Cancellation => Operation.Cancellation;

    /// <summary>Stores a step result in the variable named by <c>as:</c> (step modifier, or inside the argument mapping).</summary>
    public StepContext Bind(StepSpec spec, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if ((GraphJson.AsString(spec.Step["as"]) ?? GraphJson.AsString((spec.Argument as JsonObject)?["as"])) is { } name)
        {
            Scope.Set(name, value);
        }

        return this;
    }
}

/// <summary>A parsed step (mapping form) awaiting compilation; <see cref="Path"/> locates it in the model.</summary>
public sealed record StepSpec(string Name, JsonObject Step, JsonNode? Argument, string Path);

/// <summary>
/// Compiles one step into an async Kleisli arrow <c>StepContext → ValueTask&lt;Result&lt;StepContext&gt;&gt;</c>
/// (<see cref="StepArrow"/>). All static checks (required keys, expression syntax, unknown functions, nested programs)
/// happen here, at load time. Steps without I/O return synchronously completed tasks (no allocation); steps with I/O
/// (LLM calls) await it — nothing in a program ever blocks a thread.
/// </summary>
public delegate Validation<StepArrow> StepFactory(StepProgramCompiler compiler, StepSpec spec);

/// <summary>Registry of step types by name. Modules add their own (e.g. Copilot's <c>retrieve</c>, Work IQ's <c>ask</c>).</summary>
public sealed class StepRegistry
{
    /// <summary>Step-level keys that modify a step instead of naming its action.</summary>
    public static readonly IReadOnlySet<string> Modifiers = new HashSet<string>(StringComparer.Ordinal)
    {
        "when", "as", "do", "then", "else", "description", "status", "code", "message", "trusted", "hooks", "on",
    };

    private readonly Dictionary<string, StepFactory> _factories = new(StringComparer.OrdinalIgnoreCase);

    public StepRegistry() => BuiltInSteps.Register(this);

    public IEnumerable<string> Names => _factories.Keys;

    public StepRegistry Register(string name, StepFactory factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        _factories[name] = factory;
        return this;
    }

    public bool TryGet(string name, out StepFactory factory) => _factories.TryGetValue(name, out factory!);
}

/// <summary>
/// Turns DSL business logic into composed Kleisli arrows. A program is any of:
/// <list type="bullet">
/// <item>a YAML list of steps — mapping steps (<c>- create: {...}</c>) and/or pipe strings, freely mixed</item>
/// <item>a pipe string: <c>validate(input.subject ne null, status=400) | create(in='/users/${owner.id}/events', value=input)</c></item>
/// </list>
/// Both syntaxes desugar to the same <see cref="StepSpec"/> and the same factories, so they have identical semantics.
/// Compiled programs are cached by model node identity; errors are accumulated (<see cref="Validation{T}"/>).
/// </summary>
public sealed class StepProgramCompiler(StepRegistry steps, FunctionRegistry functions)
{
    private readonly Dictionary<JsonNode, StepArrow> _cache = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _gate = new();

    public StepRegistry Steps { get; } = steps;

    public FunctionRegistry Functions { get; } = functions;

    /// <summary>Named reusable programs (the model's <c>programs:</c> section) for the <c>run</c> step.</summary>
    public Func<string, JsonNode?> Library { get; set; } = static _ => null;

    /// <summary>Compiles a program node (list, pipe string or null) into one arrow.</summary>
    public Validation<StepArrow> Compile(JsonNode? program, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (program is null)
        {
            return Validation.Valid(AsyncKleisli.Identity<StepContext>());
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(program, out var cached))
            {
                return Validation.Valid(cached);
            }
        }

        var compiled = program switch
        {
            JsonArray list => Validation.All(list.Select((item, index) => CompileItem(item, $"{path}[{index}]")))
                .Map(arrows => AsyncKleisli.Sequence(arrows)),
            JsonValue value when value.GetValueKind() == JsonValueKind.String => CompilePipe(value.GetValue<string>(), path),
            _ => Validation<StepArrow>.Invalid(path, "A program must be a list of steps or a pipe string."),
        };

        if (compiled.IsValid)
        {
            lock (_gate)
            {
                _cache[program] = compiled.Value;
            }
        }

        return compiled;
    }

    /// <summary>Compiled arrow; throws <see cref="DslValidationException"/> with every error otherwise.</summary>
    public StepArrow GetOrCompile(JsonNode? program, string path) => Compile(program, path).Value;

    /// <summary>Compiles one mapping step, applying its <c>when:</c> guard.</summary>
    public Validation<StepArrow> CompileStep(JsonObject step, string path)
    {
        ArgumentNullException.ThrowIfNull(step);
        var actions = step.Where(p => !StepRegistry.Modifiers.Contains(p.Key)).ToList();
        if (actions.Count == 0)
        {
            return Validation<StepArrow>.Invalid(path, "Step has no action.");
        }

        if (actions.Count > 1)
        {
            return Validation<StepArrow>.Invalid(
                path, $"Step has several actions ({string.Join(", ", actions.Select(a => a.Key))}); split it or check for a misspelled modifier.");
        }

        var (name, argument) = actions[0];
        var stepPath = $"{path}.{name}";
        if (!Steps.TryGet(name, out var factory))
        {
            return Validation<StepArrow>.Invalid(
                stepPath, $"Unknown step '{name}'. Known steps: {string.Join(", ", Steps.Names.Order(StringComparer.Ordinal))}.");
        }

        var when = step["when"];
        return Validation.Zip(factory(this, new StepSpec(name, step, argument, stepPath)), CheckExpression(when, $"{path}.when"))
            .Map(pair => when is null ? pair.Item1 : pair.Item1.When(context => context.IsTrue(when)));
    }

    /// <summary>Parses a pipe string (<c>a(x) | b(k=v)</c>) and compiles its stages left to right.</summary>
    public Validation<StepArrow> CompilePipe(string text, string path) =>
        PipeParser.Parse(text, path).Bind(stages =>
            Validation.All(stages.Select((stage, index) => CompileStep(stage, $"{path}|{index}")))
                .Map(arrows => AsyncKleisli.Sequence(arrows)));

    /// <summary>Every <c>${...}</c> inside <paramref name="template"/> parses and calls only known functions.</summary>
    public Validation<Unit> CheckTemplate(JsonNode? template, string path) => template switch
    {
        null => Validation.Ok(),
        JsonObject obj => Validation.Combine(obj.Select(p => CheckTemplate(p.Value, $"{path}.{p.Key}"))),
        JsonArray array => Validation.Combine(array.Select((item, i) => CheckTemplate(item, $"{path}[{i}]"))),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => CheckTemplateText(value.GetValue<string>(), path),
        _ => Validation.Ok(),
    };

    /// <summary>A bare expression or a template string parses and calls only known functions.</summary>
    public Validation<Unit> CheckExpression(JsonNode? expression, string path) => expression switch
    {
        null => Validation.Ok(),
        JsonValue value when value.GetValueKind() == JsonValueKind.String =>
            value.GetValue<string>() is var text && text.Contains("${", StringComparison.Ordinal)
                ? CheckTemplateText(text, path)
                : CheckExpressionText(text, path),
        JsonValue => Validation.Ok(),
        _ => Validation.Error(path, "Expected an expression."),
    };

    /// <summary>A required argument of a step.</summary>
    public static Validation<T> Require<T>(JsonNode? node, string path, string description)
        where T : JsonNode =>
        node is T typed ? Validation.Valid(typed) : Validation<T>.Invalid(path, $"Expected {description}.");

    private Validation<StepArrow> CompileItem(JsonNode? item, string path) => item switch
    {
        JsonObject step => CompileStep(step, path),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => CompilePipe(value.GetValue<string>(), path),
        _ => Validation<StepArrow>.Invalid(path, "Each step must be a mapping or a pipe string."),
    };

    private Validation<Unit> CheckTemplateText(string text, string path)
    {
        try
        {
            return Validation.Combine(Template.Expressions(text).Select(e => CheckExpressionText(e, path)));
        }
        catch (DslException ex)
        {
            return Validation.Error(path, ex.Message);
        }
    }

    private Validation<Unit> CheckExpressionText(string text, string path)
    {
        if (!Expr.TryParse(text, out var expr, out var error))
        {
            return Validation.Error(path, $"Invalid expression '{text}': {error}");
        }

        var unknown = expr.FunctionNames.Where(n => !Functions.Contains(n)).Order(StringComparer.Ordinal).ToList();
        var own = unknown.Count == 0
            ? Validation.Ok()
            : Validation.Error(path, $"Unknown function(s) {string.Join(", ", unknown.Select(n => $"'{n}'"))} in '{text}'.");

        // The expression strings given to filter()/mapitems() are checked like any other expression.
        return Validation.Combine(expr.LambdaSources.Select(lambda => CheckExpressionText(lambda, $"{path} (in filter/mapitems)")).Prepend(own));
    }
}
