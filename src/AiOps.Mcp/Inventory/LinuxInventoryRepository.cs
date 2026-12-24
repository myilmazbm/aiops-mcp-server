using System.Data;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Data.SqlClient;

namespace AiOps.Mcp.Inventory;

public interface ILinuxInventoryRepository : IServerRows
{
    Task<LinuxSnapshot?> FindAsync(string server, CancellationToken cancellationToken);
    Task UpsertAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>
/// One row per Linux server, no history. The nightly sweep is the only writer, so that reading
/// a row, merging and writing it back needs no transaction.
/// </summary>
public sealed class SqlLinuxInventoryRepository(InventoryDatabase database)
    : SqlServerRows(database, "dbo.LinuxInventory"), ILinuxInventoryRepository
{
    /// <summary>The sections in the order of LinuxInventoryParser.Sections, from the fourth column on.</summary>
    internal const string FindSql =
        """
        SELECT ServerName, CollectedAtUtc, Notes, Os, Services, Software, Ports, Disks, Network, Timers
        FROM dbo.LinuxInventory WHERE ServerName = @server;
        """;

    /// <summary>
    /// Sets every column, unlike the statement for Windows: what a failed section keeps has been
    /// decided before, by LinuxSnapshot.MergedWith.
    /// </summary>
    internal const string UpsertSql =
        """
        MERGE dbo.LinuxInventory WITH (HOLDLOCK) AS target
        USING (SELECT @server AS ServerName) AS source
        ON target.ServerName = source.ServerName
        WHEN MATCHED THEN UPDATE SET
            CollectedAtUtc = @collected,
            Os       = @os,
            Services = @services,
            Software = @software,
            Ports    = @ports,
            Disks    = @disks,
            Network  = @network,
            Timers   = @timers,
            Notes    = @notes
        WHEN NOT MATCHED THEN INSERT
            (ServerName, CollectedAtUtc, Os, Services, Software, Ports, Disks, Network, Timers, Notes)
        VALUES
            (@server, @collected, @os, @services, @software, @ports, @disks, @network, @timers, @notes);
        """;

    public async Task<LinuxSnapshot?> FindAsync(string server, CancellationToken cancellationToken)
    {
        await using var connection = await Database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, FindSql, server);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < LinuxInventoryParser.Sections.Length; i++)
        {
            if (!reader.IsDBNull(3 + i))
                sections[LinuxInventoryParser.Sections[i]] = reader.GetString(3 + i);
        }

        return new LinuxSnapshot
        {
            Server = reader.GetString(0),
            CollectedAt = reader.GetUtc(1),
            Sections = sections,
            Notes = SectionNote.Read(reader.IsDBNull(2) ? null : reader.GetString(2)),
        };
    }

    public async Task UpsertAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var connection = await Database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, UpsertSql, snapshot.Server);
        command.Parameters.Add(new SqlParameter("@collected", SqlDbType.DateTime2) { Value = snapshot.CollectedAt.UtcDateTime });
        foreach (var section in LinuxInventoryParser.Sections)
            AddJson("@" + section, snapshot.Sections.GetValueOrDefault(section));
        AddJson("@notes", SectionNote.Write(snapshot.Notes));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        void AddJson(string name, string? json)
            => command.Parameters.Add(new SqlParameter(name, SqlDbType.VarChar, -1) { Value = (object?)json ?? DBNull.Value });
    }
}
