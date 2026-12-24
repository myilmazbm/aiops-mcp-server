using System.Management.Automation;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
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

    private static WindowsSnapshot Snapshot(string server, string serviceName) => WithoutNotes(new()
    {
        Server = server,
        CollectedAt = DateTimeOffset.UtcNow,
        Services = [new ServiceDto { Name = serviceName, Status = "Running" }],
        Software = [new SoftwareDto { Name = "App", Version = "1.0" }],
    });

    private static WindowsSnapshot WithoutNotes(InventorySnapshot inventory) => new(inventory, new Dictionary<string, SectionNote>());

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
            WithoutNotes(new() { Server = "SRV-KEEP", CollectedAt = DateTimeOffset.UtcNow, Software = [] }),
            CancellationToken.None);

        var (rows, json) = ReadRow("SRV-KEEP");
        Assert.Equal(1, rows);
        Assert.Contains("WinRM", json); // not erased by the NULL

        // An empty-but-collected section ('[]') DOES overwrite.
        await repository.UpsertAsync(
            WithoutNotes(new() { Server = "SRV-KEEP", CollectedAt = DateTimeOffset.UtcNow, Services = [] }),
            CancellationToken.None);
        (_, json) = ReadRow("SRV-KEEP");
        Assert.Equal("[]", json);
    }

    [SkippableFact]
    public async Task Sections_not_collected_are_stored_as_null()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = CreateRepository();

        await repository.UpsertAsync(WithoutNotes(new() { Server = "SRV-NULLS", CollectedAt = DateTimeOffset.UtcNow }), CancellationToken.None);

        var (rows, json) = ReadRow("SRV-NULLS");
        Assert.Equal(1, rows);
        Assert.Null(json);
    }

    [SkippableFact]
    public async Task Every_section_and_note_comes_back_as_it_was_stored()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var repository = CreateRepository();
        var night = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.FromHours(3));
        var stored = new WindowsSnapshot(
            new InventorySnapshot
            {
                Server = "SRV-ALL",
                CollectedAt = night,
                Services = [new ServiceDto { Name = "Spooler", DisplayName = "Yazdırma Biriktiricisi", Status = "Running", StartType = "Automatic" }],
                Software = [new SoftwareDto { Name = "Notepad++", Version = "8.6", InstallDate = new DateOnly(2026, 1, 2) }],
                Ports = [new ListeningPortDto { Port = 445, Address = "::", Pid = 4, ProcessName = "System" }],
                Gpo = [new GpoDto { Name = "Default Domain Policy" }],
                Hotfix = [new HotfixDto { Id = "KB1", InstalledOn = new DateOnly(2026, 12, 9) }],
                Certs = [],
                Tasks = null,
            },
            new Dictionary<string, SectionNote>
            {
                ["gpo"] = new("Erişim engellendi", night.AddDays(-1), Incomplete: false),
                ["tasks"] = new("Invalid class", null, Incomplete: true),
            });

        Assert.Null(await repository.FindAsync("srv-all", CancellationToken.None));
        await repository.UpsertAsync(stored, CancellationToken.None);
        var found = (await repository.FindAsync("srv-all", CancellationToken.None))!;

        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(stored.Inventory with { CollectedAt = night.ToUniversalTime() }), System.Text.Json.JsonSerializer.Serialize(found.Inventory));
        Assert.Equal(stored.Notes, found.Notes);

        // The notes go when everything could be read again.
        await repository.UpsertAsync(stored with { Notes = new Dictionary<string, SectionNote>() }, CancellationToken.None);
        Assert.Empty((await repository.FindAsync("SRV-ALL", CancellationToken.None))!.Notes);

        await repository.UpsertAsync(Snapshot("SRV-ALL2", "WinRM"), CancellationToken.None);
        Assert.Equal(["SRV-ALL"], await repository.ListServersAsync(night.AddSeconds(1), CancellationToken.None));
        Assert.Empty(await repository.ListServersAsync(night, CancellationToken.None));

        // Reached in the meantime: nothing is deleted, here or elsewhere.
        Assert.False(await repository.DeleteAsync("srv-all", night, _ => throw new InvalidOperationException("not to be called"), CancellationToken.None));
        // The rest cannot be deleted: the row stays for the next run.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.DeleteAsync("srv-all", night.AddSeconds(1), _ => throw new InvalidOperationException("qdrant down"), CancellationToken.None));
        Assert.Equal(2, (await repository.ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None)).Count);

        // A run that reaches the server while it is being deleted waits, and stores it again.
        Task? stores = null;
        Assert.True(await repository.DeleteAsync("srv-all", night.AddSeconds(1), async _ =>
        {
            stores = repository.UpsertAsync(stored with { Inventory = stored.Inventory with { CollectedAt = night.AddDays(9) } }, CancellationToken.None);
            await Task.Delay(500);
            Assert.False(stores.IsCompleted);
        }, CancellationToken.None));
        await stores!;
        Assert.Equal(night.AddDays(9), (await repository.FindAsync("SRV-ALL", CancellationToken.None))!.Inventory.CollectedAt);

        Assert.True(await repository.DeleteAsync("srv-all", DateTimeOffset.MaxValue, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal(["SRV-ALL2"], await repository.ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None));
    }

    /// <summary>As if the last run had been that much earlier.</summary>
    private async Task AgeAsync(string table, int days)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {table} SET CollectedAtUtc = DATEADD(day, -{days}, CollectedAtUtc);";
        await command.ExecuteNonQueryAsync();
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

        Assert.Single(await repository.ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None));
        Assert.True(await repository.DeleteAsync("lnx01", DateTimeOffset.MaxValue, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Empty(await repository.ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None));
    }

    [SkippableFact]
    public async Task A_database_of_an_earlier_version_gets_what_is_new_and_keeps_its_rows()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        await CreateRepository().UpsertAsync(Snapshot("SRV-OLD", "WinRM"), CancellationToken.None);
        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "DROP TABLE dbo.LinuxInventory; ALTER TABLE dbo.ServerInventory DROP COLUMN Notes; " +
                "DELETE FROM dbo.SchemaVersions WHERE ScriptName LIKE N'%0002%' OR ScriptName LIKE N'%0003%';";
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }

        await new SqlLinuxInventoryRepository(CreateDatabase()).UpsertAsync(LinuxSnapshot("lnx01", DateTimeOffset.UtcNow), CancellationToken.None);

        var old = await CreateRepository().FindAsync("SRV-OLD", CancellationToken.None);
        Assert.Equal("WinRM", Assert.Single(old!.Inventory.Services!).Name);
        Assert.Empty(old.Notes);
    }

    [SkippableFact]
    public async Task The_search_reads_both_tables()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var database = CreateDatabase();
        var night = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero);
        // One name, two servers.
        await new SqlInventoryRepository(database).UpsertAsync(
            new WindowsSnapshot(Snapshot("web01", "WinRM").Inventory with { CollectedAt = night }, new Dictionary<string, SectionNote> { ["ports"] = new("Invalid class", null, true) }),
            CancellationToken.None);
        await new SqlLinuxInventoryRepository(database).UpsertAsync(LinuxSnapshot("web01", night, "nginx 1"), CancellationToken.None);

        var rows = new List<StoredServer>();
        await foreach (var row in new SqlStoredInventory(database).ReadAsync(CancellationToken.None))
            rows.Add(row);

        Assert.Equal([("linux", "web01", night), ("windows", "web01", night)], rows.Select(r => (r.Platform, r.Server, r.CollectedAt)));
        Assert.Equal("[\"nginx 1\"]", rows[0].Software);
        Assert.Null(rows[0].Services);
        Assert.Contains("ss is not installed", rows[0].Notes);
        Assert.Contains("WinRM", rows[1].Services);
        Assert.Contains("Invalid class", rows[1].Notes);
    }

    // --- One night, from the answer of the role to the answer of the tool ---

    private async Task<SearchInventoryResult> SearchAsync(InventoryDatabase database, string[] servers, string query, params string[] windows)
        => await FleetSearchTool.SearchInventory(
            null!, null!, new SqlStoredInventory(database), // no Qdrant: only the literal search
            Options.Create(new InventoryOptions { SqlConnectionString = ConnectionString, Servers = windows }),
            Options.Create(new LinuxOptions { Servers = servers }), NullLoggerFactory.Instance, query, CancellationToken.None);

    /// <summary>Two programs and nothing else; the program list can be refused.</summary>
    private sealed class FakeWindowsServer(bool refuseSoftware) : IRemoteExecutor
    {
        public Task<ServerCallResult> InvokeAsync(string server, RemoteCommand command, CancellationToken cancellationToken)
        {
            var software = command.CommandName.EndsWith("Get-ItemProperty", StringComparison.Ordinal) && !command.Parameters.ContainsKey("Name");
            return Task.FromResult(software && refuseSoftware
                ? new ServerCallResult { Server = server, Status = ServerCallStatus.Error, Error = "Requested registry access is not allowed." }
                : new ServerCallResult
                {
                    Server = server,
                    Status = ServerCallStatus.Ok,
                    Output = software ? [PSObject.AsPSObject(new { DisplayName = "7-Zip", DisplayVersion = "24.8" }), PSObject.AsPSObject(new { DisplayName = "Notepad++", DisplayVersion = "8.6" })] : [],
                });
        }

        public Task<IReadOnlyList<ServerCallResult>> InvokeManyAsync(IReadOnlyList<string> servers, RemoteCommand command, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [SkippableFact]
    public async Task A_windows_night_is_stored_searched_and_forgotten()
    {
        Skip.IfNot(Available.Value, "No SQL Server");
        var database = CreateDatabase();
        var repository = new SqlInventoryRepository(database);
        using var provider = new ServiceCollection().AddSingleton<IInventoryRepository>(repository).BuildServiceProvider();

        async Task SweepAsync(string[] servers, bool refuseSoftware)
        {
            var linux = new LinuxInventorySweep(
                null!, null!, new NoOpInventoryIndexer(), Options.Create(new LinuxOptions()), NullLogger<LinuxInventorySweep>.Instance);
            using var night = new NightlyInventoryService(
                new InventoryCollector(new FakeWindowsServer(refuseSoftware)), provider, new NoOpInventoryIndexer(), linux,
                Options.Create(new InventoryOptions { SqlConnectionString = ConnectionString, Servers = servers }),
                Options.Create(new RemotingOptions()), NullLogger<NightlyInventoryService>.Instance);
            await night.SweepOnceAsync(CancellationToken.None);
        }

        string[] servers = ["srv1.contoso.local", "srv2.contoso.local"];
        await SweepAsync(servers, refuseSoftware: false);
        var first = (await SearchAsync(database, [], "\"notepad++\"", servers)).Results;
        Assert.Equal(servers, first.Select(r => r.Server).Order());

        // The next night the program list is refused, and the second server has left the configuration.
        await AgeAsync("dbo.ServerInventory", days: 1);
        await SweepAsync(["SRV1.contoso.local"], refuseSoftware: true);

        var found = await SearchAsync(database, [], "\"notepad++\"", servers[0]);
        Assert.Equal(first.Single(r => r.Server == servers[0]).CollectedAt!.Value.AddDays(-1), Assert.Single(found.Results).CollectedAt);
        Assert.Contains(found.Notes!, n => n.StartsWith("Incomplete: srv1.contoso.local (software: rows of", StringComparison.Ordinal));
        Assert.Equal(2, (await repository.ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None)).Count);

        // A week after its last run it is forgotten.
        await AgeAsync("dbo.ServerInventory", days: 7);
        await SweepAsync(["SRV1.contoso.local"], refuseSoftware: false);
        Assert.Equal(servers[0], Assert.Single(await repository.ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None)), ignoreCase: true);
    }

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

        // Eight days later no server can list its packages and the first has left the configuration.
        await AgeAsync("dbo.LinuxInventory", days: 8);
        await SweepAsync(servers[1..], s => FakeLinuxRole.Healthy(s));
        found = await SearchAsync(database, servers[1..], "\"openssl 3.2.2\"");
        Assert.Equal("lnx02.contoso.local", Assert.Single(found.Results).Server);
        Assert.Contains(found.Notes!, n => n.StartsWith("Incomplete: lnx02.contoso.local (software: rows of", StringComparison.Ordinal));
        Assert.Equal(servers[1..], (await new SqlLinuxInventoryRepository(database).ListServersAsync(DateTimeOffset.MaxValue, CancellationToken.None)).Order());
    }
}
