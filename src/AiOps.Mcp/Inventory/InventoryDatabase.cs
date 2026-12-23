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
    private readonly SetupGate _schema = new(
        "Inventory schema migration failed recently and is in cooldown; not retried for every server.", TimeProvider.System);

    public bool Configured => !string.IsNullOrEmpty(_connectionString);

    /// <summary>An open connection to the migrated database; the caller disposes it.</summary>
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (!Configured)
            throw new InvalidOperationException("Inventory:SqlConnectionString is not configured.");

        await _schema.EnsureAsync(_ =>
        {
            Migrate(_connectionString!, logger);
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);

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

    private static void Migrate(string connectionString, ILogger logger)
    {
        var upgrader = DeployChanges.To
            .SqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(
                typeof(InventoryDatabase).Assembly,
                name => name.Contains(".Db.Scripts.", StringComparison.Ordinal))
            .WithTransactionPerScript()
            .LogToNowhere()
            .Build();

        if (!upgrader.IsUpgradeRequired())
            return;

        var result = upgrader.PerformUpgrade();
        if (!result.Successful)
            throw new InvalidOperationException("Inventory schema migration failed.", result.Error);

        logger.LogInformation("Applied {Count} inventory schema migration(s)", result.Scripts.Count());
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
