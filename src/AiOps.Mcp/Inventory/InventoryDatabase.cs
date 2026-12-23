using DbUp;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Inventory;

/// <summary>
/// Opens connections to the inventory database. Migrations are applied once per process, on
/// first use, via DbUp from embedded Db/Scripts/*.sql.
/// </summary>
public sealed class InventoryDatabase(IOptions<InventoryOptions> options, ILogger<InventoryDatabase> logger)
{
    private readonly string? _connectionString = options.Value.SqlConnectionString;

    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    private volatile bool _migrated;

    /// <summary>
    /// How long a failed migration is remembered. DbUp's check and upgrade are synchronous and
    /// each opens its own connection, so without this every server in the nightly sweep would
    /// retry the whole migration behind the gate: with the database down, 500 servers pay the
    /// connect timeout one after another and a sweep that should fail in seconds runs for hours.
    /// </summary>
    private static readonly TimeSpan MigrationFailureCooldown = TimeSpan.FromMinutes(1);

    private DateTimeOffset _migrationFailedAt = DateTimeOffset.MinValue;
    private Exception? _migrationFailure;

    public bool Configured => !string.IsNullOrEmpty(_connectionString);

    /// <summary>An open connection to the migrated database; the caller disposes it.</summary>
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (!Configured)
            throw new InvalidOperationException("Inventory:SqlConnectionString is not configured.");

        await EnsureMigratedAsync(cancellationToken).ConfigureAwait(false);

        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task EnsureMigratedAsync(CancellationToken cancellationToken)
    {
        if (_migrated)
            return;

        await _migrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_migrated)
                return;

            // Inside the gate so the cooldown is read and written consistently.
            if (_migrationFailure is { } recent && DateTimeOffset.UtcNow - _migrationFailedAt < MigrationFailureCooldown)
                throw new InvalidOperationException(
                    "Inventory schema migration failed recently and is in cooldown; not retried for every server.", recent);

            var upgrader = DeployChanges.To
                .SqlDatabase(_connectionString)
                .WithScriptsEmbeddedInAssembly(
                    typeof(InventoryDatabase).Assembly,
                    name => name.Contains(".Db.Scripts.", StringComparison.Ordinal))
                .WithTransactionPerScript()
                .LogToNowhere()
                .Build();

            if (upgrader.IsUpgradeRequired())
            {
                var result = upgrader.PerformUpgrade();
                if (!result.Successful)
                    throw new InvalidOperationException("Inventory schema migration failed.", result.Error);

                logger.LogInformation("Applied {Count} inventory schema migration(s)", result.Scripts.Count());
            }

            _migrated = true;
            _migrationFailure = null;
        }
        catch (Exception ex)
        {
            _migrationFailure = ex;
            _migrationFailedAt = DateTimeOffset.UtcNow;
            throw;
        }
        finally
        {
            _migrationGate.Release();
        }
    }
}

internal static class SqlReaderExtensions
{
    /// <summary>
    /// datetime2 arrives with Kind=Unspecified, which the implicit conversion to DateTimeOffset
    /// would take for local time.
    /// </summary>
    public static DateTimeOffset GetUtc(this SqlDataReader reader, int ordinal)
        => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
}
