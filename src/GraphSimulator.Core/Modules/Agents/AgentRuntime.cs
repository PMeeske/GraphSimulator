using System.Text.Json.Nodes;
using System.Threading.Channels;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Serialization;
using GraphSimulator.Core.State;

namespace GraphSimulator.Core.Modules.Agents;

/// <summary>One trigger of an agent: a change kind on an entity type, optionally filtered.</summary>
public sealed record AgentTrigger(ChangeKind? Kind, string? Type, string? Where, bool Mine);

/// <summary>
/// An <c>agents:</c> definition: entities selected by <see cref="For"/>/<see cref="Where"/> become autonomous actors that
/// react to changes in the simulated tenant by running <see cref="Steps"/> as themselves.
/// </summary>
public sealed record AgentDefinition(
    string Name,
    string? Description,
    string For,
    string? Where,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<AgentTrigger> Triggers,
    JsonNode? Steps,
    int MaxHops,
    bool IgnoreOwn);

/// <summary>
/// Runs <c>agents:</c> — the "every graph node can be an agent" layer. Every committed change (see
/// <see cref="ChangeFeed"/>) is queued; the dispatcher matches it against each agent's triggers for each entity the agent
/// is bound to (e.g. every user in Sales, or one persona), and runs the agent's DSL program as that entity:
/// <list type="bullet">
/// <item><b>Identity.</b> The program's caller is the bound entity with exactly the declared delegated <c>scopes</c>
/// (Entra Agent ID's "agent's user account" mode). <c>request</c> steps go through the full HTTP pipeline, so every
/// action is permission-checked like a client call, and the change journal attributes it to the agent.</item>
/// <item><b>Ordering.</b> Activations run one at a time inside the store gate, after the request that caused the change
/// has completed; their own changes are queued behind.</item>
/// <item><b>Loop control.</b> A client change is hop 0; an agent reacting to hop n acts at hop n+1 and nothing reacts
/// at or beyond <c>maxHops</c>. Agents ignore their own changes unless <c>ignoreOwn: false</c>. Seed data never triggers.</item>
/// </list>
/// Hosts either run <see cref="RunAsync"/> in the background (Dev Proxy, <c>serve</c>) or call <see cref="DrainAsync"/>
/// after each request (CLI scripts, tests) for deterministic results.
/// </summary>
public sealed class AgentRuntime
{
    private readonly SimulationEngine _engine;
    private readonly Channel<EntityChange> _queue = Channel.CreateUnbounded<EntityChange>(new UnboundedChannelOptions { SingleReader = false });

    public AgentRuntime(SimulationEngine engine, IReadOnlyList<AgentDefinition> agents)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        Agents = agents;
        if (agents.Count > 0)
        {
            engine.Changes.Appended += change =>
            {
                if (!engine.IsSeeding)
                {
                    _queue.Writer.TryWrite(change);
                }
            };
        }
    }

    public IReadOnlyList<AgentDefinition> Agents { get; }

    /// <summary>Total activations run so far.</summary>
    public long Activations { get; private set; }

    /// <summary>Queued changes not yet dispatched.</summary>
    public int Pending => _queue.Reader.Count;

    /// <summary>Dispatches changes as they arrive until cancelled (background hosting).</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await foreach (var change in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await DispatchAsync(change, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Dispatches every queued change, including those caused by the activations themselves. Returns the activation count.</summary>
    public async ValueTask<int> DrainAsync(CancellationToken cancellationToken = default)
    {
        var total = 0;
        while (_queue.Reader.TryRead(out var change))
        {
            total += await DispatchAsync(change, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    private ValueTask<int> DispatchAsync(EntityChange change, CancellationToken cancellationToken) =>
        _engine.Gate.RunAsync(async () =>
        {
            var ran = 0;
            foreach (var agent in Agents)
            {
                if (change.Hop >= agent.MaxHops)
                {
                    continue;
                }

                var triggers = agent.Triggers.Where(t => (t.Kind is null || t.Kind == change.Kind) &&
                                                         (t.Type is null || string.Equals(t.Type, change.Type, StringComparison.OrdinalIgnoreCase))).ToList();
                if (triggers.Count == 0)
                {
                    continue;
                }

                var system = _engine.SystemOperation(cancellationToken: cancellationToken);
                foreach (var self in Instances(agent, system))
                {
                    var selfId = GraphJson.ToText(self["id"]);
                    if (agent.IgnoreOwn && change.AgentId == agent.Name && string.Equals(change.ActorId, selfId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var owner = OwnerOf(change.StorePath);
                    foreach (var trigger in triggers)
                    {
                        if (trigger.Mine && !string.Equals(GraphJson.AsString(owner?["id"]), selfId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var operation = Operation(agent, self, cancellationToken);
                        var scope = operation.CreateScope()
                            .Set("self", self.DeepClone())
                            .Set("item", change.Snapshot.DeepClone())
                            .Set("before", change.Before?.DeepClone())
                            .Set("owner", owner?.DeepClone())
                            .Set("change", new JsonObject
                            {
                                ["kind"] = change.Kind.ToString().ToLowerInvariant(),
                                ["type"] = change.Type,
                                ["key"] = change.Key,
                                ["actor"] = change.ActorId,
                                ["agent"] = change.AgentId,
                                ["hop"] = change.Hop,
                                ["sequence"] = change.Sequence,
                            });
                        var context = new StepContext { Engine = _engine, Operation = operation, Scope = scope };
                        if (trigger.Where is { } where && !context.IsTrue(JsonValue.Create(where)))
                        {
                            continue;
                        }

                        ran++;
                        Activations++;
                        await ActivateAsync(agent, self, change, context).ConfigureAwait(false);
                        break; // one activation per agent instance and change
                    }
                }
            }

            return ran;
        }, cancellationToken);

    private async ValueTask ActivateAsync(AgentDefinition agent, JsonObject self, EntityChange change, StepContext context)
    {
        var who = GraphJson.AsString(self["displayName"]) ?? GraphJson.ToText(self["id"]);
        using var activation = AgentActivation.Enter(new AgentActivation(agent.Name, GraphJson.ToText(self["id"]), change.Hop + 1));
        try
        {
            var outcome = await _engine.Programs.GetOrCompile(agent.Steps, $"agents.{agent.Name}.steps")(context).ConfigureAwait(false);
            var status = outcome.Halted is { IsSuccess: false } failed ? $"failed: {failed.SerializeBody()}" : "done";
            _engine.Log?.Invoke($"agent {agent.Name} [{who}] <- {change.Kind.ToString().ToLowerInvariant()} {change.Type} {change.Key} (hop {change.Hop}): {status}");
        }
        catch (Exception ex) when (ex is Dsl.DslException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        {
            _engine.Log?.Invoke($"agent {agent.Name} [{who}] <- {change.Kind.ToString().ToLowerInvariant()} {change.Type} {change.Key}: error {ex.Message}");
        }
    }

    /// <summary>The entities an agent is bound to, evaluated now (membership can change at runtime).</summary>
    private IEnumerable<JsonObject> Instances(AgentDefinition agent, OperationContext system)
    {
        foreach (var entity in _engine.Resolver.QueryCollection(system, agent.For).ToList())
        {
            if (agent.Where is not { } where)
            {
                yield return entity;
                continue;
            }

            var context = new StepContext { Engine = _engine, Operation = system, Scope = system.CreateScope().Set("item", entity) };
            if (context.IsTrue(JsonValue.Create(where)))
            {
                yield return entity;
            }
        }
    }

    /// <summary>The principal (user) whose data a store path lies under, e.g. <c>graph:/users/{id}/messages</c> → that user.</summary>
    private JsonObject? OwnerOf(string storePath)
    {
        var colon = storePath.IndexOf(':', StringComparison.Ordinal);
        var root = storePath[..(colon + 1)];
        var segments = storePath[(colon + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < segments.Length; i++)
        {
            var collection = $"{root}/{string.Join('/', segments[..i])}";
            if (_engine.Store.Get(collection, segments[i]) is { } entity &&
                _engine.Model.ResolveType(GraphJson.AsString(entity[EntityOperations.TypeField])).Principal)
            {
                return entity;
            }
        }

        return null;
    }

    /// <summary>The agent's request context: the bound entity as a delegated caller with the declared scopes.</summary>
    private OperationContext Operation(AgentDefinition agent, JsonObject self, CancellationToken cancellationToken)
    {
        var model = _engine.Model;
        var service = model.Services.GetValueOrDefault(GraphJson.AsString(model.Setting("defaultService")) ?? "graph") ?? model.Services.Values.First();
        var version = service.Versions.FirstOrDefault();
        var root = _engine.ServiceRootFor(service, version);
        return new OperationContext
        {
            Engine = _engine,
            Service = service,
            Method = "POST",
            Uri = new Uri(root),
            Caller = new CallerContext
            {
                ObjectId = GraphJson.AsString(self["id"]),
                UserPrincipalName = GraphJson.AsString(self["userPrincipalName"]),
                DisplayName = GraphJson.AsString(self["displayName"]),
                TenantId = model.Tenant.Id,
                AppId = $"agent:{agent.Name}",
                Scopes = new HashSet<string>(agent.Scopes, StringComparer.OrdinalIgnoreCase),
                Claims = new JsonObject { ["agent"] = agent.Name, ["idtyp"] = "user" },
            },
            Version = version,
            ServiceRoot = root,
            Cancellation = cancellationToken,
        };
    }
}

/// <summary>Loads and validates the <c>agents:</c> section and registers the <see cref="AgentRuntime"/> feature.</summary>
public sealed class AgentRuntimeModule : ISimulationModule
{
    private static readonly HashSet<string> TriggerKinds = new(StringComparer.OrdinalIgnoreCase) { "created", "updated", "deleted", "changed" };

    public string Name => "agent-runtime";

    public void Configure(SimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var section = engine.Model.Section("agents") ?? [];
        var agents = section.Where(a => a.Value is JsonObject).Select(a => Parse(a.Key, (JsonObject)a.Value!)).ToList();
        engine.SetFeature(new AgentRuntime(engine, agents));
        engine.AddValidator(e => Validation.Combine(section.Select(a => Validate(e, a.Key, a.Value as JsonObject))));
    }

    private static AgentDefinition Parse(string name, JsonObject raw) => new(
        name,
        GraphJson.AsString(raw["description"]),
        GraphJson.AsString(raw["for"]) ?? "/users",
        GraphJson.AsString(raw["where"]),
        (raw["scopes"] as JsonArray)?.Select(GraphJson.ToText).ToList() ?? [],
        Triggers(raw["on"]).Select(t => t.Trigger).ToList(),
        raw["steps"],
        (int)(GraphJson.AsNumber(raw["maxHops"]) ?? 3),
        GraphJson.AsBool(raw["ignoreOwn"]) ?? true);

    /// <summary><c>on:</c> is one trigger or a list; a trigger is <c>{ created|updated|deleted|changed: type, where, mine }</c>.</summary>
    private static IEnumerable<(AgentTrigger Trigger, string? Error)> Triggers(JsonNode? node)
    {
        foreach (var raw in node is JsonArray list ? list.OfType<JsonObject>() : node is JsonObject single ? [single] : [])
        {
            var kinds = raw.Where(p => TriggerKinds.Contains(p.Key)).ToList();
            if (kinds.Count != 1)
            {
                yield return (new AgentTrigger(null, null, null, true), "A trigger needs exactly one of created/updated/deleted/changed: <type>.");
                continue;
            }

            var (key, value) = kinds[0];
            ChangeKind? kind = key.ToLowerInvariant() switch
            {
                "created" => ChangeKind.Created,
                "updated" => ChangeKind.Updated,
                "deleted" => ChangeKind.Deleted,
                _ => null,
            };
            var type = GraphJson.AsString(value);
            yield return (new AgentTrigger(kind, type is null or "*" ? null : type, GraphJson.AsString(raw["where"]), GraphJson.AsBool(raw["mine"]) ?? true), null);
        }
    }

    private static Validation<Unit> Validate(SimulationEngine engine, string name, JsonObject? raw)
    {
        var path = $"agents.{name}";
        if (raw is null)
        {
            return Validation.Error(path, "An agent must be a mapping.");
        }

        var compiler = engine.Programs;
        var triggers = Triggers(raw["on"]).ToList();
        var checks = new List<Validation<Unit>>
        {
            Validation.Check(GraphJson.AsString(raw["for"]) is { Length: > 0 }, $"{path}.for", "'for' (API path of the entities that act as this agent, e.g. /users) is required."),
            Validation.Check(raw["scopes"] is JsonArray { Count: > 0 }, $"{path}.scopes", "'scopes' (delegated permissions the agent acts with) is required."),
            Validation.Check(triggers.Count > 0, $"{path}.on", "At least one trigger is required, e.g. 'on: { created: message }'."),
            compiler.CheckExpression(raw["where"], $"{path}.where"),
            compiler.Compile(raw["steps"], $"{path}.steps").Map(static _ => Unit.Value),
        };
        for (var i = 0; i < triggers.Count; i++)
        {
            var (trigger, error) = triggers[i];
            checks.Add(error is null ? Validation.Valid(Unit.Value) : Validation.Error($"{path}.on[{i}]", error));
            checks.Add(Validation.Check(trigger.Type is null || engine.Model.Types.ContainsKey(trigger.Type), $"{path}.on[{i}]", $"Unknown type '{trigger.Type}'."));
            checks.Add(compiler.CheckExpression(trigger.Where is null ? null : JsonValue.Create(trigger.Where), $"{path}.on[{i}].where"));
        }

        return Validation.Combine(checks);
    }
}
