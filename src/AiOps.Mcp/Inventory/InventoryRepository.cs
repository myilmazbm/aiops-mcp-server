using System.Data;
using System.Text.Json;
using AiOps.Contracts;
using Microsoft.Data.SqlClient;

namespace AiOps.Mcp.Inventory;

public interface IInventoryRepository : IServerRows
{
    Task<WindowsSnapshot?> FindAsync(string server, CancellationToken cancellationToken);
    Task UpsertAsync(WindowsSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>
/// Persists one snapshot row per Windows server (MERGE upsert, no history). As for Linux, the
/// nightly sweep is the only writer.
/// </summary>
public sealed class SqlInventoryRepository(InventoryDatabase database)
    : SqlServerRows(database, "dbo.ServerInventory"), IInventoryRepository
{
    internal const string FindSql =
        """
        SELECT ServerName, CollectedAtUtc, Notes, Services, Software, Ports, Gpo, Hotfix, Certs, Tasks
        FROM dbo.ServerInventory WHERE ServerName = @server;
        """;

    internal const string UpsertSql =
        """
        MERGE dbo.ServerInventory WITH (HOLDLOCK) AS target
        USING (SELECT @server AS ServerName) AS source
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
            Tasks    = ISNULL(@Tasks,    target.Tasks),
            Notes    = @Notes
        WHEN NOT MATCHED THEN INSERT
            (ServerName, CollectedAtUtc, Services, Software, Ports, Gpo, Hotfix, Certs, Tasks, Notes)
        VALUES
            (@server, @CollectedAtUtc, @Services, @Software, @Ports, @Gpo, @Hotfix, @Certs, @Tasks, @Notes);
        """;

    public async Task<WindowsSnapshot?> FindAsync(string server, CancellationToken cancellationToken)
    {
        await using var connection = await Database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, FindSql, server);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        return new WindowsSnapshot(
            new InventorySnapshot
            {
                Server = reader.GetString(0),
                CollectedAt = reader.GetUtc(1),
                Services = Read<ServiceDto>(3),
                Software = Read<SoftwareDto>(4),
                Ports = Read<ListeningPortDto>(5),
                Gpo = Read<GpoDto>(6),
                Hotfix = Read<HotfixDto>(7),
                Certs = Read<CertificateDto>(8),
                Tasks = Read<ScheduledTaskDto>(9),
            },
            SectionNote.Read(Text(2)));

        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        List<T>? Read<T>(int ordinal) => Text(ordinal) is { } json ? JsonSerializer.Deserialize<List<T>>(json, JsonSerializerOptions.Web) : null;
    }

    public async Task UpsertAsync(WindowsSnapshot snapshot, CancellationToken cancellationToken)
    {
        var inventory = snapshot.Inventory;
        await using var connection = await Database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, UpsertSql, inventory.Server);
        command.Parameters.Add(new SqlParameter("@CollectedAtUtc", SqlDbType.DateTime2) { Value = inventory.CollectedAt.UtcDateTime });
        AddJsonParameter(command, "@Services", inventory.Services);
        AddJsonParameter(command, "@Software", inventory.Software);
        AddJsonParameter(command, "@Ports", inventory.Ports);
        AddJsonParameter(command, "@Gpo", inventory.Gpo);
        AddJsonParameter(command, "@Hotfix", inventory.Hotfix);
        AddJsonParameter(command, "@Certs", inventory.Certs);
        AddJsonParameter(command, "@Tasks", inventory.Tasks);
        command.Parameters.Add(new SqlParameter("@Notes", SqlDbType.VarChar, -1) { Value = (object?)SectionNote.Write(snapshot.Notes) ?? DBNull.Value });

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddJsonParameter<T>(SqlCommand command, string name, IReadOnlyList<T>? items)
        => command.Parameters.Add(new SqlParameter(name, SqlDbType.NVarChar, -1)
        {
            Value = items is null ? DBNull.Value : JsonSerializer.Serialize(items, JsonSerializerOptions.Web),
        });
}
