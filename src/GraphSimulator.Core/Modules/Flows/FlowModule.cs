using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Flows;

/// <summary>
/// Power Automate cloud flows: runs a workflow definition (Workflow Definition Language, the format of a Dataverse
/// <c>workflow.clientdata</c>) the way the Logic Apps engine does, for the action types flows of agents use.
/// <para>DSL surface:</para>
/// <list type="bullet">
/// <item><c>flowerrors(clientdata)</c> — function: what template validation refuses when a flow is saved or turned on
/// (<c>[{action, code, message}]</c>; empty when the definition is valid)</item>
/// <item><c>flow: { definition, triggerBody, triggerHeaders, timeScale }  do: program  as: run</c> — step: one run of a
/// flow with a request trigger. Every connector operation (<c>OpenApiConnection</c>) runs the <c>do:</c> program with
/// <c>action</c> = <c>{ name, operationId, apiId, connectionName, connectionReference, parameters, authentication }</c>;
/// the program answers by setting <c>actionResult</c> = <c>{ statusCode, headers, body }</c> or by halting with a
/// response. The step binds <c>{ status, response, actions, error, waitedSeconds }</c>.</item>
/// </list>
/// Supported actions: InitializeVariable, SetVariable, IncrementVariable, AppendToStringVariable, AppendToArrayVariable,
/// Compose, OpenApiConnection, Wait, Until, If, Scope, Foreach, Response, Terminate. Any other type fails its action with
/// <c>NotImplemented</c>, so a gap of the simulator is never mistaken for a result. <c>runAfter</c> decides order and
/// skipping; a <c>Wait</c> is awaited with the store gate released (other requests are served meanwhile) and may be
/// shortened with <c>timeScale</c> (limits such as an Until timeout are measured in unscaled flow time).
/// </summary>
public sealed class FlowModule : ISimulationModule
{
    public string Name => "flows";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Functions.Register("flowerrors", (_, a) => FlowDefinition.Errors(a.ElementAtOrDefault(0)));
        engine.Steps.Register("flow", FlowStep);
    }

    private static Validation<StepArrow> FlowStep(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'definition'")
        from _ in Validation.Combine(
            Validation.Check(fields["definition"] is not null, spec.Path, "'definition' is required."),
            compiler.CheckTemplate(fields, spec.Path))
        from body in compiler.Compile(spec.Step["do"], $"{spec.Path}.do")
        select (StepArrow)(context => RunAsync(context, spec, fields, body));

    private static async ValueTask<Result<StepContext>> RunAsync(StepContext context, StepSpec spec, JsonObject fields, StepArrow connector)
    {
        var (definition, references) = FlowDefinition.From(context.Render(fields["definition"]));
        var trigger = new JsonObject
        {
            ["headers"] = context.Render(fields["triggerHeaders"]) as JsonObject ?? [],
            ["body"] = context.Render(fields["triggerBody"]),
        };
        var scale = GraphJson.AsNumber(context.Render(fields["timeScale"])) ?? 1;
        var run = new FlowRun(context, connector, references, trigger, scale is > 0 and <= 1 ? scale : 1);
        JsonObject outcome;
        if (definition?["actions"] is not JsonObject actions)
        {
            outcome = new JsonObject
            {
                ["status"] = "Failed",
                ["error"] = new JsonObject { ["code"] = "InvalidTemplate", ["message"] = "The workflow has no definition with actions." },
            };
        }
        else
        {
            var status = await run.RunActionsAsync(actions).ConfigureAwait(false);
            outcome = new JsonObject
            {
                ["status"] = run.Terminated ?? status,
                ["response"] = run.Response?.DeepClone(),
                ["actions"] = run.Results.DeepClone(),
                ["error"] = (run.Terminated ?? status) == "Failed" ? run.LastError?.DeepClone() : null,
                ["waitedSeconds"] = Math.Round(run.Waited.TotalSeconds, 3),
            };
        }

        context.Bind(spec, outcome);
        return Result.Ok(context);
    }
}

/// <summary>Reads a flow's <c>clientdata</c> and checks its expressions.</summary>
public static class FlowDefinition
{
    /// <summary>The definition and the connection references of a clientdata document (JSON text or object).</summary>
    public static (JsonObject? Definition, JsonObject References) From(JsonNode? clientData)
    {
        var root = clientData;
        if (root is JsonValue text && text.GetValueKind() == JsonValueKind.String)
        {
            try
            {
                root = JsonNode.Parse(text.GetValue<string>());
            }
            catch (JsonException)
            {
                root = null;
            }
        }

        var properties = root?["properties"] as JsonObject ?? root as JsonObject;
        var definition = properties?["definition"] as JsonObject ?? (properties?["actions"] is JsonObject ? properties : null);
        return (definition, properties?["connectionReferences"] as JsonObject ?? []);
    }

    /// <summary>Template validation: every expression of every action parses and calls known functions.</summary>
    public static JsonArray Errors(JsonNode? clientData)
    {
        var errors = new JsonArray();
        var (definition, _) = From(clientData);
        if (definition is null)
        {
            errors.Add(new JsonObject { ["action"] = null, ["code"] = "InvalidTemplate", ["message"] = "The template validation failed: the workflow has no definition." });
            return errors;
        }

        Collect(definition["actions"] as JsonObject, errors);
        return errors;
    }

    private static void Collect(JsonObject? actions, JsonArray errors)
    {
        foreach (var (name, node) in actions ?? [])
        {
            if (node is not JsonObject action)
            {
                continue;
            }

            foreach (var part in new[] { "inputs", "expression", "foreach" })
            {
                foreach (var expression in WorkflowExpression.ExpressionsIn(action[part]))
                {
                    try
                    {
                        WorkflowExpression.Parse(expression);
                    }
                    catch (WorkflowExpressionException ex)
                    {
                        errors.Add(new JsonObject
                        {
                            ["action"] = name,
                            ["code"] = "InvalidTemplate",
                            ["message"] = $"The template validation failed: 'The template action '{name}' is not valid: \"{ex.Message}\".'.",
                        });
                    }
                }
            }

            Collect(action["actions"] as JsonObject, errors);
            Collect(action["else"]?["actions"] as JsonObject, errors);
        }
    }
}

/// <summary>One run: variables, action results, the response and the flow time spent waiting.</summary>
internal sealed class FlowRun(StepContext context, StepArrow connector, JsonObject references, JsonObject trigger, double timeScale) : IWorkflowScope
{
    private const int DefaultUntilCount = 60;
    private static readonly TimeSpan DefaultUntilTimeout = TimeSpan.FromHours(1);

    private readonly Dictionary<string, JsonNode?> _variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonNode?> _outputs = new(StringComparer.OrdinalIgnoreCase);

    // Wall-clock time spent inside Wait actions (what the waits asked for, times timeScale).
    private TimeSpan _realTimeInWaits;

    public JsonObject Results { get; } = [];

    public JsonObject? Response { get; private set; }

    /// <summary>The most recent failed action; the run's error when the run itself fails.</summary>
    public JsonObject? LastError { get; private set; }

    /// <summary>Set by a Terminate action: the run status it asked for.</summary>
    public string? Terminated { get; private set; }

    /// <summary>Flow time spent in Wait actions (unscaled).</summary>
    public TimeSpan Waited { get; private set; }

    public DateTimeOffset Now => context.Engine.Now;

    public JsonNode? TriggerOutputs => trigger;

    public JsonNode? CurrentItem { get; private set; }

    public bool TryGetVariable(string name, out JsonNode? value) => _variables.TryGetValue(name, out value);

    public JsonNode? ActionOutputs(string name) => _outputs.GetValueOrDefault(name);

    public JsonNode? Parameter(string name) => null;

    public Guid NewGuid() => Guid.NewGuid();

    /// <summary>Runs a block of actions in <c>runAfter</c> order and returns its status (Succeeded or Failed).</summary>
    public async ValueTask<string> RunActionsAsync(JsonObject actions)
    {
        var status = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = actions.Where(p => p.Value is JsonObject).Select(p => p.Key).ToList();
        while (pending.Count > 0 && Terminated is null)
        {
            var name = pending.FirstOrDefault(n => RunAfter(actions[n]!).All(p => status.ContainsKey(p.Key) || !actions.ContainsKey(p.Key)));
            if (name is null)
            {
                // A cycle or a reference to an action that does not exist: nothing can run any more.
                foreach (var stuck in pending)
                {
                    status[stuck] = Record(stuck, "Failed", "InvalidTemplate", $"The 'runAfter' of action '{stuck}' can never be satisfied.");
                }

                break;
            }

            pending.Remove(name);
            var action = (JsonObject)actions[name]!;
            var allowed = RunAfter(action).All(p => !status.TryGetValue(p.Key, out var previous) || p.Value.Contains(previous, StringComparer.OrdinalIgnoreCase));
            status[name] = allowed
                ? await RunActionAsync(name, action).ConfigureAwait(false)
                : Record(name, "Skipped", "ActionSkipped", "The action was skipped because its 'runAfter' conditions were not met.");
        }

        // Like the Logic Apps engine: the block's status is that of its last actions; a skipped one counts as its predecessors.
        var successors = actions.Where(p => p.Value is JsonObject).SelectMany(p => RunAfter(p.Value!).Select(r => r.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leaves = new Stack<string>(status.Keys.Where(n => !successors.Contains(n)));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (leaves.TryPop(out var leaf))
        {
            if (!seen.Add(leaf) || !status.TryGetValue(leaf, out var result))
            {
                continue;
            }

            if (result is "Failed" or "TimedOut")
            {
                return "Failed";
            }

            if (result == "Skipped")
            {
                foreach (var (previous, _) in RunAfter(actions[leaf]!))
                {
                    leaves.Push(previous);
                }
            }
        }

        return "Succeeded";
    }

    private static Dictionary<string, List<string>> RunAfter(JsonNode action) =>
        (action["runAfter"] as JsonObject ?? []).ToDictionary(
            p => p.Key,
            p => (p.Value as JsonArray ?? []).Select(GraphJson.ToText).ToList(),
            StringComparer.OrdinalIgnoreCase);

    private async ValueTask<string> RunActionAsync(string name, JsonObject action)
    {
        var type = GraphJson.AsString(action["type"]) ?? string.Empty;
        try
        {
            switch (type.ToUpperInvariant())
            {
                case "INITIALIZEVARIABLE":
                    foreach (var variable in (Inputs(action)["variables"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        _variables[GraphJson.ToText(variable["name"])] = variable["value"]?.DeepClone();
                    }

                    return Record(name, "Succeeded");
                case "SETVARIABLE":
                case "INCREMENTVARIABLE":
                case "APPENDTOSTRINGVARIABLE":
                case "APPENDTOARRAYVARIABLE":
                    return SetVariable(name, type.ToUpperInvariant(), Inputs(action));
                case "COMPOSE":
                    return Record(name, "Succeeded", outputs: WorkflowExpression.Render(action["inputs"], this));
                case "OPENAPICONNECTION":
                    return await ConnectorAsync(name, Inputs(action)).ConfigureAwait(false);
                case "WAIT":
                    await WaitAsync(Interval(Inputs(action)["interval"] as JsonObject)).ConfigureAwait(false);
                    return Record(name, "Succeeded");
                case "UNTIL":
                    return await UntilAsync(name, action).ConfigureAwait(false);
                case "IF":
                    var branch = Truth(WorkflowExpression.Render(action["expression"], this)) ? action["actions"] as JsonObject : action["else"]?["actions"] as JsonObject;
                    return Record(name, branch is null ? "Succeeded" : await RunActionsAsync(branch).ConfigureAwait(false));
                case "SCOPE":
                    return Record(name, action["actions"] is JsonObject inner ? await RunActionsAsync(inner).ConfigureAwait(false) : "Succeeded");
                case "FOREACH":
                    return await ForEachAsync(name, action).ConfigureAwait(false);
                case "RESPONSE":
                    var answer = Inputs(action);
                    answer.Remove("schema");
                    Response ??= answer;
                    return Record(name, "Succeeded", outputs: answer.DeepClone());
                case "TERMINATE":
                    Terminated = GraphJson.AsString(Inputs(action)["runStatus"]) ?? "Succeeded";
                    return Record(name, "Succeeded");
                default:
                    return Record(name, "Failed", "NotImplemented", $"The simulator does not run actions of type '{type}'.");
            }
        }
        catch (WorkflowExpressionException ex)
        {
            return Record(name, "Failed", "InvalidTemplate", $"Unable to process template language expressions in action '{name}' inputs: '{ex.Message}'.");
        }
    }

    private JsonObject Inputs(JsonObject action) => WorkflowExpression.Render(action["inputs"], this) as JsonObject ?? [];

    private string SetVariable(string name, string type, JsonObject inputs)
    {
        var variable = GraphJson.ToText(inputs["name"]);
        if (!_variables.TryGetValue(variable, out var current))
        {
            return Record(name, "Failed", "InvalidTemplate", $"The variable '{variable}' is not initialized.");
        }

        _variables[variable] = type switch
        {
            "INCREMENTVARIABLE" => JsonValue.Create((GraphJson.AsNumber(current) ?? 0) + (GraphJson.AsNumber(inputs["value"]) ?? 1)),
            "APPENDTOSTRINGVARIABLE" => JsonValue.Create(WorkflowExpression.Text(current) + WorkflowExpression.Text(inputs["value"])),
            "APPENDTOARRAYVARIABLE" => new JsonArray([.. (current as JsonArray ?? []).Select(x => x?.DeepClone()), inputs["value"]?.DeepClone()]),
            _ => inputs["value"]?.DeepClone(),
        };
        return Record(name, "Succeeded");
    }

    // One operation of a connector: the `do:` program plays the connector runtime for it.
    private async ValueTask<string> ConnectorAsync(string name, JsonObject inputs)
    {
        var host = inputs["host"] as JsonObject ?? [];
        var connectionName = GraphJson.AsString(host["connectionName"]);
        var call = new JsonObject
        {
            ["name"] = name,
            ["operationId"] = GraphJson.AsString(host["operationId"]),
            ["apiId"] = GraphJson.AsString(host["apiId"]),
            ["connectionName"] = connectionName,
            ["connectionReference"] = connectionName is null ? null : references[connectionName]?.DeepClone(),
            ["parameters"] = inputs["parameters"]?.DeepClone() ?? new JsonObject(),
            ["authentication"] = inputs["authentication"]?.DeepClone(),
        };
        var child = context.WithScope(context.Scope.Child().Set("action", call).Set("actionResult", null));
        var result = await connector(child).ConfigureAwait(false);
        JsonObject outputs;
        if (result.Halted is { } halt)
        {
            var headers = new JsonObject();
            foreach (var (header, value) in halt.Headers)
            {
                headers[header] = value;
            }

            outputs = new JsonObject
            {
                ["statusCode"] = (int)halt.StatusCode,
                ["headers"] = headers,
                ["body"] = halt.Body?.DeepClone() ?? (halt.Text is null ? null : JsonValue.Create(halt.Text)),
            };
        }
        else if (child.Scope.Get("actionResult") is JsonObject answered)
        {
            outputs = (JsonObject)answered.DeepClone();
        }
        else
        {
            return Record(name, "Failed", "NotImplemented", $"The simulator has no connector operation '{call["operationId"]}' of '{call["apiId"]}'.");
        }

        var statusCode = (int)(GraphJson.AsNumber(outputs["statusCode"]) ?? 200);
        return statusCode is >= 200 and < 400
            ? Record(name, "Succeeded", outputs: outputs)
            : Record(name, "Failed", statusCode.ToString(CultureInfo.InvariantCulture), $"The connector operation '{call["operationId"]}' answered {statusCode}.", outputs);
    }

    private async ValueTask<string> UntilAsync(string name, JsonObject action)
    {
        var limit = action["limit"] as JsonObject;
        var count = (int)(GraphJson.AsNumber(limit?["count"]) ?? DefaultUntilCount);
        var timeout = Duration(GraphJson.AsString(limit?["timeout"])) ?? DefaultUntilTimeout;
        var started = Waited;
        var startedInWaits = _realTimeInWaits;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var iterations = 0;
        var last = "Succeeded";
        while (Terminated is null)
        {
            last = action["actions"] is JsonObject inner ? await RunActionsAsync(inner).ConfigureAwait(false) : "Succeeded";
            iterations++;
            if (Truth(WorkflowExpression.Render(action["expression"], this)))
            {
                break;
            }

            // Flow time: what the Wait actions asked for plus what the other actions really took (the real time
            // spent inside the waits is already counted by what they asked for).
            var work = clock.Elapsed - (_realTimeInWaits - startedInWaits);
            if (iterations >= count || (Waited - started) + (work > TimeSpan.Zero ? work : TimeSpan.Zero) >= timeout)
            {
                break;
            }
        }

        Results[name] = new JsonObject { ["status"] = last, ["iterations"] = iterations };
        _outputs[name] = new JsonObject();
        return last;
    }

    private async ValueTask<string> ForEachAsync(string name, JsonObject action)
    {
        var items = WorkflowExpression.Render(action["foreach"], this) as JsonArray ?? [];
        var outer = CurrentItem;
        var status = "Succeeded";
        foreach (var item in items.ToList())
        {
            CurrentItem = item;
            if (action["actions"] is JsonObject inner && await RunActionsAsync(inner).ConfigureAwait(false) == "Failed")
            {
                status = "Failed";
            }
        }

        CurrentItem = outer;
        return Record(name, status);
    }

    private async ValueTask WaitAsync(TimeSpan interval)
    {
        Waited += interval;
        var real = TimeSpan.FromMilliseconds(Math.Max(1, interval.TotalMilliseconds * timeScale));
        var cancellation = context.Cancellation;
        var clock = context.Engine.Clock;
        var spent = System.Diagnostics.Stopwatch.StartNew();
        await context.Engine.Gate.ReleasedAsync(async () =>
        {
            await Task.Delay(real, clock, cancellation).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        _realTimeInWaits += spent.Elapsed;
    }

    private static TimeSpan Interval(JsonObject? interval)
    {
        var count = GraphJson.AsNumber(interval?["count"]) ?? 0;
        return (GraphJson.AsString(interval?["unit"]) ?? "Second").ToUpperInvariant() switch
        {
            "MINUTE" => TimeSpan.FromMinutes(count),
            "HOUR" => TimeSpan.FromHours(count),
            "DAY" => TimeSpan.FromDays(count),
            "WEEK" => TimeSpan.FromDays(count * 7),
            _ => TimeSpan.FromSeconds(count),
        };
    }

    private static TimeSpan? Duration(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
        {
            return null;
        }

        try
        {
            return XmlConvert.ToTimeSpan(iso);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool Truth(JsonNode? value) => value switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => bool.TryParse(v.GetValue<string>(), out var parsed) && parsed,
        _ => false,
    };

    private string Record(string name, string status, string? code = null, string? message = null, JsonNode? outputs = null)
    {
        var entry = new JsonObject { ["status"] = status };
        if (code is not null)
        {
            entry["code"] = code;
            entry["error"] = new JsonObject { ["code"] = code, ["message"] = message };
            if (status == "Failed")
            {
                LastError = new JsonObject { ["action"] = name, ["code"] = code, ["message"] = message };
            }
        }

        if (outputs is not null)
        {
            entry["outputs"] = outputs.DeepClone();
            _outputs[name] = outputs.DeepClone();
        }
        else
        {
            _outputs[name] = new JsonObject();
        }

        Results[name] = entry;
        return status;
    }
}
