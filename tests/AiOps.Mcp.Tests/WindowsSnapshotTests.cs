using AiOps.Contracts;
using AiOps.Mcp.Inventory;

namespace AiOps.Mcp.Tests;

public class WindowsSnapshotTests
{
    private static readonly DateTimeOffset Tonight = new(2026, 12, 24, 2, 0, 0, TimeSpan.Zero);

    /// <summary>The sections that are not named were read.</summary>
    private static WindowsSnapshot Snapshot(DateTimeOffset collectedAt, params InventoryCollector.SectionOutcome[] outcomes)
        => WindowsSnapshot.From(new(new InventorySnapshot { Server = "srv1", CollectedAt = collectedAt }, [.. InventoryCollector.AllSections.Select(
            s => outcomes.FirstOrDefault(o => o.Section == s) ?? new(s, null, Truncated: false, Unreachable: false))]));

    private static InventoryCollector.SectionOutcome Failed(string section, string error = "Access denied") => new(section, error, Truncated: false, Unreachable: false);

    [Fact]
    public void Only_failed_sections_get_a_note()
    {
        var snapshot = Snapshot(Tonight, new("services", null, Truncated: true, Unreachable: false), Failed("gpo", new string('x', 5000)));

        var (section, note) = Assert.Single(snapshot.Notes);
        Assert.Equal(("gpo", new SectionNote(new string('x', 200), null, Incomplete: true)), (section, note));
    }

    [Fact]
    public void What_is_kept_has_the_date_of_the_run_that_read_it()
    {
        var first = Snapshot(Tonight.AddDays(-2));
        first = first with { Inventory = first.Inventory with { Software = [new SoftwareDto { Name = "7-Zip" }], Hotfix = [new HotfixDto { Id = "KB1" }] } };

        // Fails two nights in a row; the second one has to pass on the date of the first.
        var second = Snapshot(Tonight.AddDays(-1), Failed("software"), Failed("tasks")).MergedWith(first);
        var third = Snapshot(Tonight, Failed("software", "Invalid class"), Failed("tasks")).MergedWith(second);

        Assert.Equal("7-Zip", Assert.Single(third.Inventory.Software!).Name);
        Assert.Equal(new SectionNote("Invalid class", Tonight.AddDays(-2), Incomplete: false), third.Notes["software"]);
        // Never read, so there is nothing to date.
        Assert.Null(third.Inventory.Tasks);
        Assert.Equal(new SectionNote("Access denied", null, Incomplete: true), third.Notes["tasks"]);
        Assert.Equal(Tonight, third.Inventory.CollectedAt);
    }

    [Fact]
    public void What_was_read_is_not_replaced_and_loses_its_old_note()
    {
        var earlier = Snapshot(Tonight.AddDays(-1), Failed("software"));
        earlier = earlier with { Inventory = earlier.Inventory with { Software = [new SoftwareDto { Name = "old" }], Ports = [] } };
        var tonight = Snapshot(Tonight, Failed("ports"));

        var merged = (tonight with { Inventory = tonight.Inventory with { Software = [] } }).MergedWith(earlier);

        Assert.Empty(merged.Inventory.Software!);
        Assert.Equal(new SectionNote("Access denied", Tonight.AddDays(-1), Incomplete: false), Assert.Single(merged.Notes).Value);
    }

    [Fact]
    public void Kept_rows_that_had_been_cut_are_still_not_all()
    {
        var earlier = Snapshot(Tonight.AddDays(-1));
        earlier = earlier with
        {
            Inventory = earlier.Inventory with
            {
                Services = [.. Enumerable.Range(0, InventoryCollector.MaxRowsPerSection).Select(i => new ServiceDto { Name = $"s{i}" })],
                Software = [.. Enumerable.Range(1, InventoryCollector.MaxRowsPerSection - 1).Select(i => new SoftwareDto { Name = $"a{i}" })],
            },
        };

        var merged = Snapshot(Tonight, Failed("services"), Failed("software")).MergedWith(earlier);

        Assert.True(merged.Notes["services"].Incomplete);
        Assert.False(merged.Notes["software"].Incomplete);
    }

    [Fact]
    public void Ports_without_process_names_do_not_replace_better_ones_for_a_week()
    {
        static WindowsSnapshot Night(int day, string? process, string? gap)
        {
            var night = Snapshot(Tonight.AddDays(day), new InventoryCollector.SectionOutcome("ports", null, Truncated: false, Unreachable: false, Gap: gap));
            return night with { Inventory = night.Inventory with { Ports = [new ListeningPortDto { Port = 1433, Address = "::", ProcessName = process }] } };
        }

        const string Gap = "no process names: No response within 30 s";
        var stored = Night(0, "sqlservr", gap: null);
        for (var day = 1; day <= 7; day++)
            stored = Night(day, null, Gap).MergedWith(stored);
        Assert.Equal("sqlservr", Assert.Single(stored.Inventory.Ports!).ProcessName);
        Assert.Equal(new SectionNote(Gap, Tonight, Incomplete: false), stored.Notes["ports"]);

        // A server that never tells them must not keep its first port list forever.
        stored = Night(8, null, Gap).MergedWith(stored);
        Assert.Null(Assert.Single(stored.Inventory.Ports!).ProcessName);
        Assert.Equal(new SectionNote(Gap, null, Incomplete: true), stored.Notes["ports"]);
        // From then on the last list is as good as the one before.
        stored = Night(9, null, Gap).MergedWith(stored);
        Assert.Equal(new SectionNote(Gap, null, Incomplete: true), stored.Notes["ports"]);
        Assert.False(stored.Empty);

        Assert.Empty(Night(10, "sqlservr", gap: null).MergedWith(stored).Notes);
    }

    [Fact]
    public void Every_section_can_be_kept()
    {
        var earlier = new WindowsSnapshot(
            new InventorySnapshot { Server = "srv1", CollectedAt = Tonight.AddDays(-1), Services = [], Software = [], Ports = [], Gpo = [], Hotfix = [], Certs = [], Tasks = [] },
            new Dictionary<string, SectionNote>());

        var merged = Snapshot(Tonight, [.. InventoryCollector.AllSections.Select(s => Failed(s))]).MergedWith(earlier);

        Assert.Equal(earlier.Inventory with { CollectedAt = Tonight }, merged.Inventory);
        Assert.Equal(InventoryCollector.AllSections, merged.Notes.Keys);
        Assert.All(merged.Notes.Values, n => Assert.Equal(Tonight.AddDays(-1), n.KeptFrom));
        Assert.Same(earlier, earlier.MergedWith(null));
    }
}
