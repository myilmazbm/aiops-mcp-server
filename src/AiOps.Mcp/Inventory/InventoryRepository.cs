using System.Data;
using System.Text.Json;
using AiOps.Contracts;
using Microsoft.Data.SqlClient;

namespace AiOps.Mcp.Inventory;

public interface IInventoryRepository
{
    Task UpsertAsync(InventorySnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>Persists one snapshot row per server (MERGE upsert, no history).</summary>
public sealed class SqlInventoryRepository(InventoryDatabase database) : IInventoryRepository
{
    internal const string UpsertSql =
        """
        MERGE dbo.ServerInventory WITH (HOLDLOCK) AS target
        USING (SELECT @ServerName AS ServerName) AS source
        ON target.ServerName = source.ServerName
        WHEN MATCHED THEN UPDATE SET
            CollectedAtUtc = @CollectedAtUtc,
            -- ISNULL: a section that FAILED to collect arrives as NULL and must keep the
            -- previous good JSON rather than erase it (an empty-but-collected section is '[]').
            Services = ISNULL(@Services, target.Services),
            Software = ISNULL(@Software, target.Software),
            Ports    = ISNULL(@Ports,    target.Ports),
            Gpo      = ISNULL(@Gpo,      target.Gpo),
            Hotfix   = ISNULL(@Hotfix,   target.Hotfix),
            Certs    = ISNULL(@Certs,    target.Certs),
            Tasks    = ISNULL(@Tasks,    target.Tasks)
        WHEN NOT MATCHED THEN INSERT
            (ServerName, CollectedAtUtc, Services, Software, Ports, Gpo, Hotfix, Certs, Tasks)
        VALUES
            (@ServerName, @CollectedAtUtc, @Services, @Software, @Ports, @Gpo, @Hotfix, @Certs, @Tasks);
        """;

    public async Task UpsertAsync(InventorySnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = UpsertSql;
        // Explicitly typed parameters: AddWithValue infers nvarchar(<actual length>) per call,
        // which makes every distinct JSON size a new entry in SQL Server's plan cache.
        command.Parameters.Add(new SqlParameter("@ServerName", SqlDbType.NVarChar, 255) { Value = snapshot.Server });
        command.Parameters.Add(new SqlParameter("@CollectedAtUtc", SqlDbType.DateTime2) { Value = snapshot.CollectedAt.UtcDateTime });
        AddJsonParameter(command, "@Services", snapshot.Services);
        AddJsonParameter(command, "@Software", snapshot.Software);
        AddJsonParameter(command, "@Ports", snapshot.Ports);
        AddJsonParameter(command, "@Gpo", snapshot.Gpo);
        AddJsonParameter(command, "@Hotfix", snapshot.Hotfix);
        AddJsonParameter(command, "@Certs", snapshot.Certs);
        AddJsonParameter(command, "@Tasks", snapshot.Tasks);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddJsonParameter<T>(SqlCommand command, string name, IReadOnlyList<T>? items)
        => command.Parameters.Add(new SqlParameter(name, SqlDbType.NVarChar, -1)
        {
            Value = items is null ? DBNull.Value : JsonSerializer.Serialize(items, JsonSerializerOptions.Web),
        });
}
