namespace GraphSimulator.Core;

/// <summary>
/// Serializes access to the simulation state without blocking threads: a <c>lock</c> cannot span an <c>await</c>, and
/// blocking on async I/O (<c>.GetAwaiter().GetResult()</c>, <c>.Result</c>, <c>.Wait()</c>) is never acceptable here.
/// <para>
/// Re-entrant per logical call flow (<see cref="AsyncLocal{T}"/>): internal dispatch — DSL <c>request</c> steps,
/// <c>$batch</c>, Work IQ tools calling Graph — runs inside the outer request's hold instead of deadlocking.
/// Long external I/O (LLM calls) goes through <see cref="ReleasedAsync{T}"/>, so other requests are served meanwhile.
/// </para>
/// </summary>
/// <remarks>
/// Never fork concurrent work (<c>Task.Run</c>, <c>Task.WhenAll</c>) inside a held flow: forks inherit the hold.
/// The semaphore never exposes its wait handle, so it owns no unmanaged resource and needs no disposal.
/// </remarks>
public sealed class StoreGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly AsyncLocal<bool> _held = new();

    /// <summary>True when the current call flow holds the gate.</summary>
    public bool IsHeld => _held.Value;

    /// <summary>Runs <paramref name="body"/> holding the gate (immediately when this flow already holds it).</summary>
    public async ValueTask<T> RunAsync<T>(Func<ValueTask<T>> body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (_held.Value)
        {
            return await body().ConfigureAwait(false);
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // AsyncLocal writes inside an async method flow into the calls it makes and are undone when it returns.
            _held.Value = true;
            return await body().ConfigureAwait(false);
        }
        finally
        {
            _held.Value = false;
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Awaits external I/O with the gate released, then re-acquires it before returning, so a slow LLM call does not
    /// stall every other simulated request. State may change during the call — the same guarantee real services give
    /// between two requests: build the I/O payload from state first and only touch state again afterwards.
    /// </summary>
    public async ValueTask<T> ReleasedAsync<T>(Func<Task<T>> io)
    {
        ArgumentNullException.ThrowIfNull(io);
        if (!_held.Value)
        {
            return await io().ConfigureAwait(false);
        }

        _held.Value = false;
        _semaphore.Release();
        try
        {
            return await io().ConfigureAwait(false);
        }
        finally
        {
            // Not cancellable on purpose: the enclosing RunAsync still owns one release.
            await _semaphore.WaitAsync().ConfigureAwait(false);
            _held.Value = true;
        }
    }
}
