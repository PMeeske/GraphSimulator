using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Parsing;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Modules.Copilot;

/// <summary>
/// Microsoft 365 Copilot APIs. The API surface (Retrieval, Search, Chat, interaction history) is declared in the
/// <c>copilot</c> YAML pack; this module only contributes the "semantic index" and "model" primitives so all business
/// logic stays in the DSL.
/// <para>Pure DSL functions (synchronous, no I/O):</para>
/// <list type="bullet">
/// <item><c>kql(item, filterExpression, mapping)</c> — KQL filter over an item (mapping: KQL property → item path)</item>
/// <item><c>rank(items, query, fields[, top])</c> — lexical relevance ranking; adds <c>_score</c> (0..1)</item>
/// <item><c>extracts(item, query, fields[, max])</c> — relevant text passages <c>[{text, relevanceScore}]</c></item>
/// <item><c>plaintext(value)</c> — HTML/itemBody to plain text</item>
/// </list>
/// <para>Async DSL steps (they call the configured OpenAI-compatible LLM, Ollama by default):</para>
/// <list type="bullet">
/// <item><c>complete: { system, user, as }</c> — chat completion; the variable is null when the LLM is disabled/unreachable</item>
/// <item><c>answer: { prompt, hits, fields, as }</c> — grounded answer <c>{text, grounded, model}</c> (LLM, else extractive)</item>
/// <item><c>orchestrate: { instructions, tools, messages, maxSteps }  do: program  as: turn</c> — an agent turn with tools
/// (generative orchestration): the model picks tools, each call runs the <c>do:</c> program (see CopilotModule.Orchestrate.cs)</item>
/// </list>
/// Model calls are steps, not functions: expressions are pure and synchronous, so an HTTP call inside one could only
/// block. Steps await the call with the store gate released (<see cref="StoreGate.ReleasedAsync{T}"/>), so other
/// simulated requests keep flowing while the model is busy.
/// </summary>
public sealed partial class CopilotModule : ISimulationModule, IDisposable
{
    private const string GroundingInstructions =
        "You are Microsoft 365 Copilot. Answer only from the numbered sources; cite them like [1]. " +
        "If the sources do not contain the answer, say you could not find it in the user's Microsoft 365 data.";

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "can", "did", "do", "does", "for", "from", "has", "have", "how", "i", "in", "is",
        "it", "me", "my", "of", "on", "or", "our", "show", "tell", "that", "the", "this", "to", "was", "we", "what", "when", "where",
        "which", "who", "why", "will", "with", "you", "your", "about", "any", "all", "find", "get", "list", "please", "give", "summarize",
    };

    private LanguageModelClient? _llm;

    public string Name => "copilot";

    public LanguageModelClient? LanguageModel => _llm;

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _llm = new LanguageModelClient(engine.Model.Section("copilot")?["llm"] as JsonObject, engine.Log);
        var functions = engine.Functions;
        functions.Register("kql", Kql);
        functions.Register("rank", Rank);
        functions.Register("extracts", Extracts);
        functions.Register("plaintext", (_, a) => JsonValue.Create(PlainText(a.ElementAtOrDefault(0))));
        engine.Steps.Register("complete", CompleteStep);
        engine.Steps.Register("answer", AnswerStep);
        engine.Steps.Register("orchestrate", OrchestrateStep);
        engine.SetFeature(this);
    }

    public void Dispose() => _llm?.Dispose();

    // kql(item, filterExpression, mapping) → bool
    private static JsonNode? Kql(Dsl.EvalContext context, JsonNode?[] a)
    {
        var expression = GraphJson.AsString(a.ElementAtOrDefault(1));
        if (string.IsNullOrWhiteSpace(expression))
        {
            return JsonValue.Create(true);
        }

        var item = a.ElementAtOrDefault(0);
        var mapping = a.ElementAtOrDefault(2) as JsonObject ?? [];
        var filter = KqlFilter.Parse(expression);
        return JsonValue.Create(filter.Matches(property =>
        {
            if (property is null)
            {
                return mapping["_text"] is { } textPath ? PlainText(Resolve(item, GraphJson.ToText(textPath))) : PlainText(item);
            }

            var path = mapping.FirstOrDefault(m => m.Key.Equals(property, StringComparison.OrdinalIgnoreCase)).Value;
            var value = path is null ? Resolve(item, property) : Resolve(item, GraphJson.ToText(path));
            return value is null ? null : PlainText(value);
        }));
    }

    // rank(items, query, fields[, top]) → items (copies) with _score, best first, score > 0
    private static JsonNode? Rank(Dsl.EvalContext context, JsonNode?[] a)
    {
        var items = a.ElementAtOrDefault(0) as JsonArray ?? [];
        var terms = Terms(GraphJson.ToText(a.ElementAtOrDefault(1)));
        var fields = Fields(a.ElementAtOrDefault(2));
        var top = (int)(GraphJson.AsNumber(a.ElementAtOrDefault(3)) ?? 25);
        var scored = new List<(JsonObject Item, double Score)>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var score = terms.Count == 0 ? 1.0 : Score(item, terms, fields);
            if (score > 0)
            {
                scored.Add((item, score));
            }
        }

        return new JsonArray([.. scored.OrderByDescending(s => s.Score).Take(top).Select(s =>
        {
            var copy = (JsonObject)s.Item.DeepClone();
            copy["_score"] = Math.Round(s.Score, 4);
            return (JsonNode?)copy;
        })]);
    }

    // extracts(item, query, fields[, max]) → [{text, relevanceScore}]
    private static JsonNode? Extracts(Dsl.EvalContext context, JsonNode?[] a)
    {
        var item = a.ElementAtOrDefault(0);
        var terms = Terms(GraphJson.ToText(a.ElementAtOrDefault(1)));
        var fields = Fields(a.ElementAtOrDefault(2));
        var max = (int)(GraphJson.AsNumber(a.ElementAtOrDefault(3)) ?? 3);
        var passages = new List<(string Text, double Score)>();
        foreach (var (field, _) in fields)
        {
            foreach (var sentence in Sentences(PlainText(Resolve(item, field))))
            {
                var words = Words(sentence);
                var hits = terms.Count(t => words.Contains(t));
                var score = terms.Count == 0 ? 0.5 : (double)hits / terms.Count;
                if (score > 0)
                {
                    passages.Add((sentence, score));
                }
            }
        }

        return new JsonArray([.. passages
            .OrderByDescending(p => p.Score)
            .DistinctBy(p => p.Text)
            .Take(max)
            .Select(p => (JsonNode?)new JsonObject { ["text"] = p.Text, ["relevanceScore"] = Math.Round(p.Score, 4) })]);
    }

    // complete: { system, user, as } → assistant text, or null when the LLM is disabled or unreachable
    private Validation<StepArrow> CompleteStep(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'user' (and optionally 'system')")
        from _ in Validation.Combine(
            Validation.Check(fields["user"] is not null, $"{spec.Path}.user", "'user' (the prompt) is required."),
            compiler.CheckTemplate(fields, spec.Path))
        select (StepArrow)(context => CompleteStepAsync(context, spec, fields));

    private async ValueTask<Result<StepContext>> CompleteStepAsync(StepContext context, StepSpec spec, JsonObject fields)
    {
        // Everything is rendered from state before the gate is released; the model call only sees strings.
        List<(string Role, string Content)> messages = [];
        if (fields["system"] is { } system)
        {
            messages.Add(("system", context.RenderText(system)));
        }

        messages.Add(("user", context.RenderText(fields["user"])));
        var text = await AskAsync(context, messages).ConfigureAwait(false);
        context.Bind(spec, text is null ? null : JsonValue.Create(text));
        return Result.Ok(context);
    }

    // answer: { prompt, hits, fields, as } → {text, grounded, model}: grounded LLM answer over the numbered hits, else extractive
    private Validation<StepArrow> AnswerStep(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'prompt', 'hits' and 'fields'")
        from _ in Validation.Combine(
            Validation.Check(fields["prompt"] is not null, $"{spec.Path}.prompt", "'prompt' is required."),
            Validation.Check(fields["hits"] is not null, $"{spec.Path}.hits", "'hits' (ranked items) is required."),
            compiler.CheckTemplate(fields, spec.Path))
        select (StepArrow)(context => AnswerStepAsync(context, spec, fields));

    private async ValueTask<Result<StepContext>> AnswerStepAsync(StepContext context, StepSpec spec, JsonObject fields)
    {
        var prompt = context.RenderText(fields["prompt"]);
        var hits = (context.Render(fields["hits"]) as JsonArray ?? []).OfType<JsonObject>().ToList();
        var paths = Fields(context.Render(fields["fields"]));
        JsonObject? answer = null;
        if (_llm is { Enabled: true } llm)
        {
            var text = await AskAsync(context, [("system", GroundingInstructions), ("user", $"Sources:\n{Sources(hits, paths)}\nQuestion: {prompt}")])
                .ConfigureAwait(false);
            if (text is not null)
            {
                answer = new JsonObject { ["text"] = text, ["grounded"] = hits.Count > 0, ["model"] = llm.Model };
            }
        }

        context.Bind(spec, answer ?? Extractive(prompt, hits, paths));
        return Result.Ok(context);
    }

    /// <summary>Awaits the model with the store gate released; null when disabled, unreachable or timed out.</summary>
    private ValueTask<string?> AskAsync(StepContext context, IReadOnlyList<(string Role, string Content)> messages) =>
        _llm is { Enabled: true } llm
            ? context.Engine.Gate.ReleasedAsync(() => llm.CompleteAsync(messages, context.Cancellation))
            : new((string?)null);

    private static string Sources(List<JsonObject> hits, List<(string Path, double Weight)> fields)
    {
        var sources = new StringBuilder();
        var index = 1;
        foreach (var hit in hits.Take(8))
        {
            var title = Title(hit) ?? $"item {index}";
            var body = string.Join(" ", fields.Select(f => PlainText(Resolve(hit, f.Path))).Where(t => t.Length > 0));
            sources.Append(CultureInfo.InvariantCulture, $"[{index++}] {title}: {Truncate(body, 1200)}\n");
        }

        return sources.ToString();
    }

    /// <summary>Deterministic answer without a model: the best supporting passage per hit, cited.</summary>
    private static JsonObject Extractive(string prompt, List<JsonObject> hits, List<(string Path, double Weight)> fields)
    {
        if (hits.Count == 0)
        {
            return new JsonObject
            {
                ["text"] = "I couldn't find anything relevant to that in your Microsoft 365 data.",
                ["grounded"] = false,
                ["model"] = "extractive",
            };
        }

        var terms = Terms(prompt);
        var builder = new StringBuilder("Here is what I found in your Microsoft 365 data:");
        var index = 1;
        foreach (var hit in hits.Take(5))
        {
            var title = Title(hit) ?? "item";

            // Best supporting passage: most query terms, then most specific (numbers/dates), never just the title.
            var best = fields.SelectMany(f => Sentences(PlainText(Resolve(hit, f.Path))))
                .Where(s => !string.Equals(s.Trim(), title, StringComparison.OrdinalIgnoreCase))
                .Select(s => (Text: s, Hits: terms.Count(t => Words(s).Contains(t)), Digits: s.Count(char.IsDigit)))
                .Where(s => s.Hits > 0)
                .OrderByDescending(s => s.Hits)
                .ThenByDescending(s => s.Digits)
                .Select(s => s.Text)
                .FirstOrDefault();
            builder.Append(CultureInfo.InvariantCulture, $"\n- {title}{(best is null ? string.Empty : $": {Truncate(best, 240)}")} [{index++}]");
        }

        return new JsonObject { ["text"] = builder.ToString(), ["grounded"] = true, ["model"] = "extractive" };
    }

    private static string? Title(JsonObject hit) =>
        GraphJson.AsString(hit["name"]) ?? GraphJson.AsString(hit["subject"]) ?? GraphJson.AsString(hit["displayName"]) ?? GraphJson.AsString(hit["title"]);

    private static double Score(JsonObject item, List<string> terms, List<(string Path, double Weight)> fields)
    {
        double score = 0, maxScore = 0;
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, weight) in fields)
        {
            var words = Words(PlainText(Resolve(item, path)));
            foreach (var term in terms)
            {
                maxScore += weight;
                var tf = words.Count(w => w == term || (term.Length > 3 && w.StartsWith(term, StringComparison.Ordinal)));
                if (tf > 0)
                {
                    matched.Add(term);
                    score += weight * Math.Min(1.0, 0.6 + (0.2 * Math.Log(tf + 1)));
                }
            }
        }

        if (matched.Count == 0 || maxScore == 0)
        {
            return 0;
        }

        var coverage = (double)matched.Count / terms.Count;
        return Math.Min(1.0, (0.5 * coverage) + (0.5 * Math.Min(1.0, score / (maxScore / fields.Count))));
    }

    private static List<(string Path, double Weight)> Fields(JsonNode? node)
    {
        var raw = node is JsonArray array ? array.Select(GraphJson.ToText) : GraphJson.ToText(node).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = raw.Select(f =>
        {
            var parts = f.Split('^');
            return (parts[0], parts.Length > 1 && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var w) ? w : 1.0);
        }).ToList();
        return result.Count == 0 ? [("name", 2.0), ("subject", 2.0), ("displayName", 2.0), ("body", 1.0), ("_content", 1.0)] : result;
    }

    private static JsonNode? Resolve(JsonNode? item, string path) =>
        path.Length == 0 ? item : ODataValues.Resolve(item, GraphJson.SplitPath(path));

    private static List<string> Terms(string text) => [.. Words(text).Where(w => w.Length > 1 && !StopWords.Contains(w)).Distinct()];

    private static List<string> Words(string text) => [.. WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value)];

    private static IEnumerable<string> Sentences(string text) =>
        SentencePattern().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0);

    public static string PlainText(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonObject obj when obj["content"] is { } content => PlainText(content),
        JsonObject obj => string.Join(" ", obj.Where(p => !GraphJson.IsHidden(p.Key) && !p.Key.StartsWith('@')).Select(p => PlainText(p.Value)).Where(t => t.Length > 0)),
        JsonArray array => string.Join(" ", array.Select(PlainText).Where(t => t.Length > 0)),
        _ => WebUtility.HtmlDecode(TagPattern().Replace(GraphJson.ToText(value), " ")).Trim(),
    };

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"(?<=[.!?])\s+|\n+")]
    private static partial Regex SentencePattern();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagPattern();
}
