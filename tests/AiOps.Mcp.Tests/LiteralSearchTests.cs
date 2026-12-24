using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;

namespace AiOps.Mcp.Tests;

/// <summary>Stored rows without a database, as the nightly sweep writes them.</summary>
internal sealed class FakeStoredInventory(params StoredServer[] rows) : IStoredInventory
{
    public bool Configured { get; init; } = true;
    public Exception? Failure { get; init; }
    public int Reads { get; private set; }

    public async IAsyncEnumerable<StoredServer> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Reads++;
        await Task.Yield();
        if (Failure is not null)
            throw Failure;
        foreach (var row in rows)
            yield return row;
    }

    public static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static StoredServer Linux(string server, params string[] packages)
        => new("linux", server, Now.AddHours(-3), "[]", JsonSerializer.Serialize(packages, LinuxSnapshot.Json), "[]", null);

    public static StoredServer Windows(string server, params SoftwareDto[] software)
        => new("windows", server, Now.AddHours(-3), "[]", JsonSerializer.Serialize(software, JsonSerializerOptions.Web), "[]", null);
}

public class LiteralSearchTests
{
    private static readonly DateTimeOffset Now = FakeStoredInventory.Now;

    private static Task<LiteralResult> Run(string query, string[] linux, string[] windows, params StoredServer[] rows)
        => LiteralSearch.RunAsync(new FakeStoredInventory(rows), LiteralQuery.Parse(query), linux, windows, Now, CancellationToken.None);

    private static string LinuxJson<T>(params T[] rows) => JsonSerializer.Serialize(rows, LinuxSnapshot.Json);
    private static string WindowsJson<T>(params T[] rows) => JsonSerializer.Serialize(rows, JsonSerializerOptions.Web);

    [Fact]
    public async Task Packages_services_and_ports_of_a_linux_server()
    {
        var row = FakeStoredInventory.Linux("lnx01", "nginx-core 1:1.20.1-14.el8", "bash 5", "nginx 1:1.20.1-14.el8") with
        {
            Services = LinuxJson(new LinuxService { Name = "nginx.service", State = "active", StartType = "enabled" }, new LinuxService { Name = "sshd.service" }),
            Ports = LinuxJson(
                new LinuxPort { Protocol = "tcp", Port = 8443, Address = "0.0.0.0", Unit = "nginx.service", User = "root" },
                new LinuxPort { Protocol = "udp", Port = 53, Address = "192.0.2.1", User = "named" }),
        };

        var nginx = Assert.Single((await Run("\"nginx\"", ["lnx01"], [], row)).Hits);
        Assert.Equal(("linux", "lnx01", row.CollectedAt), (nginx.Platform, nginx.Server, nginx.CollectedAt));
        Assert.Equal(
        [
            "software nginx 1:1.20.1-14.el8", "software nginx-core 1:1.20.1-14.el8",
            "service nginx.service (active, enabled)", "port 8443/tcp on 0.0.0.0 (nginx.service)",
        ], nginx.Matches);
        Assert.Equal(["port 53/udp on 192.0.2.1 (named)"], (await Run("\"53/udp\"", ["lnx01"], [], row)).Hits.Single().Matches);
    }

    [Fact]
    public async Task Programs_services_and_ports_of_a_windows_server()
    {
        var row = FakeStoredInventory.Windows("srv1", new SoftwareDto { Name = "Microsoft SQL Server 2019 (64-bit)", Version = "15.0.2000.5", InstallDate = new DateOnly(2026, 1, 2) }) with
        {
            Services = WindowsJson(new ServiceDto { Name = "MSSQLSERVER", DisplayName = "SQL Server (MSSQLSERVER)", Status = "Running", StartType = "Automatic" }),
            Ports = WindowsJson(new ListeningPortDto { Port = 1433, Address = "::", Pid = 4, ProcessName = "sqlservr" }),
        };

        var hit = Assert.Single((await Run("\"sql server\" \"port 1433\"", [], ["srv1"], row)).Hits);

        Assert.Equal("windows", hit.Platform);
        Assert.Equal(
        [
            "software Microsoft SQL Server 2019 (64-bit) 15.0.2000.5",
            "service MSSQLSERVER SQL Server (MSSQLSERVER) (Running, Automatic)", "port 1433/tcp on :: (sqlservr)",
        ], hit.Matches);
    }

    [Fact]
    public async Task Only_configured_servers_count_and_carry_the_configured_spelling()
    {
        var result = await Run("nginx", ["WEB01", "lnx02"], ["web01"],
            FakeStoredInventory.Linux("web01", "nginx 1"), FakeStoredInventory.Windows("Web01", new SoftwareDto { Name = "nginx" }),
            FakeStoredInventory.Linux("retired", "nginx 1"), FakeStoredInventory.Windows("lnx02", new SoftwareDto { Name = "nginx" }));

        // A Linux and a Windows server of one name are two servers.
        Assert.Equal([("linux", "WEB01"), ("windows", "web01")], result.Hits.Select(h => (h.Platform, h.Server)));
        Assert.Equal(2, result.Total);
        Assert.Equal(["lnx02"], result.Missing);
    }

    [Fact]
    public async Task Long_lists_are_cut_and_counted()
    {
        var names = Enumerable.Range(0, 60).Select(i => $"lnx{i:00}").ToArray();
        var rows = names.Select(n => FakeStoredInventory.Linux(n, [.. Enumerable.Range(10, 8).Select(i => $"nginx-mod-{i} 1"), "nginx 1", $"nginx-{new string('x', 300)} 1"])).Reverse().ToArray();

        var result = await Run("nginx", names, [], rows);

        Assert.Equal((LiteralSearch.MaxServers, 60), (result.Hits.Count, result.Total));
        Assert.Equal(names[..50], result.Hits.Select(h => h.Server));
        Assert.Equal(["software nginx 1", "software nginx-mod-10 1", "software nginx-mod-11 1", "software nginx-mod-12 1", "software nginx-mod-13 1", "and 5 more"], result.Hits[0].Matches);
        Assert.Equal(200, (await Run("\"xxx\"", names, [], rows)).Hits[0].Matches.Single().Length);
    }

    [Fact]
    public async Task Servers_that_fit_more_of_the_quoted_texts_come_first()
    {
        var result = await Run("\"nginx\" \"php\"", ["a", "b", "c"], [],
            FakeStoredInventory.Linux("a", "nginx 1", "nginx-core 1"), FakeStoredInventory.Linux("b", "bash 1"), FakeStoredInventory.Linux("c", "nginx 1", "php 8"));

        Assert.Equal(["c", "a"], result.Hits.Select(h => h.Server));
        Assert.Equal([("nginx", 2), ("php", 1)], result.PerText);
    }

    [Fact]
    public async Task A_text_with_many_matches_hides_neither_another_text_nor_a_service_or_port()
    {
        var row = FakeStoredInventory.Linux("a", [.. Enumerable.Range(1, 7).Select(i => $"nginx-mod-{i} 1"), "nginx 1", "apache-commons-log4j-extras 1"]) with
        {
            Services = LinuxJson(new LinuxService { Name = "nginx.service" }),
            Ports = LinuxJson(new LinuxPort { Protocol = "tcp", Port = 8443, Address = "0.0.0.0", Unit = "nginx.service" }),
        };

        async Task<IReadOnlyList<string>> Matches(string query) => (await Run(query, ["a"], [], row)).Hits.Single().Matches;
        const string port = "port 8443/tcp on 0.0.0.0 (nginx.service)";

        Assert.Equal(["software nginx 1", "software nginx-mod-1 1", "software nginx-mod-2 1", "service nginx.service", port, "and 5 more"], await Matches("nginx"));
        Assert.Equal(["software nginx 1", "software nginx-mod-1 1", "software apache-commons-log4j-extras 1", "service nginx.service", port, "and 6 more"],
            await Matches("\"nginx\" \"port 8443\" \"log4j\""));
    }

    [Fact]
    public async Task A_text_that_fits_many_servers_does_not_hide_the_servers_of_another()
    {
        var names = Enumerable.Range(0, 60).Select(i => $"lnx{i:00}").ToArray();

        var result = await Run("\"nginx\" \"log4j\" \"php\"", [.. names, "zeta"], [],
            [.. names.Select(n => FakeStoredInventory.Linux(n, "nginx 1")), FakeStoredInventory.Linux("zeta", "log4j 2")]);

        Assert.Equal([.. names[..49], "zeta"], result.Hits.Select(h => h.Server));
        Assert.Equal([("nginx", 60), ("log4j", 1), ("php", 0)], result.PerText);
    }

    [Fact]
    public async Task Rows_kept_from_an_earlier_run_carry_their_date()
    {
        var kept = new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero);
        var row = FakeStoredInventory.Linux("lnx05", "nginx 1") with
        {
            Services = LinuxJson(new LinuxService { Name = "chronyd.service" }),
            Notes = JsonSerializer.Serialize(new Dictionary<string, SectionNote>
            {
                ["software"] = new("rpm did not finish within 15 s", kept, Incomplete: false),
                ["disks"] = new("lsblk is not installed", null, Incomplete: true),
            }, LinuxSnapshot.Json),
        };

        var software = await Run("nginx", ["lnx05"], [], row);
        Assert.Equal(kept, software.Hits.Single().CollectedAt);
        // Disks are not searched, so what is missing there is not a gap.
        Assert.Equal(["lnx05 (software: rows of 2026-12-19)"], software.Incomplete);
        Assert.Equal(row.CollectedAt, (await Run("chronyd", ["lnx05"], [], row)).Hits.Single().CollectedAt);
    }

    [Fact]
    public async Task So_do_the_kept_rows_of_a_windows_server()
    {
        var kept = new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero);
        var row = FakeStoredInventory.Windows("srv1", new SoftwareDto { Name = "7-Zip" }) with
        {
            Ports = null,
            Notes = SectionNote.Write(new Dictionary<string, SectionNote>
            {
                ["software"] = new("Access denied", kept, Incomplete: false),
                ["ports"] = new("Invalid class", null, Incomplete: true),
            }),
        };

        var result = await Run("7-zip", [], ["srv1"], row);

        Assert.Equal(kept, result.Hits.Single().CollectedAt);
        Assert.Equal(["srv1 (software: rows of 2026-12-19; ports: missing)"], result.Incomplete);
    }

    [Fact]
    public async Task Kept_rows_that_had_been_cut_say_both()
    {
        var row = FakeStoredInventory.Windows("srv1", [.. Enumerable.Range(0, 500).Select(i => new SoftwareDto { Name = $"app{i}" })]) with
        {
            Notes = SectionNote.Write(new Dictionary<string, SectionNote>
            {
                ["software"] = new("Access denied", new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero), Incomplete: true),
            }),
        };

        var result = await Run("nginx", [], ["srv1"], row);

        Assert.Equal(["srv1 (software: rows of 2026-12-19; software: only the first 500 rows are stored)"], result.Incomplete);
    }

    [Fact]
    public async Task Everything_that_makes_no_hit_doubtful_is_named()
    {
        var full = FakeStoredInventory.Windows("full", [.. Enumerable.Range(0, 500).Select(i => new SoftwareDto { Name = $"app{i}" })]);
        var old = Now.AddHours(-49);
        var result = await Run("nginx", ["never", "broken", "partly", "old", "good"], ["full"],
            FakeStoredInventory.Linux("broken", "nginx 1") with { Ports = "[{" },
            FakeStoredInventory.Linux("partly", "nginx 1") with { Services = null },
            FakeStoredInventory.Linux("old", "nginx 1") with { CollectedAt = old },
            FakeStoredInventory.Linux("good", "nginx 1") with { CollectedAt = Now.AddHours(-47) },
            full);

        Assert.Equal(["never"], result.Missing);
        Assert.Equal(["broken (unreadable)", "full (software: only the first 500 rows are stored)", "partly (services: missing)"], result.Incomplete);
        Assert.Equal([$"old ({old:yyyy-MM-dd})"], result.Stale);
        Assert.Equal(["good", "old", "partly"], result.Hits.Select(h => h.Server));
    }
}
