using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Copilot;

/// <summary>
/// The <c>orchestrate</c> step: one turn of an agent that works with tools, as Copilot Studio's generative
/// orchestration does. The configured model (<c>copilot.llm</c>) gets the instructions, the conversation and the tool
/// definitions (chat completions with <c>tools</c>); every tool call it makes runs the step's <c>do:</c> program with
/// <c>call</c> = <c>{ id, name, arguments }</c>, which answers by setting <c>toolResult</c>; the result goes back to
/// the model until it writes its answer or <c>maxSteps</c> rounds are used.
/// <code>
/// - orchestrate: { instructions: "${agent.instructions}", tools: "${tools}", messages: "${history}", maxSteps: 8 }
///   do: [ run: callTool ]
///   as: turn        # { text, toolCalls: [{ id, name, arguments, result }], model, steps, finish }
/// </code>
/// <c>finish</c> is <c>stop</c> (the model answered), <c>max_steps</c>, <c>no_model</c> (no model is configured: the
/// simulator never invents which tool an agent would pick) or <c>model_unavailable</c> (it did not answer).
/// </summary>
public sealed partial class CopilotModule
{
    private const int DefaultMaxSteps = 8;

    private Validation<StepArrow> OrchestrateStep(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'messages' (and 'instructions', 'tools')")
        from _ in Validation.Combine(
            Validation.Check(fields["messages"] is not null, $"{spec.Path}.messages", "'messages' (the conversation, ending with the user's turn) is required."),
            compiler.CheckTemplate(fields, spec.Path))
        from tool in compiler.Compile(spec.Step["do"], $"{spec.Path}.do")
        select (StepArrow)(context => OrchestrateAsync(context, spec, fields, tool));

    private async ValueTask<Result<StepContext>> OrchestrateAsync(StepContext context, StepSpec spec, JsonObject fields, StepArrow tool)
    {
        var calls = new JsonArray();
        JsonObject Outcome(string finish, string? text, int steps) => new()
        {
            ["text"] = text,
            ["toolCalls"] = calls.DeepClone(),
            ["model"] = _llm is { Enabled: true } model ? model.Model : null,
            ["steps"] = steps,
            ["finish"] = finish,
        };

        if (_llm is not { Enabled: true } llm)
        {
            context.Bind(spec, Outcome("no_model", null, 0));
            return Result.Ok(context);
        }

        var messages = new JsonArray();
        if (context.RenderText(fields["instructions"]) is { Length: > 0 } instructions)
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = instructions });
        }

        foreach (var message in (context.Render(fields["messages"]) as JsonArray ?? []).OfType<JsonObject>())
        {
            messages.Add(new JsonObject { ["role"] = GraphJson.AsString(message["role"]) ?? "user", ["content"] = GraphJson.ToText(message["content"]) });
        }

        var tools = new JsonArray([.. (context.Render(fields["tools"]) as JsonArray ?? []).OfType<JsonObject>().Select(t => (JsonNode?)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = GraphJson.ToText(t["name"]),
                ["description"] = GraphJson.AsString(t["description"]) ?? string.Empty,
                ["parameters"] = t["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            },
        })]);
        var maxSteps = (int)(GraphJson.AsNumber(context.Render(fields["maxSteps"])) ?? DefaultMaxSteps);

        for (var step = 1; step <= maxSteps; step++)
        {
            // The payload is built from state first; the model is awaited with the store gate released.
            var request = (JsonArray)messages.DeepClone();
            var reply = await context.Engine.Gate.ReleasedAsync(() => llm.ChatAsync(request, tools, context.Cancellation)).ConfigureAwait(false);
            if (reply is null)
            {
                context.Bind(spec, Outcome("model_unavailable", null, step));
                return Result.Ok(context);
            }

            var requested = (reply["tool_calls"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (requested.Count == 0)
            {
                context.Bind(spec, Outcome("stop", GraphJson.AsString(reply["content"]) ?? string.Empty, step));
                return Result.Ok(context);
            }

            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = reply["content"]?.DeepClone(), ["tool_calls"] = reply["tool_calls"]!.DeepClone() });
            foreach (var requestedCall in requested)
            {
                var id = GraphJson.AsString(requestedCall["id"]) ?? $"call_{calls.Count + 1}";
                var name = GraphJson.ToText(requestedCall["function"]?["name"]);
                var call = new JsonObject { ["id"] = id, ["name"] = name, ["arguments"] = Arguments(requestedCall["function"]?["arguments"]) };
                var child = context.WithScope(context.Scope.Child().Set("call", call).Set("toolResult", null));
                var ran = await tool(child).ConfigureAwait(false);
                var result = ran.Halted is { } halt
                    ? new JsonObject { ["error"] = new JsonObject { ["status"] = (int)halt.StatusCode, ["body"] = halt.Body?.DeepClone() ?? (halt.Text is null ? null : JsonValue.Create(halt.Text)) } }
                    : child.Scope.Get("toolResult")?.DeepClone();
                call["result"] = result?.DeepClone();
                calls.Add(call);
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = id,
                    ["content"] = result is JsonValue text && text.GetValueKind() == JsonValueKind.String ? text.GetValue<string>() : GraphJson.Serialize(result),
                });
            }
        }

        context.Bind(spec, Outcome("max_steps", null, maxSteps));
        return Result.Ok(context);
    }

    // A model sends a function's arguments as JSON text; anything that is not an object becomes an empty one.
    private static JsonObject Arguments(JsonNode? raw)
    {
        if (raw is JsonObject already)
        {
            return (JsonObject)already.DeepClone();
        }

        try
        {
            return GraphJson.AsString(raw) is { Length: > 0 } text && JsonNode.Parse(text) is JsonObject parsed ? parsed : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
