using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Tools.Linux;

namespace AiOps.Mcp.Tests;

public class LinuxSnapshotTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 2, 0, 0, TimeSpan.Zero);

    private static GetLinuxInventoryResult Result() => new()
    {
        Server = "lnx01.contoso.local",
        Status = "ok",
        Os = new LinuxOs { Name = "Oracle Linux Server 8.10" },
        Services = [new LinuxService { Name = "sshd.service", State = "active", SubState = "running", StartType = "enabled" }],
        Software = [new LinuxPackage { Name = "bash", Version = "4.4.20-5.el8", Architecture = "x86_64", Vendor = "Oracle America" }],
        Ports = [new LinuxPort { Protocol = "tcp", Port = 22, Address = "0.0.0.0" }],
        Disks = [new LinuxDisk { Name = "sda", SizeGb = 100 }],
        Network = Network(new LinuxInterface { Name = "eth0", Addresses = ["192.0.2.10/24"] }),
        Timers = [new LinuxTimer { Name = "logrotate.timer" }],
    };

    private static LinuxNetwork Network(params LinuxInterface[] interfaces)
        => new() { Interfaces = interfaces, DefaultGateways = ["192.0.2.1"], DnsServers = ["192.0.2.53"], SearchDomains = [] };

    private static LinuxSnapshot From(GetLinuxInventoryResult result) => LinuxSnapshot.From(result, Now);

    private static Dictionary<string, string> Error(string section, string problem) => new() { [section] = problem };

    // ---- what is stored -------------------------------------------------------------------------

    [Fact]
    public void A_complete_answer_is_stored_without_notes()
    {
        var snapshot = From(Result());

        Assert.Equal(LinuxInventoryParser.Sections.Order(), snapshot.Sections.Keys.Order());
        Assert.Empty(snapshot.Notes);
        Assert.Equal((Now, "lnx01.contoso.local"), (snapshot.CollectedAt, snapshot.Server));
        Assert.Equal(["bash 4.4.20-5.el8"], snapshot.Read<string[]>("software")!);
        Assert.Equal(Result().Ports, snapshot.Read<LinuxPort[]>("ports")!);
        Assert.Equal("Oracle Linux Server 8.10", snapshot.Read<LinuxOs>("os")!.Name);
        Assert.Equal(["192.0.2.53"], snapshot.Read<LinuxNetwork>("network")!.DnsServers);
    }

    [Fact]
    public void A_server_with_2000_packages_is_stored_whole_and_stays_near_the_budget()
    {
        var snapshot = From(Result() with
        {
            Software = Enumerable.Range(0, 2000).Select(i => new LinuxPackage { Name = $"some-package-name-{i:0000}", Version = "1:2.34.5-6.el8_9", Architecture = "x86_64" }).ToList(),
            Services = Enumerable.Range(0, 250).Select(i => new LinuxService
            {
                Name = $"some-service-{i:000}.service", Description = "Description of an ordinary service", State = "active", SubState = "running", StartType = "enabled",
            }).ToList(),
        });

        Assert.Equal("some-package-name-1800 1:2.34.5-6.el8_9", snapshot.Read<string[]>("software")![1800]);
        Assert.Empty(snapshot.Notes);
        Assert.True(snapshot.Sections.Values.Sum(s => s.Length) < 130_000);
    }

    [Fact]
    public void Every_section_has_a_cap_on_bytes_and_says_when_it_cut()
    {
        var text = new string('ğ', 40);
        IReadOnlyList<T> Rows<T>(Func<int, T> row) => Enumerable.Range(0, LinuxSnapshot.MaxRows).Select(row).ToList();
        var snapshot = From(new GetLinuxInventoryResult
        {
            Server = "lnx01",
            Status = "ok",
            Os = new LinuxOs { Name = new string('x', 5000) },
            Services = Rows(i => new LinuxService { Name = $"{i}.service", Description = text }),
            Software = Rows(i => new LinuxPackage { Name = $"{i}{text}", Version = "1" }),
            Ports = Rows(i => new LinuxPort { Protocol = "tcp", Port = i, Address = text }),
            Disks = Rows(i => new LinuxDisk { Name = $"{i}{text}" }),
            Network = Network([.. Rows(i => new LinuxInterface { Name = $"{i}{text}", Addresses = ["192.0.2.1/24"] })]),
            Timers = Rows(i => new LinuxTimer { Name = $"{i}{text}" }),
        });

        Assert.True(snapshot.Sections.Values.Sum(s => s.Length) <= 374_000);
        Assert.Equal(LinuxInventoryParser.Sections.Order(), snapshot.Notes.Keys.Order());
        Assert.All(snapshot.Notes.Values, n => Assert.True(n.Incomplete));
        Assert.All(snapshot.Sections.Values, json => JsonDocument.Parse(json).Dispose());
        Assert.Equal(["os", "network"], LinuxInventoryParser.Sections.Except(snapshot.Sections.Keys));
        Assert.Equal("too large to store", snapshot.Notes["os"].Problem);
        Assert.Equal($"only the first {snapshot.Read<LinuxTimer[]>("timers")!.Length} of 5000 rows are stored", snapshot.Notes["timers"].Problem);
    }

    [Fact]
    public void Json_is_ascii_because_the_columns_are_varchar()
    {
        var snapshot = From(Result() with
        {
            Software = [new LinuxPackage { Name = "libstdc++6", Version = "13" }],
            Disks = [new LinuxDisk { Name = "sda", MountPoint = "/veri ğ <x>" }],
        });

        Assert.All(snapshot.Sections.Values, json => Assert.True(System.Text.Ascii.IsValid(json)));
        Assert.Equal(["libstdc++6 13"], snapshot.Read<string[]>("software")!);
        Assert.Equal("/veri ğ <x>", snapshot.Read<LinuxDisk[]>("disks")![0].MountPoint);
    }

    [Fact]
    public void Packages_are_sorted_and_an_architecture_is_not_another_package()
    {
        var snapshot = From(Result() with
        {
            Software =
            [
                new LinuxPackage { Name = "zlib", Version = "1.2.11", Architecture = "x86_64" },
                new LinuxPackage { Name = "zlib", Version = "1.2.11", Architecture = "i686" },
                new LinuxPackage { Name = "kernel", Version = "5.2" },
                new LinuxPackage { Name = "kernel", Version = "5.1" },
                new LinuxPackage { Name = "bare" },
            ],
        });

        Assert.Equal(["bare", "kernel 5.1", "kernel 5.2", "zlib 1.2.11"], snapshot.Read<string[]>("software")!);
    }

    [Fact]
    public void Interfaces_without_an_address_are_left_out()
    {
        var snapshot = From(Result() with
        {
            Network = Network(new LinuxInterface { Name = "eth0", Addresses = ["192.0.2.10/24"] }, new LinuxInterface { Name = "veth1a", Addresses = [] }),
        });

        Assert.Equal("eth0", Assert.Single(snapshot.Read<LinuxNetwork>("network")!.Interfaces).Name);
        Assert.Empty(snapshot.Notes);
    }

    // ---- what is incomplete ----------------------------------------------------------------------

    [Fact]
    public void A_problem_is_noted_with_and_without_rows()
    {
        var snapshot = From(Result() with { Ports = null, SectionErrors = new Dictionary<string, string> { ["ports"] = "ss is not installed", ["software"] = new string('x', 900) } });

        Assert.Equal(new SectionNote("ss is not installed", null, Incomplete: true), snapshot.Notes["ports"]);
        Assert.False(snapshot.Sections.ContainsKey("ports"));
        Assert.Equal(200, snapshot.Notes["software"].Problem.Length);
        Assert.True(snapshot.Sections.ContainsKey("software"));
    }

    [Fact]
    public void Rows_beyond_the_limit_are_noted()
        => Assert.Equal("more rows than the limit", From(Result() with { TruncatedSections = ["services"] }).Notes["services"].Problem);

    [Fact]
    public void A_section_that_cannot_be_empty_is_not_stored_as_empty()
    {
        var snapshot = From(Result() with { Os = null, Software = [], Services = [], Ports = [], Network = Network() });

        Assert.Equal(["network", "os", "ports", "services", "software"], snapshot.Notes.Keys.Order());
        Assert.All(snapshot.Notes.Values, n => Assert.Equal("returned no rows", n.Problem));
        Assert.Equal(["disks", "timers"], snapshot.Sections.Keys.Order());
    }

    [Fact]
    public void No_disk_and_no_timer_are_facts_unless_the_answer_was_cut()
    {
        var empty = Result() with { Disks = [], Timers = [] };

        Assert.Empty(From(empty).Notes);
        Assert.Equal("[]", From(empty).Sections["timers"]);
        Assert.False(From(empty with { TruncatedSections = ["timers"] }).Sections.ContainsKey("timers"));
    }

    // ---- merging with the stored row ----------------------------------------------------------------

    private static GetLinuxInventoryResult WithPackage(string name, string? problem = null) => Result() with
    {
        Software = [new LinuxPackage { Name = name }],
        SectionErrors = problem is null ? null : Error("software", problem),
    };

    private static readonly GetLinuxInventoryResult Unreadable = Result() with { Software = null, SectionErrors = Error("software", "rpm failed") };

    private static LinuxSnapshot Night(int days, GetLinuxInventoryResult result, LinuxSnapshot? previous, int seconds = 0)
        => LinuxSnapshot.From(result, Now.AddDays(days).AddSeconds(seconds)).MergedWith(previous);

    private static string Package(LinuxSnapshot snapshot) => snapshot.Read<string[]>("software")!.Single();

    [Fact]
    public void A_complete_section_replaces_whatever_was_stored()
    {
        var complete = Night(1, WithPackage("new"), From(WithPackage("old")));
        var recovered = Night(1, WithPackage("new"), From(WithPackage("old", "rpm did not finish")));

        Assert.Equal(("new", "new"), (Package(complete), Package(recovered)));
        Assert.Empty(complete.Notes);
        Assert.Empty(recovered.Notes);
    }

    [Fact]
    public void A_failed_section_keeps_the_old_rows_with_their_date_and_the_reason()
    {
        var night = Night(1, Unreadable, From(WithPackage("old")));

        Assert.Equal("old", Package(night));
        Assert.Equal(new SectionNote("rpm failed", Now, Incomplete: false), Assert.Single(night.Notes).Value);
        Assert.Equal(Now.AddDays(1), night.CollectedAt);

        // The date is that of the rows, however many nights fail, and they do not expire.
        var later = Enumerable.Range(2, 20).Aggregate(night, (previous, day) => Night(day, Unreadable, previous));
        Assert.Equal("old", Package(later));
        Assert.Equal(new SectionNote("rpm failed", Now, Incomplete: false), later.Notes["software"]);
        Assert.Empty(Night(30, WithPackage("new"), later).Notes);
    }

    [Fact]
    public void A_partial_list_replaces_a_complete_one_only_after_a_week()
    {
        var complete = From(WithPackage("complete"));

        var week = Night(7, WithPackage("partial", "cut"), Night(3, WithPackage("partial", "cut"), complete));
        Assert.Equal("complete", Package(week));
        Assert.Equal(new SectionNote("cut", Now, Incomplete: false), week.Notes["software"]);

        var over = Night(7, WithPackage("partial", "cut"), week, seconds: 1);
        Assert.Equal("partial", Package(over));
        Assert.Equal(new SectionNote("cut", null, Incomplete: true), over.Notes["software"]);
    }

    [Fact]
    public void A_server_that_warns_on_every_run_stays_current()
    {
        var second = Night(1, WithPackage("second", "warning"), From(WithPackage("first", "warning")));

        Assert.Equal("second", Package(second));
        Assert.Equal(new SectionNote("warning", null, Incomplete: true), second.Notes["software"]);
    }

    [Fact]
    public void Nothing_does_not_replace_a_partial_list()
    {
        var night = Night(1, Unreadable, From(WithPackage("partial", "cut")));

        Assert.Equal("partial", Package(night));
        Assert.Equal(new SectionNote("rpm failed", Now, Incomplete: true), night.Notes["software"]);
        // It is still a partial one, so the next partial list replaces it.
        Assert.Equal("next", Package(Night(2, WithPackage("next", "cut"), night)));
    }

    [Fact]
    public void Without_an_earlier_row_or_section_the_note_is_all_there_is()
    {
        var first = Night(0, Unreadable, previous: null);
        var second = Night(1, Unreadable, first);

        Assert.False(second.Sections.ContainsKey("software"));
        Assert.Equal(new SectionNote("rpm failed", null, Incomplete: true), second.Notes["software"]);
    }

    [Fact]
    public void Notes_survive_the_way_through_the_database()
    {
        var notes = Night(1, Unreadable, From(WithPackage("old"))).Notes;

        Assert.Equal(notes, SqlLinuxInventoryRepository.ReadNotes(JsonSerializer.Serialize(notes, LinuxSnapshot.Json)));
        Assert.Empty(SqlLinuxInventoryRepository.ReadNotes(null));
    }
}
