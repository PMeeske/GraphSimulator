using System.Text.Json.Nodes;

namespace GraphSimulator.Core.State;

public enum ChangeKind
{
    Created,
    Updated,
    Deleted,
}

/// <summary>
/// One committed entity change. <see cref="Before"/>/<see cref="After"/> are detached snapshots (hidden fields included),
/// so later mutations of the live entity never rewrite history.
/// </summary>
public sealed record EntityChange(
    long Sequence,
    ChangeKind Kind,
    string StorePath,
    string Key,
    string Type,
    JsonObject? Before,
    JsonObject? After,
    string? ActorId,
    string? AgentId,
    int Hop,
    string RequestId)
{
    /// <summary>The entity as it is after the change (deleted: as it was).</summary>
    public JsonObject Snapshot => After ?? Before!;
}

/// <summary>
/// Append-only, bounded journal of entity changes: the single source for Graph delta queries (<c>$deltatoken</c> is a
/// sequence number) and for agent triggers. Sequence numbers never repeat within a run; when the journal is trimmed or
/// reset, tokens older than <see cref="Floor"/> are rejected like expired Graph sync state.
/// </summary>
/// <remarks>Not synchronized: appended and read under the engine's <see cref="StoreGate"/>.</remarks>
public sealed class ChangeFeed(int capacity = 50_000)
{
    private readonly LinkedList<EntityChange> _changes = new();
    private long _sequence;

    /// <summary>Raised after every append (on the writer's call flow, inside the store gate).</summary>
    public event Action<EntityChange>? Appended;

    /// <summary>Last assigned sequence number (0 before the first change).</summary>
    public long Current => _sequence;

    /// <summary>Changes at or below this sequence are no longer available.</summary>
    public long Floor { get; private set; }

    public int Count => _changes.Count;

    public EntityChange Append(ChangeKind kind, string storePath, string key, string type, JsonObject? before, JsonObject? after,
        string? actorId, string? agentId, int hop, string requestId)
    {
        var change = new EntityChange(++_sequence, kind, storePath, key, type, before, after, actorId, agentId, hop, requestId);
        _changes.AddLast(change);
        while (_changes.Count > capacity)
        {
            Floor = _changes.First!.Value.Sequence;
            _changes.RemoveFirst();
        }

        Appended?.Invoke(change);
        return change;
    }

    /// <summary>Changes with <c>from &lt; Sequence &lt;= to</c>, oldest first.</summary>
    public IReadOnlyList<EntityChange> Between(long from, long to)
    {
        var result = new List<EntityChange>();
        for (var node = _changes.Last; node is not null && node.Value.Sequence > from; node = node.Previous)
        {
            if (node.Value.Sequence <= to)
            {
                result.Add(node.Value);
            }
        }

        result.Reverse();
        return result;
    }

    /// <summary>Drops history (store reset): every outstanding token becomes stale.</summary>
    public void Reset()
    {
        _changes.Clear();
        Floor = _sequence;
    }
}
