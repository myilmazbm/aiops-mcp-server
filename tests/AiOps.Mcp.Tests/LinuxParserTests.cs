using System.Globalization;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Tools.Linux;
using ModelContextProtocol;

namespace AiOps.Mcp.Tests;

/// <summary>Raw output as the tools of the supported distributions print it, with example names.</summary>
public class LinuxParserTests
{
    private static LinuxAnswer Answer(params string[] lines)
        => LinuxAnswer.Parse(string.Join('\n', ["aiops-reader 1", .. lines, ".", ""]))!;

    private static IEnumerable<string> Rows(string output)
        => output.Split('\n').Select(l => " " + l.TrimEnd('\r'));

    // ---- the frame ----------------------------------------------------------------------------

    [Fact]
    public void Sections_carry_rows_problems_and_the_truncation_mark()
    {
        var answer = Answer("#a", " one", "  two", "#b", " x", "~", "#c", "!ss is not installed");

        Assert.Equal(["one", " two"], answer["a"].Rows);
        Assert.True(answer["b"].Truncated);
        Assert.False(answer["a"].Truncated);
        Assert.Equal("ss is not installed", answer["c"].Problem);
        Assert.Equal("missing from the answer", answer["d"].Problem);
    }

    [Fact]
    public void Tool_output_cannot_pose_as_the_frame()
    {
        // A carriage return is not a line end here; ReadLine would have started a new section.
        var answer = Answer("#a", " #b", " .", " evil\r#b\r injected");

        Assert.Equal(["#b", ".", "evil\r#b\r injected"], answer["a"].Rows);
        Assert.Empty(answer["b"].Rows);
    }

    [Fact]
    public void An_answer_cut_by_the_size_limit_drops_the_half_line()
    {
        var answer = LinuxAnswer.Parse("aiops-reader 1\n#a\n one\n two is cu")!;

        Assert.Equal(["one"], answer["a"].Rows);
        Assert.True(answer["a"].Truncated);
        Assert.Contains("size limit", answer["b"].Problem, StringComparison.Ordinal);
    }

    // ---- logs -----------------------------------------------------------------------------------

    [Fact]
    public void Journal_entry_of_a_service()
    {
        var entry = LinuxLogParser.Parse(
            """{"PRIORITY":"3","_SYSTEMD_UNIT":"sshd.service","SYSLOG_IDENTIFIER":"sshd","_PID":"4711","_COMM":"sshd-session","MESSAGE":"error: Bağlantı kesildi \"x\"\nline 2","__REALTIME_TIMESTAMP":"1700000003123456"}""", 500)!;

        Assert.Equal(new DateTimeOffset(2023, 11, 14, 22, 13, 23, TimeSpan.Zero).AddTicks(1234560), entry.Time);
        Assert.Equal("err", entry.Priority);
        Assert.Equal("sshd.service", entry.Unit);
        Assert.Equal("sshd", entry.Source);
        Assert.Equal(4711, entry.Pid);
        Assert.Equal("error: Bağlantı kesildi \"x\"\nline 2", entry.Message);
    }

    [Fact]
    public void Message_of_systemd_about_a_unit_belongs_to_that_unit()
    {
        var entry = LinuxLogParser.Parse(
            """{"__REALTIME_TIMESTAMP":"1700000003123456","_PID":"1","_SYSTEMD_UNIT":"init.scope","UNIT":"nginx.service","_COMM":"systemd","MESSAGE":"Failed to start nginx."}""", 500)!;

        Assert.Equal("nginx.service", entry.Unit);
        Assert.Equal("systemd", entry.Source);
        Assert.Null(entry.Priority);
    }

    [Fact]
    public void Unit_that_another_process_claims_is_not_believed()
        => Assert.Equal("httpd.service", LinuxLogParser.Parse(
            """{"__REALTIME_TIMESTAMP":"1","_PID":"4321","_SYSTEMD_UNIT":"httpd.service","UNIT":"sshd.service","SYSLOG_IDENTIFIER":"sshd","MESSAGE":"x"}""", 500)!.Unit);

    [Fact]
    public void Names_in_an_entry_are_cut_like_the_message()
    {
        var name = new string('n', 1990);
        var entry = LinuxLogParser.Parse(
            $$"""{"__REALTIME_TIMESTAMP":"1","_PID":"1","UNIT":"{{name}}","SYSLOG_IDENTIFIER":"{{name}}","MESSAGE":"x"}""", 500)!;

        Assert.Equal((255, 100), (entry.Unit!.Length, entry.Source!.Length));
    }

    [Theory]
    // UTF-8 with a terminal color: journalctl lists the bytes because of the escape character.
    [InlineData("[27,91,51,49,109,72,97,116,97,58,32,196,159,27,91,48,109]", "Hata: ğ")]
    // "Hata: ğ" in Latin-5, which is not valid UTF-8.
    [InlineData("[72,97,116,97,58,32,240]", "Hata: ğ")]
    [InlineData("\"\"", "")]
    [InlineData("null", null)]
    public void Message_that_is_not_plain_text(string message, string? expected)
        => Assert.Equal(expected, LinuxLogParser.Parse($$"""{"__REALTIME_TIMESTAMP":"1700000003000000","MESSAGE":{{message}}}""", 500)!.Message);

    [Fact]
    public void Byte_list_that_the_role_cut_inside_a_character()
    {
        var bytes = string.Join(',', Enumerable.Repeat("196,159", 200).Append("196"));

        Assert.Equal(new string('ğ', 200), LinuxLogParser.Parse($$"""{"__REALTIME_TIMESTAMP":"1","MESSAGE":[{{bytes}}]}""", 500)!.Message);
    }

    [Fact]
    public void Long_message_is_cut()
        => Assert.Equal(500, LinuxLogParser.Parse($$"""{"__REALTIME_TIMESTAMP":"1","MESSAGE":"{{new string('a', 2000)}}"}""", 500)!.Message!.Length);

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"MESSAGE":"no time"}""")]
    [InlineData("""{"__REALTIME_TIMESTAMP":"99999999999999999999","MESSAGE":"x"}""")]
    [InlineData("""{"__REALTIME_TIMESTAMP":"9223372036854775807","MESSAGE":"x"}""")]
    [InlineData("""["x"]""")]
    public void Row_that_is_not_an_entry_is_skipped(string row) => Assert.Null(LinuxLogParser.Parse(row, 500));

    // ---- metrics ----------------------------------------------------------------------------------

    private static readonly string[] HealthyMetrics =
    [
        "#host", " uptime 351735.34 1398423.11", " loadavg 0.52 1.58 12.59 2/345 12345", " cpus 4",
        "#memory", " MemTotal:       16000000 kB", " MemFree:          500000 kB", " MemAvailable:    4000000 kB",
        " Buffers:          100000 kB", " Cached:          3400000 kB", " SwapTotal:       2097148 kB", " SwapFree:        1048572 kB",
        "#filesystems",
        " Filesystem          Type 1K-blocks      Used    Avail   Inodes  IUsed Mounted on",
        " /dev/mapper/ol-root xfs   41922560  10485760 31436800 20961280 104806 /",
        " /dev/sda1           vfat    613184      6124   607060        0      0 /boot/efi",
        " /dev/sdb1           btrfs  1048576    996148    52428        -      - /srv/my data",
        " /dev/sdc1           ext4   1048576   1048576   -20000    65536  65536 /full",
        "#failed_units",
        " nginx.service                  loaded failed failed The nginx HTTP and reverse proxy server",
        " ● backup@db\\x2d1.service      loaded failed failed Backup",
        "#activity",
        " pagesize 4096",
        " uptime 1000.00 3900.00", " cpu  1000 10 500 90000 100 0 20 0 0 0",
        " uptime 1001.02 3903.00", " cpu  1200 10 550 90100 140 0 30 0 0 0",
        " process 153 262144 4242 26 postgres: writer x",
        " process 0 524288 99 27 mysqld",
        " process -3 100 100 0 bash",
        " process 5 0 7 0 kworker/0:1",
        " process 1 10 8 - gone",
        " user 26 postgres", " user 27 CONTOSO\\svc mysql",
    ];

    [Fact]
    public void Metrics_of_a_server()
    {
        var m = LinuxMetricsParser.Parse("lnx01", Answer(HealthyMetrics));

        Assert.Equal(("ok", null), (m.Status, m.Error));
        Assert.Equal(97.7, m.UptimeHours);
        Assert.Equal(4, m.CpuCount);
        Assert.Equal((0.52, 1.58, 12.59), (m.Load1, m.Load5, m.Load15));
        // 400 ticks between the samples: 100 idle, 40 iowait.
        Assert.Equal((65.0, 10.0), (m.CpuUsedPercent, m.CpuIowaitPercent));
        Assert.Equal(new LinuxMemory { TotalMb = 15625, AvailableMb = 3906, UsedPercent = 75, SwapTotalMb = 2047, SwapUsedMb = 1024 }, m.Memory);

        Assert.Equal(["/full", "/srv/my data", "/", "/boot/efi"], m.Filesystems!.Select(f => f.MountPoint));
        Assert.Equal(new LinuxFilesystem
        {
            Device = "/dev/mapper/ol-root", Type = "xfs", MountPoint = "/",
            SizeGb = 40, AvailableGb = 30, UsedPercent = 25, InodesUsedPercent = 0.5,
        }, m.Filesystems![2]);
        Assert.Equal((100.0, 0.0, 100.0), (m.Filesystems[0].UsedPercent, m.Filesystems[0].AvailableGb, m.Filesystems[0].InodesUsedPercent));
        Assert.Equal((95.0, null), (m.Filesystems[1].UsedPercent, m.Filesystems[1].InodesUsedPercent));

        Assert.Equal(["postgres: writer x", "kworker/0:1", "gone"], m.TopCpu!.Select(p => p.Name));
        Assert.Equal(new LinuxProcess { Name = "postgres: writer x", Pid = 4242, User = "postgres", CpuPercent = 150, MemoryPercent = 6.6, MemoryMb = 1024 }, m.TopCpu![0]);
        Assert.Null(m.TopCpu[2].User);
        Assert.Equal(["mysqld", "postgres: writer x", "bash", "gone"], m.TopMemory!.Select(p => p.Name));
        Assert.Equal("CONTOSO\\svc mysql", m.TopMemory![0].User);
        Assert.Equal((0.0, "0"), (m.TopMemory[2].CpuPercent, m.TopMemory[2].User));

        Assert.Equal(
            [new LinuxFailedUnit { Unit = "nginx.service", Description = "The nginx HTTP and reverse proxy server" }, new LinuxFailedUnit { Unit = "backup@db\\x2d1.service", Description = "Backup" }],
            m.FailedUnits!);
    }

    [Fact]
    public void Metrics_are_the_same_under_a_turkish_culture()
    {
        var expected = LinuxMetricsParser.Parse("lnx01", Answer(HealthyMetrics));
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            var actual = LinuxMetricsParser.Parse("lnx01", Answer(HealthyMetrics));
            Assert.Equal((expected.Load1, expected.UptimeHours, expected.TopCpu![0]), (actual.Load1, actual.UptimeHours, actual.TopCpu![0]));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Unreadable_parts_are_null_and_named()
    {
        // Before kernel 3.14 there is no MemAvailable.
        var m = LinuxMetricsParser.Parse("lnx01", Answer(
            "#host", " uptime 3600 1", " cpus 1",
            "#memory", " MemTotal: 1000 kB", " MemFree: 100 kB", " Buffers: 50 kB", " Cached: 100 kB", " SwapTotal: 0 kB", " SwapFree: 0 kB",
            "#filesystems",
            "#failed_units", "!systemctl is not installed",
            "#activity", " uptime 5 5", " cpu 1 1 1 1 1", "!sleep did not finish within 3 s"));

        Assert.Equal("partial", m.Status);
        Assert.Equal("filesystems: no data; failed_units: systemctl is not installed; activity: sleep did not finish within 3 s", m.Error);
        Assert.Equal(75, m.Memory!.UsedPercent);
        Assert.Null(m.FailedUnits);
        Assert.Null(m.Filesystems);
        Assert.Null(m.CpuUsedPercent);
        Assert.Null(m.TopCpu);
        Assert.Null(m.Load1);
    }

    [Theory]
    [InlineData("#host", " loadavg NaN 1 1")]
    [InlineData("#host", " uptime Infinity 1", " cpus 1e999")]
    [InlineData("#memory", " MemTotal: 1e308 kB", " MemAvailable: -1e308 kB")]
    [InlineData("#filesystems", " /dev/a xfs MANY MANY MANY MANY MANY /")]
    [InlineData("#activity", " uptime 1 1", " cpu 1 1 1 1 1", " uptime 2 1", " cpu MANY 1 1 1 MANY", " process 1e308 1e308 1 0 x")]
    public void Numbers_that_json_cannot_carry_stay_out_of_the_result(params string[] rows)
    {
        var answer = Answer(["#memory", " MemTotal: 1000 kB",
            .. rows.Select(r => r.Replace("MANY", new string('9', 400), StringComparison.Ordinal))]);

        // This throws for NaN and Infinity, and the results of all other servers would be lost.
        JsonSerializer.Serialize(LinuxMetricsParser.Parse("lnx01", answer), McpJsonUtilities.DefaultOptions);
    }

    [Theory]
    [InlineData("timers", "- ", "a")]
    [InlineData("timers", "Tue 2023-11-14 23:00:00 UTC ", "Tue 2023-11-14 22:00:03 UTC a")]
    [InlineData("filesystems", "a", " ")]
    [InlineData("filesystems", "a ", "1 ")]
    [InlineData("disks", "", "A")]
    [InlineData("ports", "tcp LISTEN 0 1 *:80 *:* ", "cgroup:/")]
    [InlineData("ports", "tcp LISTEN 0 1 ", ":1")]
    [InlineData("services.units", "", "a.")]
    [InlineData("services.units", "", " ")]
    [InlineData("network.links", "1: ", "a@")]
    [InlineData("network.links", "1: a: ", " state")]
    [InlineData("network.addresses", "1: a", " ")]
    [InlineData("network.routes", "default ", "via ")]
    [InlineData("network.routes", "default via", " ")]
    [InlineData("entries", "{\"__REALTIME_TIMESTAMP\":\"1\",\"MESSAGE\":\"", "\\u001b[0")]
    public async Task A_hostile_row_does_not_keep_a_processor_busy(string section, string start, string repeated)
    {
        // Once the answer has arrived no timeout protects the parsers any more.
        var row = start + string.Concat(Enumerable.Repeat(repeated, 1_000_000 / repeated.Length)) + (section == "entries" ? "\"}" : "");
        var answer = Answer("#" + section, " " + row);

        await Task.Run(() =>
        {
            LinuxMetricsParser.Parse("lnx01", answer);
            LinuxInventoryParser.Parse("lnx01", answer, LinuxInventoryParser.Sections);
            LinuxLogParser.Parse(row, 500);
        }).WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ---- inventory --------------------------------------------------------------------------------

    private static GetLinuxInventoryResult Inventory(string section, string output, string? part = null)
        => LinuxInventoryParser.Parse("lnx01", Answer([$"#{part ?? section}", .. Rows(output)]), [section]);

    [Fact]
    public void Operating_system_of_oracle_linux()
    {
        var result = Inventory("os", """
            NAME="Oracle Linux Server"
            VERSION="8.10"
            ID="ol"
            VERSION_ID="8.10"
            PRETTY_NAME="Oracle Linux Server 8.10"
            hostname=lnx01.contoso.local
            kernel=5.15.0-206.153.7.el8uek.x86_64
            architecture=x86_64
            timezone=../usr/share/zoneinfo/Europe/Istanbul
            boot=1700000000
            cpu=Intel(R) Xeon(R) Gold 6338 CPU @ 2.00GHz
            sys_vendor=Microsoft Corporation
            product_name=Virtual Machine
            virtualization=microsoft
            selinux=1
            """);

        Assert.Equal("ok", result.Status);
        Assert.Equal(new LinuxOs
        {
            Hostname = "lnx01.contoso.local", Name = "Oracle Linux Server 8.10", Version = "8.10",
            Kernel = "5.15.0-206.153.7.el8uek.x86_64", Architecture = "x86_64", Virtualization = "microsoft",
            Hardware = "Microsoft Corporation Virtual Machine", Cpu = "Intel(R) Xeon(R) Gold 6338 CPU @ 2.00GHz",
            Timezone = "Europe/Istanbul", BootTime = DateTimeOffset.FromUnixTimeSeconds(1700000000), Selinux = "enforcing",
        }, result.Os);
    }

    [Fact]
    public void Operating_system_of_ubuntu()
    {
        var os = Inventory("os", "PRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nVERSION_ID=\"24.04\"\ntimezone=/usr/share/zoneinfo/Etc/UTC\nvirtualization=none\nreboot_required=1").Os!;

        Assert.Equal(("Ubuntu 24.04.1 LTS", "Etc/UTC", "none", true, null), (os.Name, os.Timezone, os.Virtualization, os.RebootRequired, os.Selinux));
    }

    [Fact]
    public void Services_combine_state_and_start_type()
    {
        // The marker is from systemd 219 (RHEL 7), the third column of the file list from 249.
        var result = LinuxInventoryParser.Parse("lnx01", Answer(
        [
            "#services.units", .. Rows("""
                auditd.service               loaded    active   running Security Auditing Service
              * nginx.service                loaded    failed   failed  The nginx HTTP and reverse proxy server
                ntpd.service                 not-found inactive dead    ntpd.service
                user@0.service               loaded    active   running User Manager for UID 0
              """),
            "#services.files", .. Rows("""
              auditd.service                         enabled  enabled
              autovt@.service                        alias    -
              nginx.service                          disabled
              """),
        ]), ["services"]);

        Assert.Equal("ok", result.Status);
        Assert.Equal(
        [
            new LinuxService { Name = "auditd.service", Description = "Security Auditing Service", State = "active", SubState = "running", StartType = "enabled" },
            new LinuxService { Name = "autovt@.service", StartType = "alias" },
            new LinuxService { Name = "nginx.service", Description = "The nginx HTTP and reverse proxy server", State = "failed", SubState = "failed", StartType = "disabled" },
            new LinuxService { Name = "user@0.service", Description = "User Manager for UID 0", State = "active", SubState = "running" },
        ], result.Services!);
    }

    [Fact]
    public void Packages_of_rpm_and_dpkg()
    {
        var result = Inventory("software",
            "openssl\t1:1.1.1k-12.el8_9\tx86_64\tOracle America\t1700000000\t\n"
            + "gpg-pubkey\tad986da3-5cabf60d\t(none)\t(none)\t1690000000\t\n"
            + "libssl3\t3.0.2-0ubuntu1.18\tamd64\tUbuntu Developers <ubuntu-devel-discuss@lists.ubuntu.com>\t\tinstall ok installed");

        Assert.Equal(
        [
            new LinuxPackage { Name = "openssl", Version = "1:1.1.1k-12.el8_9", Architecture = "x86_64", Vendor = "Oracle America", InstalledAt = DateTimeOffset.FromUnixTimeSeconds(1700000000) },
            new LinuxPackage { Name = "gpg-pubkey", Version = "ad986da3-5cabf60d", InstalledAt = DateTimeOffset.FromUnixTimeSeconds(1690000000) },
            new LinuxPackage { Name = "libssl3", Version = "3.0.2-0ubuntu1.18", Architecture = "amd64", Vendor = "Ubuntu Developers <ubuntu-devel-discuss@lists.ubuntu.com>" },
        ], result.Software!);
    }

    [Fact]
    public void Ports_with_user_and_unit()
    {
        var result = Inventory("ports", """
            Netid State  Recv-Q Send-Q Local Address:Port  Peer Address:PortProcess
            udp   UNCONN 0      0      127.0.0.53%lo:53         0.0.0.0:*    uid:101 ino:19512 sk:1 cgroup:/system.slice/systemd-resolved.service <->
            tcp   LISTEN 0      200    127.0.0.1:5432           0.0.0.0:*    uid:26 ino:22 sk:2 cgroup:/system.slice/system-postgresql.slice/postgresql@16-main.service <->
            tcp   LISTEN 0      128          0.0.0.0:22           0.0.0.0:*    ino:20 sk:3 cgroup:/system.slice/ssh.service <->
            tcp   LISTEN 0      128             [::]:22              [::]:*    ino:21 sk:4 cgroup:unreachable:1f2 v6only:1 <->
            tcp   LISTEN 0      511                *:80                 *:*    uid:0 ino:30 sk:5 cgroup:/system.slice/docker-0a1b.scope/nested v6only:0 <->
            tcp   LISTEN 0      511                *:80                 *:*    uid:0 ino:31 sk:6 cgroup:/system.slice/docker-0a1b.scope/nested v6only:0 <->
            user 26 postgres
            user 101 systemd-resolve
            user 0 root
            """);

        Assert.Equal(
        [
            new LinuxPort { Protocol = "tcp", Port = 22, Address = "0.0.0.0", User = "root", Unit = "ssh.service" },
            new LinuxPort { Protocol = "tcp", Port = 22, Address = "[::]", User = "root" },
            new LinuxPort { Protocol = "udp", Port = 53, Address = "127.0.0.53%lo", User = "systemd-resolve", Unit = "systemd-resolved.service" },
            new LinuxPort { Protocol = "tcp", Port = 80, Address = "*", User = "root", Unit = "docker-0a1b.scope" },
            new LinuxPort { Protocol = "tcp", Port = 5432, Address = "127.0.0.1", User = "postgres", Unit = "postgresql@16-main.service" },
        ], result.Ports!);
    }

    [Fact]
    public void Ports_of_an_old_ss()
    {
        // iproute2 4.11 (RHEL 7): no cgroup, IPv6 without brackets.
        var result = Inventory("ports", """
            Netid  State      Recv-Q Send-Q Local Address:Port               Peer Address:Port
            udp    UNCONN     0      0         *:68                    *:*                   ino:17713 sk:1 <->
            tcp    LISTEN     0      100      ::1:25                   :::*                   uid:89 ino:19 sk:2 v6only:1 <->
            tcp    LISTEN     0      128      :::22                   :::*                   ino:18 sk:3 v6only:1 <->
            """);

        Assert.Equal(
        [
            new LinuxPort { Protocol = "tcp", Port = 22, Address = "::", User = "0" },
            new LinuxPort { Protocol = "tcp", Port = 25, Address = "::1", User = "89" },
            new LinuxPort { Protocol = "udp", Port = 68, Address = "*", User = "0" },
        ], result.Ports!);
    }

    [Fact]
    public void Disks()
    {
        var result = Inventory("disks", """
            NAME="sda" PKNAME="" TYPE="disk" SIZE="107374182400" FSTYPE="" MOUNTPOINT="" MODEL="Virtual Disk    "
            NAME="sda2" PKNAME="sda" TYPE="part" SIZE="106299392000" FSTYPE="LVM2_member" MOUNTPOINT="" MODEL=""
            NAME="ol-root" PKNAME="sda2" TYPE="lvm" SIZE="53687091200" FSTYPE="xfs" MOUNTPOINT="/veri\x20\xc4\x9f" MODEL=""
            """);

        Assert.Equal(
        [
            new LinuxDisk { Name = "sda", Type = "disk", SizeGb = 100, Model = "Virtual Disk" },
            new LinuxDisk { Name = "sda2", Type = "part", Parent = "sda", SizeGb = 99, Filesystem = "LVM2_member" },
            new LinuxDisk { Name = "ol-root", Type = "lvm", Parent = "sda2", SizeGb = 50, Filesystem = "xfs", MountPoint = "/veri ğ" },
        ], result.Disks!);
    }

    [Fact]
    public void Parent_of_a_disk_is_the_name_of_another_row()
    {
        // PKNAME is the name in the kernel; device-mapper devices are listed under another one.
        var disks = Inventory("disks", """
            NAME="sda" KNAME="sda" PKNAME="" TYPE="disk" SIZE="107374182400"
            NAME="mpatha" KNAME="dm-0" PKNAME="sda" TYPE="mpath" SIZE="107374182400"
            NAME="vg_data-lv_data" KNAME="dm-1" PKNAME="dm-0" TYPE="lvm" SIZE="53687091200" MOUNTPOINT="/data"
            NAME="lost" KNAME="dm-2" PKNAME="dm-9" TYPE="lvm" SIZE="1"
            """).Disks!;

        Assert.Equal([null, "sda", "mpatha", "dm-9"], disks.Select(d => d.Parent));
    }

    [Fact]
    public void Every_gateway_of_a_multipath_route_is_returned()
    {
        var network = LinuxInventoryParser.Parse("lnx01", Answer(
            "#network.routes",
            " default proto static metric 100 \\\tnexthop via 192.0.2.1 dev eth0 weight 1 \\\tnexthop via 192.0.2.2 dev eth1 weight 1",
            " default via inet6 fe80::1 dev eth0"), ["network"]).Network!;

        Assert.Equal(["192.0.2.1", "192.0.2.2", "fe80::1"], network.DefaultGateways);
    }

    [Fact]
    public void Network()
    {
        var result = LinuxInventoryParser.Parse("lnx01", Answer(
        [
            "#network.links", .. Rows("""
                1: lo: <LOOPBACK,UP,LOWER_UP> mtu 65536 qdisc noqueue state UNKNOWN mode DEFAULT group default qlen 1000\    link/loopback 00:00:00:00:00:00 brd 00:00:00:00:00:00
                2: eth0: <BROADCAST,MULTICAST,UP,LOWER_UP> mtu 1500 qdisc mq state UP mode DEFAULT group default qlen 1000\    link/ether 00:15:5d:00:00:01 brd ff:ff:ff:ff:ff:ff
                7: veth1a@if6: <BROADCAST,MULTICAST> mtu 1500 qdisc noop state DOWN mode DEFAULT group default \    link/ether 5e:00:00:00:00:01 brd ff:ff:ff:ff:ff:ff link-netnsid 0
                """),
            "#network.addresses", .. Rows("""
                1: lo    inet 127.0.0.1/8 scope host lo\       valid_lft forever preferred_lft forever
                2: eth0    inet 192.0.2.10/24 brd 192.0.2.255 scope global noprefixroute eth0\       valid_lft forever preferred_lft forever
                2: eth0    inet6 2001:db8::10/64 scope global \       valid_lft forever preferred_lft forever
                2: eth0    inet6 fe80::215:5dff:fe00:1/64 scope link \       valid_lft forever preferred_lft forever
                """),
            "#network.routes", " default via 192.0.2.1 dev eth0 proto static metric 100 ", " default via fe80::1 dev eth0 proto ra metric 1024 pref medium",
            "#network.dns", " search contoso.local lab.contoso.local", " nameserver 192.0.2.53", " nameserver\t2001:db8::53",
        ]), ["network"]);

        Assert.Equal("ok", result.Status);
        var network = result.Network!;
        Assert.Equal(["lo", "eth0", "veth1a"], network.Interfaces.Select(i => i.Name));
        Assert.Equal(("UP", 1500, "00:15:5d:00:00:01"), (network.Interfaces[1].State, network.Interfaces[1].Mtu, network.Interfaces[1].Mac));
        Assert.Equal(["192.0.2.10/24", "2001:db8::10/64"], network.Interfaces[1].Addresses);
        Assert.Null(network.Interfaces[0].Mac);
        Assert.Empty(network.Interfaces[2].Addresses);
        Assert.Equal(["192.0.2.1", "fe80::1"], network.DefaultGateways);
        Assert.Equal(["192.0.2.53", "2001:db8::53"], network.DnsServers);
        Assert.Equal(["contoso.local", "lab.contoso.local"], network.SearchDomains);
    }

    [Theory]
    // systemd 219, 239 and 255
    [InlineData("Tue 2023-11-14 23:00:00 UTC  46min left    Tue 2023-11-14 22:00:03 UTC  13min ago    logrotate.timer    logrotate.service", "2023-11-14 23:00:00", "2023-11-14 22:00:03", "logrotate.timer", "logrotate.service")]
    [InlineData("Wed 2023-11-15 00:00:00 UTC  1h 46min left n/a                          n/a          unbound-anchor.timer unbound-anchor.service", "2023-11-15 00:00:00", null, "unbound-anchor.timer", "unbound-anchor.service")]
    [InlineData("n/a                          n/a           Tue 2023-11-14 22:00:03 UTC  1 day 2h ago systemd-readahead-done.timer systemd-readahead-done.service", null, "2023-11-14 22:00:03", "systemd-readahead-done.timer", "systemd-readahead-done.service")]
    [InlineData("Wed 2023-11-15 06:10:00 UTC          7h Tue 2023-11-14 06:32:24 UTC    15h ago apt-daily-upgrade.timer apt-daily-upgrade.service", "2023-11-15 06:10:00", "2023-11-14 06:32:24", "apt-daily-upgrade.timer", "apt-daily-upgrade.service")]
    [InlineData("-                                     - -                                    - fstrim.timer            fstrim.service", null, null, "fstrim.timer", "fstrim.service")]
    [InlineData("n/a n/a n/a n/a orphan.timer", null, null, "orphan.timer", null)]
    public void Timers(string row, string? next, string? last, string name, string? activates)
    {
        static DateTimeOffset? Utc(string? text) => text is null ? null : DateTimeOffset.Parse(text + "Z", CultureInfo.InvariantCulture);

        Assert.Equal([new LinuxTimer { Name = name, Activates = activates, NextRun = Utc(next), LastRun = Utc(last) }], Inventory("timers", row).Timers!);
    }

    [Fact]
    public void Section_problems_limits_and_status()
    {
        var packages = Enumerable.Range(0, 501).Select(i => $" p{i:000}\t1\tx\ty\t\t");
        var result = LinuxInventoryParser.Parse("lnx01", Answer(["#software", .. packages, "#ports", "!ss is not installed", "#disks", " NAME=\"sda\"", "~"]), ["software", "ports", "disks"]);

        Assert.Equal("partial", result.Status);
        Assert.Equal(LinuxInventoryParser.MaxRows, result.Software!.Count);
        Assert.Equal(["disks", "software"], result.TruncatedSections!.Order());
        Assert.Equal("ss is not installed", Assert.Single(result.SectionErrors!).Value);
        Assert.Null(result.Ports);
        Assert.Null(result.Timers);

        Assert.Equal("error", LinuxInventoryParser.Parse("lnx01", Answer("#ports", "!ss is not installed"), ["ports"]).Status);
        Assert.Empty(LinuxInventoryParser.Parse("lnx01", Answer("#timers"), ["timers"]).Timers!);
    }

    [Fact]
    public void The_nightly_sweep_may_read_more_rows_than_the_tool()
    {
        var answer = Answer(["#software", .. Enumerable.Range(0, 501).Select(i => $" p{i:000}\t1\tx\ty\t\t")]);

        var result = LinuxInventoryParser.Parse("lnx01", answer, ["software"], maxRows: 5000);

        Assert.Equal(501, result.Software!.Count);
        Assert.Null(result.TruncatedSections);
    }
}
