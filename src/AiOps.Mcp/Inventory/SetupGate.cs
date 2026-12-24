namespace AiOps.Mcp.Inventory;

/// <summary>
/// Prepares a store once per process, on first use: the schema of the database, the collection in
/// Qdrant. A failed attempt is not repeated for every caller, but it is repeated.
/// </summary>
/// <param name="failedRecently">What callers are told during the cooldown.</param>
internal sealed class SetupGate(string failedRecently, TimeProvider clock)
{
    /// <summary>
    /// How long a failure is remembered. Callers wait for each other here, so without this every
    /// server in the nightly sweep would make its own attempt, one after another: with the store
    /// down, 500 servers pay its timeout in turn and a sweep that should fail in seconds runs for
    /// hours.
    /// </summary>
    internal static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _done;
    private DateTimeOffset _failedAt;
    private Exception? _failure;

    public async Task EnsureAsync(Func<CancellationToken, Task> setUp, CancellationToken cancellationToken)
    {
        if (_done)
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_done)
                return;

            // Whoever is refused here must not count as a new failure: while callers keep coming, the
            // cooldown would never end.
            if (_failure is not null && clock.GetUtcNow() - _failedAt < FailureCooldown)
                throw new InvalidOperationException(failedRecently, _failure);

            try
            {
                await setUp(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _failure = ex;
                _failedAt = clock.GetUtcNow();
                throw;
            }

            _done = true;
            _failure = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The store turned out not to be prepared any more; the next caller does it again.</summary>
    public void Reset() => _done = false;
}
