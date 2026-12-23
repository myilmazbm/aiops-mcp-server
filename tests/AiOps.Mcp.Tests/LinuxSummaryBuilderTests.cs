using System.Globalization;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;

namespace AiOps.Mcp.Tests;

public class LinuxSummaryBuilderTests
{
    private static LinuxService Service(string name, string? startType, string subState = "running")
        => new() { Name = name, State = "active", SubState = subState, StartType = startType };

    private static LinuxPort Port(int port, string address = "0.0.0.0", string? unit = null, string? user = "root", string protocol = "tcp")
        => new() { Protocol = protocol, Port = port, Address = address, Unit = unit, User = user };

    private static LinuxPackage Package(string name, string version = "1.0-1") => new() { Name = name, Version = version };

    private static readonly GetLinuxInventoryResult Server = new()
    {
        Server = "lnx01.contoso.local",
        Status = "ok",
        Os = new LinuxOs
        {
            Name = "Oracle Linux Server 8.10", Kernel = "5.15.0-206.el8uek.x86_64", Architecture = "x86_64", Virtualization = "microsoft",
            Hardware = "Microsoft Corporation Virtual Machine", Timezone = "Europe/Istanbul", BootTime = DateTimeOffset.UnixEpoch, RebootRequired = false,
        },
        Services =
        [
            Service("sshd.service", "enabled"), Service("nginx.service", "disabled"), Service("chronyd.service", "enabled"),
            Service("stopped.service", "enabled", "dead"),
            Service("postgresql@.service", "enabled", "dead"), Service("postgresql@16-main.service", null),
            Service("user@.service", "static", "dead"), Service("user@1000.service", null),
            Service("sshd@.service", "static", "dead"), Service("sshd@3-192.0.2.1:22-192.0.2.9:50122.service", null),
            Service("run-r12ab.service", "transient"), Service("dbus.service", "static"),
            // Started by its socket, stopped when idle; and a template with an enabled instance.
            Service("sssd-kcm.service", "indirect"),
            Service("openvpn-server@.service", "indirect", "dead"), Service("openvpn-server@office.service", null),
        ],
        Ports =
        [
            Port(443, unit: "nginx.service"), Port(443, "[::]", "nginx.service"), Port(22, unit: "sshd.socket"),
            Port(53, unit: "named.service", protocol: "udp"), Port(8080, unit: "docker-0a1b.scope", user: "app"), Port(9000, user: null),
            Port(6010, "127.0.0.1"), Port(6011, "[::1]"), Port(5353, "127.0.0.53%lo", protocol: "udp"), Port(45123, unit: "rpc.service"),
        ],
        Software = [Package("bash"), Package("nginx", "1:1.20.1-14.el8")],
        Timers = [new LinuxTimer { Name = "logrotate.timer", NextRun = DateTimeOffset.UnixEpoch }, new LinuxTimer { Name = "run-r1.timer" }],
        Disks = [new LinuxDisk { Name = "sda" }],
        Network = new LinuxNetwork { Interfaces = [new LinuxInterface { Name = "eth0", Addresses = ["192.0.2.10/24"] }], DefaultGateways = [], DnsServers = [], SearchDomains = [] },
    };

    private static string Build(GetLinuxInventoryResult result) => LinuxSummaryBuilder.Build(LinuxSnapshot.From(result, DateTimeOffset.UtcNow));

    private static string Packages(params string[] names)
        => Build(Server with { Software = names.Select(n => Package(n)).ToList() }).Split('\n').Single(l => l.StartsWith("packages: ", StringComparison.Ordinal))["packages: ".Length..];

    [Fact]
    public void Summary_of_a_server()
        => Assert.Equal("""
            server: lnx01.contoso.local (Linux)
            os: Oracle Linux Server 8.10; kernel 5.15.0-206.el8uek.x86_64; x86_64; virtualization microsoft; Microsoft Corporation Virtual Machine
            listening ports: 22 (sshd); 53/udp (named); 443 (nginx); 8080 (app); 9000
            running services: chronyd; nginx; openvpn-server@office; postgresql@16-main; sshd
            timers: logrotate
            software: 2 packages
            packages: bash; nginx

            """, Build(Server));

    [Fact]
    public void What_changes_by_itself_does_not_change_the_text()
    {
        var later = Server with
        {
            Os = Server.Os! with { BootTime = DateTimeOffset.UtcNow, RebootRequired = true },
            Services = Server.Services!.Where(s => !s.Name.StartsWith("user@1000", StringComparison.Ordinal) && s.Name != "sssd-kcm.service")
                .Append(Service("user@1001.service", null)).Append(Service("sshd@4-192.0.2.1:22-192.0.2.7:40000.service", null))
                .Append(Service("run-u7.service", "transient")).Reverse().ToList(),
            Ports = Server.Ports!.Where(p => p.Port is not (6010 or 45123 or 8080))
                .Append(Port(6012, "127.0.0.1")).Append(Port(51000, unit: "rpc.service")).Append(Port(8080, unit: "docker-9f8e.scope", user: "app")).Reverse().ToList(),
            Timers = [new LinuxTimer { Name = "run-r2.timer" }, new LinuxTimer { Name = "logrotate.timer", LastRun = DateTimeOffset.UtcNow }],
            Software = [Package("nginx", "1:1.20.2-1.el8"), Package("bash", "2")],
        };

        Assert.Equal(Build(Server), Build(later));
    }

    [Fact]
    public void Packages_that_say_nothing_about_the_role_are_left_out()
    {
        Assert.Equal("httpd; php", Packages("php", "php-fpm", "php-mysqlnd", "httpd", "httpd-devel", "libxml2", "python3-dnf", "kernel-core", "glibc", "selinux-policy-doc"));
        // Only a package that is really there makes another one its addition.
        Assert.Equal("java-17-openjdk; mysql-community-server; postgresql16",
            Packages("java-17-openjdk", "java-17-openjdk-headless", "mysql-community-server", "postgresql16", "postgresql16-server"));
    }

    [Fact]
    public void A_full_summary_ends_with_a_whole_entry_and_starts_with_the_role()
    {
        var names = Enumerable.Range(0, 2000).Select(i => $"package{i:0000}").ToList();
        var summary = Build(Server with { Software = names.Select(n => Package(n)).ToList() });

        Assert.InRange(summary.Length, InventorySummaryBuilder.MaxLength - 20, InventorySummaryBuilder.MaxLength);
        Assert.Contains(summary.TrimEnd('\n').Split("; ")[^1], names);
        Assert.Contains("software: 2000 packages", summary, StringComparison.Ordinal);
        var shown = summary[..AiOps.Mcp.Tools.SearchInventory.SearchInventoryTool.MaxSummaryLength];
        Assert.Contains("Oracle Linux", shown, StringComparison.Ordinal);
        Assert.Contains("443 (nginx)", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_names_cannot_break_the_limit()
    {
        var summary = Build(Server with
        {
            Ports = Enumerable.Range(1, 100).Select(i => Port(i, unit: new string('u', 200) + ".service")).ToList(),
            Timers = Enumerable.Range(1, 50).Select(i => new LinuxTimer { Name = $"{i}{new string('t', 200)}.timer" }).ToList(),
        });

        Assert.True(summary.Length <= InventorySummaryBuilder.MaxLength);
    }

    [Fact]
    public void Sections_that_are_not_known_give_no_line()
    {
        var summary = Build(new GetLinuxInventoryResult { Server = "lnx01", Status = "partial", Timers = [], Ports = [Port(22)] });

        Assert.Equal("server: lnx01 (Linux)\nlistening ports: 22 (root)\n", summary);
    }

    [Fact]
    public void Kept_rows_give_the_same_text_as_before()
    {
        var before = LinuxSnapshot.From(Server, DateTimeOffset.UtcNow.AddDays(-1));
        var failed = LinuxSnapshot.From(Server with { Software = null, SectionErrors = new Dictionary<string, string> { ["software"] = "rpm failed" } }, DateTimeOffset.UtcNow);

        Assert.Equal(LinuxSummaryBuilder.Build(before), LinuxSummaryBuilder.Build(failed.MergedWith(before)));
    }

    [Fact]
    public void Text_is_the_same_under_a_turkish_culture()
    {
        var expected = Build(Server);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Assert.Equal(expected, Build(Server));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
