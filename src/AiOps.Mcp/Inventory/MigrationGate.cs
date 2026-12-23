namespace AiOps.Mcp.Inventory;

/// <summary>
/// Runs a schema migration once per process, on first use. A failed one is not repeated for every
/// caller, but it is repeated.
/// </summary>
internal sealed class MigrationGate(Action migrate, TimeProvider clock)
{
    /// <summary>
    /// How long a failed migration is remembered. DbUp's check and upgrade are synchronous and
    /// each opens its own connection, so without this every server in the nightly sweep would
    /// retry the whole migration behind the gate: with the database down, 500 servers pay the
    /// connect timeout one after another and a sweep that should fail in seconds runs for hours.
    /// </summary>
    internal static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _migrated;
    private DateTimeOffset _failedAt;
    private Exception? _failure;

    public async Task EnsureAsync(CancellationToken cancellationToken)
    {
        if (_migrated)
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_migrated)
                return;

            // Whoever is refused here must not count as a new failure: while callers keep coming, the
            // cooldown would never end.
            if (_failure is not null && clock.GetUtcNow() - _failedAt < FailureCooldown)
                throw new InvalidOperationException(
                    "Inventory schema migration failed recently and is in cooldown; not retried for every server.", _failure);

            try
            {
                migrate();
            }
            catch (Exception ex)
            {
                _failure = ex;
                _failedAt = clock.GetUtcNow();
                throw;
            }

            _migrated = true;
            _failure = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
