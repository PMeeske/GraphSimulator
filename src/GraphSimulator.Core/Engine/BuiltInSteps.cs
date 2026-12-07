using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core;

/// <summary>
/// Built-in DSL steps. Each factory validates its arguments at load time and returns an async Kleisli arrow.
/// Arrows continue with <c>Result.Ok(context)</c> or halt with a response (error, <c>respond</c>, <c>return</c>).
/// Pure steps complete synchronously (<see cref="Sync"/>); steps that reach entity hooks or nested requests await them.
/// </summary>
internal static class BuiltInSteps
{
    private const int MaxRunDepth = 32;

    // Recursion depth of `run` along the current logical call flow. AsyncLocal, not [ThreadStatic]: continuations
    // after an await may resume on another thread, and concurrent requests must not share a counter.
    private static readonly AsyncLocal<int> RunDepth = new();

    public static void Register(StepRegistry registry)
    {
        registry.Register("let", Let);
        registry.Register("assign", Assign);
        registry.Register("set", Set);
        registry.Register("unset", Unset);
        registry.Register("validate", Validate);
        registry.Register("fail", Fail);
        registry.Register("respond", Respond);
        registry.Register("return", Return);
        registry.Register("create", Create);
        registry.Register("update", Update);
        registry.Register("delete", Delete);
        registry.Register("foreach", ForEach);
        registry.Register("if", If);
        registry.Register("log", Log);
        registry.Register("request", Request);
        registry.Register("run", Run);
        registry.Register("ignoreQuery", IgnoreQuery);
    }

    // ignoreQuery: count | [count, ...] — the response ignores these system query options for this request, as the
    // service does in documented cases (e.g. ?$count=true on directory objects without ConsistencyLevel: eventual).
    private static Validation<StepArrow> IgnoreQuery(StepProgramCompiler compiler, StepSpec spec)
    {
        static string Bare(string name) => name.StartsWith("${", StringComparison.Ordinal) && name.EndsWith('}') ? name[2..^1].Trim() : name;
        var names = (spec.Argument is JsonArray array ? array.Select(GraphJson.ToText) : [GraphJson.ToText(spec.Argument)])
            .Select(Bare).Select(n => n.TrimStart('$')).ToList();
        return Validation.Check(names.Count > 0 && names.All(n => n is "count" or "select" or "filter" or "orderby" or "top" or "skip" or "search" or "expand"),
                spec.Path, "Expected a system query option name (count, select, filter, orderby, top, skip, search, expand) or a list of them.")
            .Map(_ => Sync(context =>
            {
                foreach (var name in names)
                {
                    context.Operation.IgnoreQueryOption(name);
                }

                return Continue(context);
            }));
    }

    /// <summary>Lifts a step without I/O; it completes synchronously.</summary>
    private static StepArrow Sync(Func<StepContext, Result<StepContext>> arrow) => AsyncKleisli.Lift(arrow);

    private static Result<StepContext> Continue(StepContext context) => Result.Ok(context);

    // run: programName — Kleisli composition with a named program from `programs:`; shares the scope,
    // so the callee sees and may define variables; a halt inside the callee halts the caller.
    private static Validation<StepArrow> Run(StepProgramCompiler compiler, StepSpec spec)
    {
        // Pipe form `run(deliverMail)` arrives as the template "${deliverMail}": a bare identifier is the program name.
        var name = GraphJson.AsString(spec.Argument) is { } raw && raw.StartsWith("${", StringComparison.Ordinal) && raw.EndsWith('}') &&
                   raw[2..^1].All(c => char.IsLetterOrDigit(c) || c == '_')
            ? raw[2..^1]
            : GraphJson.AsString(spec.Argument);
        return
            from _ in Validation.Combine(
                Validation.Check(name is { Length: > 0 } && !name.Contains("${", StringComparison.Ordinal), spec.Path, "'run' takes a literal program name."),
                Validation.Check(name is null || compiler.Library(name) is not null, spec.Path, $"Unknown program '{name}'. Declare it under 'programs:'."))
            select (StepArrow)(context => RunNamedAsync(context, compiler, name!));
    }

    private static async ValueTask<Result<StepContext>> RunNamedAsync(StepContext context, StepProgramCompiler compiler, string name)
    {
        if (RunDepth.Value >= MaxRunDepth)
        {
            return Result.Halt<StepContext>(GraphResult.Error(HttpStatusCode.InternalServerError, "generalException", $"Program recursion limit reached in '{name}'."));
        }

        var arrow = context.Engine.Programs.GetOrCompile(compiler.Library(name), $"programs.{name}");
        RunDepth.Value++;
        try
        {
            return await arrow(context).ConfigureAwait(false);
        }
        finally
        {
            RunDepth.Value--;
        }
    }

    // let: { name: template, ... }
    private static Validation<StepArrow> Let(StepProgramCompiler compiler, StepSpec spec) =>
        from map in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping of variable names to values")
        from _ in compiler.CheckTemplate(map, spec.Path)
        select Sync(context =>
        {
            foreach (var (name, template) in map)
            {
                context.Scope.Set(name, context.Render(template));
            }

            return Continue(context);
        });

    // assign: { name: template } — updates the nearest enclosing variable (accumulators across foreach/if)
    private static Validation<StepArrow> Assign(StepProgramCompiler compiler, StepSpec spec) =>
        from map in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping of variable names to values")
        from _ in compiler.CheckTemplate(map, spec.Path)
        select Sync(context =>
        {
            foreach (var (name, template) in map)
            {
                context.Scope.Assign(name, context.Render(template));
            }

            return Continue(context);
        });

    // set: { path: template } on `item`, or on the object selected by `on:`
    private static Validation<StepArrow> Set(StepProgramCompiler compiler, StepSpec spec) =>
        from map in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping of property paths to values")
        from _ in Validation.Combine(compiler.CheckTemplate(map, spec.Path), compiler.CheckExpression(spec.Step["on"], $"{spec.Path}.on"))
        select Sync(context =>
        {
            var target = Target(context, spec.Step);
            foreach (var (path, template) in map)
            {
                GraphJson.SetPath(target, path, context.Render(template));
            }

            return Continue(context);
        });

    // unset: path | [paths]
    private static Validation<StepArrow> Unset(StepProgramCompiler compiler, StepSpec spec)
    {
        // Pipe form `unset(passwordProfile)` arrives as "${passwordProfile}": the bare path inside is the target.
        static string Bare(string path) => path.StartsWith("${", StringComparison.Ordinal) && path.EndsWith('}') ? path[2..^1].Trim() : path;
        var paths = (spec.Argument is JsonArray array ? array.Select(GraphJson.ToText).ToList() : [GraphJson.ToText(spec.Argument)]).Select(Bare).ToList();
        return Validation.Check(paths.All(p => p.Length > 0), spec.Path, "Expected a property path or a list of paths.")
            .Map(_ => Sync(context =>
            {
                var target = Target(context, spec.Step);
                foreach (var path in paths)
                {
                    var parts = GraphJson.SplitPath(path);
                    var parent = parts.Length == 1 ? target : Parsing.ODataValues.Resolve(target, parts[..^1]) as JsonObject;
                    parent?.Remove(parts[^1]);
                }

                return Continue(context);
            }));
    }

    // validate: expr   (+ status/code/message)
    private static Validation<StepArrow> Validate(StepProgramCompiler compiler, StepSpec spec) =>
        from _ in Validation.Combine(
            Validation.Check(spec.Argument is not null, spec.Path, "Expected a condition."),
            compiler.CheckExpression(spec.Argument, spec.Path),
            CheckErrorFields(compiler, spec.Step, spec.Path))
        select Sync(context =>
            context.IsTrue(spec.Argument)
                ? Continue(context)
                : Result.Halt<StepContext>(Error(context, spec.Step, HttpStatusCode.BadRequest, "BadRequest", $"Validation failed: {GraphJson.ToText(spec.Argument)}")));

    // fail: { status, code, message } or step-level status/code/message
    private static Validation<StepArrow> Fail(StepProgramCompiler compiler, StepSpec spec)
    {
        var fields = spec.Argument as JsonObject ?? spec.Step;
        return CheckErrorFields(compiler, fields, spec.Path).Map(_ => Sync(context =>
            Result.Halt<StepContext>(Error(context, fields, HttpStatusCode.BadRequest, "BadRequest", "The request failed a simulation rule."))));
    }

    // respond: { status, body, headers, contentType }
    private static Validation<StepArrow> Respond(StepProgramCompiler compiler, StepSpec spec)
    {
        var fields = spec.Argument as JsonObject ?? [];
        return compiler.CheckTemplate(fields, spec.Path).Map(_ => Sync(context =>
        {
            // Pipe form keeps `status` as a step modifier: respond(status=201, body=x).
            var status = (HttpStatusCode)(int)(GraphJson.AsNumber(context.Render(fields["status"] ?? spec.Step["status"])) ?? 200);
            var body = fields.TryGetPropertyValue("body", out var bodyTemplate) ? GraphJson.StripHidden(context.Render(bodyTemplate)) : null;
            var result = GraphJson.AsString(context.Render(fields["contentType"])) is { } contentType
                ? GraphResult.Content(status, GraphJson.ToText(body), contentType)
                : GraphResult.Json(status, body);
            foreach (var (name, value) in context.Render(fields["headers"]) as JsonObject ?? [])
            {
                result.WithHeader(name, GraphJson.ToText(value));
            }

            return Result.Halt<StepContext>(result);
        }));
    }

    // return: template → 200 with the value (non-objects are wrapped as { value: ... })
    private static Validation<StepArrow> Return(StepProgramCompiler compiler, StepSpec spec) =>
        compiler.CheckTemplate(spec.Argument, spec.Path).Map(_ => Sync(context =>
        {
            var value = GraphJson.StripHidden(context.Render(spec.Argument));
            return Result.Halt<StepContext>(GraphResult.Ok(value as JsonObject ?? new JsonObject { ["value"] = value }));
        }));

    // create: { in: '/api/path', value: {...}, trusted: true }  as: name — runs the type's and resource's hooks
    private static Validation<StepArrow> Create(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'in' and 'value'")
        from _ in Validation.Combine(
            Validation.Check(fields["in"] is not null, $"{spec.Path}.in", "'in' (target collection path) is required."),
            compiler.CheckTemplate(fields, spec.Path))
        select (StepArrow)(context =>
        {
            var path = context.RenderText(fields["in"]);
            var value = context.Render(fields["value"]) as JsonObject ?? [];
            var trusted = GraphJson.AsBool(fields["trusted"]) ?? true;
            return context.Engine.Resolver.CreateAtAsync(context.Operation, path, value, trusted)
                .Map(entity => context.Bind(spec, entity));
        });

    // update: { at: '/api/path' | entity: expr, set: {...}, merge: true, hooks: false }
    private static Validation<StepArrow> Update(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'at' or 'entity' and 'set'")
        from _ in Validation.Combine(CheckTarget(fields, spec.Path), compiler.CheckTemplate(fields, spec.Path))
        select (StepArrow)(context =>
            from entity in ResolveEntity(context, fields)
            from updated in context.Engine.Entities.UpdateAsync(
                context.Operation, entity, TypeOf(context, entity), null, context.Render(fields["set"]) as JsonObject ?? [],
                trusted: true,
                deepMerge: GraphJson.AsBool(fields["merge"]) ?? true,
                runHooks: GraphJson.AsBool(fields["hooks"]) ?? GraphJson.AsBool(spec.Step["hooks"]) ?? false)
            select context.Bind(spec, updated));

    // delete: '/api/path' | { at: ... | entity: ... }  — idempotent
    private static Validation<StepArrow> Delete(StepProgramCompiler compiler, StepSpec spec)
    {
        var fields = spec.Argument as JsonObject ?? new JsonObject { ["at"] = spec.Argument?.DeepClone() };
        return Validation.Combine(CheckTarget(fields, spec.Path), compiler.CheckTemplate(fields, spec.Path))
            .Map(valid => (StepArrow)(context =>
                ResolveEntity(context, fields).TryGetValue(out var entity, out _)
                    ? context.Engine.Entities.DeleteAsync(context.Operation, entity, TypeOf(context, entity), null).Map(deleted => context)
                    : Continue(context).AsAsync()));
    }

    // foreach: expr  as: name  do: program
    private static Validation<StepArrow> ForEach(StepProgramCompiler compiler, StepSpec spec)
    {
        var variable = GraphJson.AsString(spec.Step["as"]) ?? "it";
        return from _ in compiler.CheckExpression(spec.Argument, spec.Path)
               from body in compiler.Compile(spec.Step["do"], $"{spec.Path}.do")
               select (StepArrow)(context => ForEachAsync(context, spec, variable, body));
    }

    private static async ValueTask<Result<StepContext>> ForEachAsync(StepContext context, StepSpec spec, string variable, StepArrow body)
    {
        var source = spec.Argument is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? context.EvaluateExpressionOrTemplate(v.GetValue<string>())
            : context.Render(spec.Argument);
        var index = 0;
        foreach (var item in (source as JsonArray ?? []).ToList())
        {
            var child = context.WithScope(context.Scope.Child().Set(variable, item?.DeepClone()).Set("index", index++));
            if ((await body(child).ConfigureAwait(false)).Halted is { } halt)
            {
                return Result.Halt<StepContext>(halt);
            }
        }

        return Continue(context);
    }

    // if: expr  then: program  else: program
    private static Validation<StepArrow> If(StepProgramCompiler compiler, StepSpec spec) =>
        from parts in Validation.Zip(
            Validation.Zip(compiler.CheckExpression(spec.Argument, spec.Path), compiler.Compile(spec.Step["then"], $"{spec.Path}.then")),
            compiler.Compile(spec.Step["else"], $"{spec.Path}.else"))
        select (StepArrow)(context =>
            context.IsTrue(spec.Argument) ? parts.Item1.Item2(context) : parts.Item2(context));

    private static Validation<StepArrow> Log(StepProgramCompiler compiler, StepSpec spec) =>
        compiler.CheckTemplate(spec.Argument, spec.Path).Map(_ => Sync(context =>
        {
            context.Engine.Log?.Invoke(context.RenderText(spec.Argument));
            return Continue(context);
        }));

    // request: { method, url | path, body | rawBody, headers, caller, failOnError }  as: name — full pipeline incl. permission checks
    private static Validation<StepArrow> Request(StepProgramCompiler compiler, StepSpec spec) =>
        from fields in StepProgramCompiler.Require<JsonObject>(spec.Argument, spec.Path, "a mapping with 'url' or 'path'")
        from _ in Validation.Combine(
            Validation.Check(fields["url"] is not null || fields["path"] is not null, spec.Path, "'url' or 'path' is required."),
            compiler.CheckTemplate(fields, spec.Path))
        select (StepArrow)(context => SendRequestAsync(context, spec, fields));

    private static async ValueTask<Result<StepContext>> SendRequestAsync(StepContext context, StepSpec spec, JsonObject fields)
    {
        var method = (GraphJson.AsString(fields["method"]) ?? "GET").ToUpperInvariant();
        var target = context.RenderText(fields["url"] ?? fields["path"]);
        var url = target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? target
            : $"{context.Operation.ServiceRoot}{(target.StartsWith('/') ? target : "/" + target)}";
        // `rawBody` is sent as it is (a file upload); `body` is sent as JSON.
        var body = fields.TryGetPropertyValue("rawBody", out var rawTemplate)
            ? context.RenderText(rawTemplate)
            : fields.TryGetPropertyValue("body", out var bodyTemplate) ? GraphJson.Serialize(context.Render(bodyTemplate)) : null;
        var requestHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in context.Render(fields["headers"]) as JsonObject ?? [])
        {
            if (value is not null)
            {
                requestHeaders[name] = GraphJson.ToText(value);
            }
        }

        var caller = context.Operation.Caller;
        if (fields["caller"] is { } callerTemplate)
        {
            var oid = context.RenderText(callerTemplate);
            var user = context.Engine.FindPrincipal(oid);
            caller = new Auth.CallerContext
            {
                ObjectId = GraphJson.AsString(user?["id"]) ?? oid,
                UserPrincipalName = GraphJson.AsString(user?["userPrincipalName"]),
                DisplayName = GraphJson.AsString(user?["displayName"]),
                TenantId = context.Engine.Model.Tenant.Id,
                BypassPermissionChecks = true,
            };
        }

        // Re-enters the engine on this call flow: the store gate is re-entrant, so this cannot deadlock.
        var response = await context.Engine
            .HandleAsync(new SimRequest(method, new Uri(url)) { Body = body, Headers = requestHeaders, CallerOverride = caller }, context.Cancellation)
            .ConfigureAwait(false);
        var headers = new JsonObject();
        foreach (var (name, value) in response.Headers)
        {
            headers[name] = value;
        }

        var outcome = new JsonObject
        {
            ["status"] = (int)response.StatusCode,
            ["body"] = response.Body?.DeepClone() ?? (response.Text is null ? null : JsonValue.Create(response.Text)),
            ["text"] = response.Text ?? (response.Body is null ? null : GraphJson.Serialize(response.Body)),
            ["headers"] = headers,
        };
        context.Bind(spec, outcome);
        return !response.IsSuccess && (GraphJson.AsBool(fields["failOnError"]) ?? true)
            ? Result.Halt<StepContext>(response)
            : Continue(context);
    }

    // ------------------------------------------------------------------ helpers

    private static Validation<Unit> CheckErrorFields(StepProgramCompiler compiler, JsonObject fields, string path) =>
        Validation.Combine(
            compiler.CheckTemplate(fields["status"], $"{path}.status"),
            compiler.CheckTemplate(fields["code"], $"{path}.code"),
            compiler.CheckTemplate(fields["message"], $"{path}.message"));

    private static Validation<Unit> CheckTarget(JsonObject fields, string path) =>
        Validation.Check(fields["at"] is not null || fields["entity"] is not null, path, "'at' (API path) or 'entity' (expression) is required.");

    private static JsonObject Target(StepContext context, JsonObject step)
    {
        if (step["on"] is JsonValue on && on.GetValueKind() == JsonValueKind.String)
        {
            var text = on.GetValue<string>();
            return context.EvaluateExpressionOrTemplate(text) as JsonObject
                ?? throw new Dsl.DslException($"'on: {text}' does not evaluate to an object.");
        }

        return context.Scope.Get("item") as JsonObject
            ?? throw new Dsl.DslException("No 'item' in scope; use 'on:' to choose the target object.");
    }

    /// <summary>The live stored entity for update/delete, from <c>at:</c> (API path) or <c>entity:</c> (expression).</summary>
    private static Result<JsonObject> ResolveEntity(StepContext context, JsonObject fields)
    {
        JsonObject? entity = null;
        if (fields["entity"] is { } entityExpression)
        {
            var value = entityExpression is JsonValue v && v.GetValueKind() == JsonValueKind.String
                ? context.EvaluateExpressionOrTemplate(v.GetValue<string>())
                : context.Render(entityExpression);
            entity = value is JsonObject reference ? context.Engine.Live(reference) : null;
        }
        else if (fields["at"] is { } at)
        {
            entity = context.Engine.Resolver.GetEntity(context.Operation, context.RenderText(at));
        }

        return Result.FromNullable(entity, () => GraphErrors.NotFound("ResourceNotFound", "Target entity of the step was not found."));
    }

    private static Model.TypeDefinition TypeOf(StepContext context, JsonObject entity) =>
        context.Engine.Model.ResolveType(GraphJson.AsString(entity[EntityOperations.TypeField]));

    private static GraphResult Error(StepContext context, JsonObject fields, HttpStatusCode defaultStatus, string defaultCode, string defaultMessage)
    {
        var status = (HttpStatusCode)(int)(GraphJson.AsNumber(context.Render(fields["status"])) ?? (int)defaultStatus);
        var code = fields["code"] is { } c ? context.RenderText(c) : defaultCode;
        var message = fields["message"] is { } m ? context.RenderText(m) : defaultMessage;
        return GraphResult.Error(status, code, message);
    }
}
