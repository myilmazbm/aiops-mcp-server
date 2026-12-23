using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.LabTests;

/// <summary>
/// Real-database tests for the inventory (DbUp migrations, MERGE upserts, search) against
/// SQL Server LocalDB, or the server in AIOPS_SQL_SERVER, where the account that runs them must
/// be allowed to create databases. Every test creates a database of its own and drops it; no
/// other one is touched. Skipped without a server. Not run in CI.
/// </summary>
public sealed class SqlInventoryRepositoryTests : IDisposable
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("AIOPS_SQL_SERVER");

    private static readonly Lazy<bool> Available = new(() =>
    {
        try
        {
            using var connection = new SqlConnection(ConnectionTo("master"));
            connection.Open();
            return true;
        }
        // A server that was asked for and does not answer is a failure, not a reason to skip.
        catch (Exception) when (string.IsNullOrEmpty(Server))
        {
            return false;
        }
    });

    // Not a fixed name: on a shared server, dropping it could hit the database of somebody else.
    private readonly string _databaseName = $"AiOpsInventoryLabTest_{Guid.NewGuid():N}";

    private string ConnectionString => ConnectionTo(_databaseName);

    /// <summary>With the options that Install-AiOpsMcp.ps1 writes.</summary>
    private static string ConnectionTo(string database)
        => $"Server={(string.IsNullOrEmpty(Server) ? @"(localdb)\MSSQLLocalDB" : Server)};Database={database};Integrated Security=true;TrustServerCertificate=true";

    private InventoryDatabase CreateDatabase()
        => new(
            Options.Create(new InventoryOptions { SqlConnectionString = ConnectionString }),
            NullLogger<InventoryDatabase>.Instance);

    private SqlInventoryRepository CreateRepository() => new(CreateDatabase());

    private static void RunOnMaster(string sql)
    {
        using var connection = new SqlConnection(ConnectionTo("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public SqlInventoryRepositoryTests()
    {
        if (Available.Value)
            RunOnMaster($"CREATE DATABASE {_databaseName} COLLATE SQL_Latin1_General_CP1_CI_AS;");
    }

    public void Dispose()
    {
        if (!Available.Value)
            return;

        SqlConnection.ClearAllPools();
        RunOnMaster($"""
            IF DB_ID(N'{_databaseName}') IS NOT NULL
            BEGIN
                ALTER DATABASE {_databaseName} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {_databaseName};
            END
            """);
    }

    private static InventorySnapshot Snapshot(string server, string serviceName) => new()
    {
        Server = server,
        CollectedAt = DateTimeOffset.UtcNow,
        Services = [new ServiceDto { Name = serviceName, Status = "Running" }],
        Software = [new SoftwareDto { Name = "App", Version = "1.0" }],
    };

    private (int Rows, string? ServicesJson) ReadRow(string server)
    {
        using var connection = new SqlConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*), MAX(Services) FROM dbo.ServerInventory WHERE ServerName = @s";
        command.Parameters.AddWithValue("@s", server);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    [SkippableFact]
    public async Task Migration_and_upsert_round_trip()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = CreateRepository();

        // Insert path (also applies the DbUp migration on first touch)
        await repository.UpsertAsync(Snapshot("SRV-A", "WinRM"), CancellationToken.None);
        var (rows, json) = ReadRow("SRV-A");
        Assert.Equal(1, rows);
        Assert.Contains("WinRM", json);

        // Update path: still one row, content replaced, no history
        await repository.UpsertAsync(Snapshot("SRV-A", "Spooler"), CancellationToken.None);
        (rows, json) = ReadRow("SRV-A");
        Assert.Equal(1, rows);
        Assert.Contains("Spooler", json);
        Assert.DoesNotContain("WinRM", json);
    }

    [SkippableFact]
    public async Task Concurrent_upserts_for_the_same_server_do_not_violate_the_primary_key()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = CreateRepository();

        // Without HOLDLOCK on the MERGE this races into duplicate-key errors.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            repository.UpsertAsync(Snapshot("SRV-RACE", $"svc{i}"), CancellationToken.None)));

        var (rows, _) = ReadRow("SRV-RACE");
        Assert.Equal(1, rows);
    }

    [SkippableFact]
    public async Task A_failed_section_keeps_the_previous_good_value_on_update()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = CreateRepository();

        await repository.UpsertAsync(Snapshot("SRV-KEEP", "WinRM"), CancellationToken.None);

        // Next sweep: Services failed to collect (null). The MERGE must keep yesterday's JSON.
        await repository.UpsertAsync(
            new InventorySnapshot { Server = "SRV-KEEP", CollectedAt = DateTimeOffset.UtcNow, Software = [] },
            CancellationToken.None);

        var (rows, json) = ReadRow("SRV-KEEP");
        Assert.Equal(1, rows);
        Assert.Contains("WinRM", json); // not erased by the NULL

        // An empty-but-collected section ('[]') DOES overwrite.
        await repository.UpsertAsync(
            new InventorySnapshot { Server = "SRV-KEEP", CollectedAt = DateTimeOffset.UtcNow, Services = [] },
            CancellationToken.None);
        (_, json) = ReadRow("SRV-KEEP");
        Assert.Equal("[]", json);
    }

    [SkippableFact]
    public async Task Sections_not_collected_are_stored_as_null()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = CreateRepository();

        await repository.UpsertAsync(
            new InventorySnapshot { Server = "SRV-NULLS", CollectedAt = DateTimeOffset.UtcNow },
            CancellationToken.None);

        var (rows, json) = ReadRow("SRV-NULLS");
        Assert.Equal(1, rows);
        Assert.Null(json);
    }

    // --- Linux ---

    private static LinuxSnapshot LinuxSnapshot(string server, DateTimeOffset collectedAt, params string[] packages) => new()
    {
        Server = server,
        CollectedAt = collectedAt,
        Sections = new Dictionary<string, string>
        {
            ["software"] = System.Text.Json.JsonSerializer.Serialize(packages),
            ["timers"] = "[]",
        },
        Notes = new Dictionary<string, SectionNote> { ["ports"] = new("ss is not installed", null, Incomplete: true) },
    };

    [SkippableFact]
    public async Task Linux_snapshot_round_trip()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = new SqlLinuxInventoryRepository(CreateDatabase());
        var night = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.FromHours(3));

        Assert.Null(await repository.FindAsync("lnx01", CancellationToken.None));
        await repository.UpsertAsync(LinuxSnapshot("lnx01", night, "old 1"), CancellationToken.None);
        await repository.UpsertAsync(LinuxSnapshot("LNX01", night.AddDays(1), "libstdc++6 13", "ğ 1"), CancellationToken.None);

        var stored = await repository.FindAsync("lnx01", CancellationToken.None);
        Assert.Equal(["libstdc++6 13", "ğ 1"], stored!.Read<string[]>("software")!); // varchar, so only through the escapes
        Assert.Equal(["software", "timers"], stored.Sections.Keys.Order());
        Assert.Equal(new SectionNote("ss is not installed", null, Incomplete: true), Assert.Single(stored.Notes).Value);
        // Not shifted by the offset of this machine.
        Assert.Equal(night.AddDays(1), stored.CollectedAt);
        Assert.Equal(TimeSpan.Zero, stored.CollectedAt.Offset);

        // A column of a section that is gone from the snapshot is cleared, unlike in the Windows table.
        await repository.UpsertAsync(stored with { Sections = new Dictionary<string, string>(), Notes = new Dictionary<string, SectionNote>() }, CancellationToken.None);
        stored = await repository.FindAsync("lnx01", CancellationToken.None);
        Assert.Empty(stored!.Sections);
        Assert.Empty(stored.Notes);

        Assert.Single(await repository.ListServersAsync(CancellationToken.None));
        await repository.DeleteAsync("lnx01", CancellationToken.None);
        Assert.Empty(await repository.ListServersAsync(CancellationToken.None));
    }

    [SkippableFact]
    public async Task A_database_of_an_earlier_version_gets_the_linux_table_and_keeps_its_rows()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        await CreateRepository().UpsertAsync(Snapshot("SRV-OLD", "WinRM"), CancellationToken.None);
        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE dbo.LinuxInventory; DELETE FROM dbo.SchemaVersions WHERE ScriptName LIKE N'%0002%';";
            await command.ExecuteNonQueryAsync();
        }

        await new SqlLinuxInventoryRepository(CreateDatabase()).UpsertAsync(LinuxSnapshot("lnx01", DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal(1, ReadRow("SRV-OLD").Rows);
    }

    [SkippableFact]
    public async Task The_search_reads_both_tables()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var database = CreateDatabase();
        var night = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero);
        // One name, two servers.
        await new SqlInventoryRepository(database).UpsertAsync(Snapshot("web01", "WinRM") with { CollectedAt = night }, CancellationToken.None);
        await new SqlLinuxInventoryRepository(database).UpsertAsync(LinuxSnapshot("web01", night, "nginx 1"), CancellationToken.None);

        var rows = new List<StoredServer>();
        await foreach (var row in new SqlStoredInventory(database).ReadAsync(CancellationToken.None))
            rows.Add(row);

        Assert.Equal([("linux", "web01", night), ("windows", "web01", night)], rows.Select(r => (r.Platform, r.Server, r.CollectedAt)));
        Assert.Equal("[\"nginx 1\"]", rows[0].Software);
        Assert.Null(rows[0].Services);
        Assert.Contains("ss is not installed", rows[0].Notes);
        Assert.Contains("WinRM", rows[1].Services);
        Assert.Null(rows[1].Notes);
    }

    // --- One night, from the answer of the role to the answer of the tool ---

    private async Task<SearchInventoryResult> SearchAsync(InventoryDatabase database, string[] servers, string query)
        => await FleetSearchTool.SearchInventory(
            null!, null!, new SqlStoredInventory(database), // no Qdrant: only the literal search
            Options.Create(new InventoryOptions { SqlConnectionString = ConnectionString }),
            Options.Create(new LinuxOptions { Servers = servers }), NullLoggerFactory.Instance, query, CancellationToken.None);

    [SkippableFact]
    public async Task A_night_is_stored_searched_and_forgotten()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var database = CreateDatabase();
        // As many packages as the largest installations have.
        var many = Enumerable.Range(0, 4000).Select(i => $"package-{i:D4}\t1.{i}-1.el9").ToArray();

        Task SweepAsync(string[] servers, Func<string, LinuxCallResult> answer) => new LinuxInventorySweep(
            new FakeLinuxRole(answer), new SqlLinuxInventoryRepository(database), new NoOpInventoryIndexer(),
            Options.Create(new LinuxOptions { Servers = servers, KnownHostsFile = @"C:\known_hosts" }),
            NullLogger<LinuxInventorySweep>.Instance).SweepOnceAsync(CancellationToken.None);

        string[] servers = ["lnx01.contoso.local", "lnx02.contoso.local", "lnx03.contoso.local"];
        await SweepAsync(servers, s => s.StartsWith("lnx03", StringComparison.Ordinal)
            ? FakeLinuxRole.Unreachable(s)
            : FakeLinuxRole.Healthy(s, s.StartsWith("lnx01", StringComparison.Ordinal) ? [.. many, "libstdc++\t11.5.0-5.el9"] : ["openssl-libs\t3.2.2-6.el9"]));

        // "+" is an escape sequence in the stored JSON.
        var found = await SearchAsync(database, servers, "\"libstdc++\"");
        var hit = Assert.Single(found.Results);
        Assert.Equal(("lnx01.contoso.local", "linux"), (hit.Server, hit.Platform));
        Assert.Equal("software libstdc++ 11.5.0-5.el9", Assert.Single(hit.Matches!));
        Assert.Contains(found.Notes!, n => n.Contains("No stored inventory yet: lnx03.contoso.local", StringComparison.Ordinal));
        Assert.Equal(2, (await SearchAsync(database, servers, "\"port 22\"")).ServersWithMatches);

        // The next night no server can list its packages and the first has left the configuration.
        await SweepAsync(servers[1..], s => FakeLinuxRole.Healthy(s));
        found = await SearchAsync(database, servers[1..], "\"openssl 3.2.2\"");
        Assert.Equal("lnx02.contoso.local", Assert.Single(found.Results).Server);
        Assert.Contains(found.Notes!, n => n.StartsWith("Incomplete: lnx02.contoso.local (software: rows of", StringComparison.Ordinal));
        Assert.Equal(servers[1..], (await new SqlLinuxInventoryRepository(database).ListServersAsync(CancellationToken.None)).Order());
    }
}
