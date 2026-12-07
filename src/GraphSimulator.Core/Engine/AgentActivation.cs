namespace GraphSimulator.Core;

/// <summary>
/// The agent run a call flow belongs to (null for ordinary client requests). Flows through awaits via
/// <see cref="AsyncLocal{T}"/>, so every change an agent causes — directly or through nested requests — is attributed
/// to it, and its causal depth (<see cref="Hop"/>) bounds agent-to-agent chains.
/// </summary>
/// <param name="AgentId">The <c>agents:</c> definition name.</param>
/// <param name="InstanceId">The entity the agent is bound to (e.g. a user id).</param>
/// <param name="Hop">0 for a reaction to a client change, n+1 for a reaction to a change made at hop n.</param>
public sealed record AgentActivation(string AgentId, string InstanceId, int Hop)
{
    private static readonly AsyncLocal<AgentActivation?> CurrentValue = new();

    public static AgentActivation? Current => CurrentValue.Value;

    /// <summary>Enters an activation for the current call flow; dispose to restore the previous one.</summary>
    public static IDisposable Enter(AgentActivation activation)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = activation;
        return new Restore(previous);
    }

    private sealed class Restore(AgentActivation? previous) : IDisposable
    {
        public void Dispose() => CurrentValue.Value = previous;
    }
}
