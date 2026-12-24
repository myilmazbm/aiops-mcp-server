using AiOps.Contracts;

namespace AiOps.Mcp.Inventory;

/// <summary>What the nightly sweep stores of one Windows server.</summary>
/// <param name="Notes">By section name; empty when everything is from the last run.</param>
public sealed record WindowsSnapshot(InventorySnapshot Inventory, IReadOnlyDictionary<string, SectionNote> Notes)
{
    /// <summary>Not one section could be read.</summary>
    public bool Empty => InventoryCollector.AllSections.All(s => Rows(Inventory, s) is null);

    /// <param name="result">Of a run that was asked for all sections.</param>
    public static WindowsSnapshot From(InventoryCollector.CollectResult result)
    {
        var notes = new Dictionary<string, SectionNote>(StringComparer.Ordinal);
        foreach (var section in InventoryCollector.AllSections)
        {
            // When a server goes away, the rest is not asked for; it is missing for the same reason.
            var outcome = result.Outcomes.FirstOrDefault(o => o.Section == section) ?? result.Outcomes[^1];
            if ((outcome.Error ?? outcome.Gap) is { } problem)
                notes[section] = new SectionNote(TextUtil.Truncate(problem, SectionNote.MaxProblemLength), KeptFrom: null, Incomplete: true);
        }

        return new WindowsSnapshot(result.Snapshot, notes);
    }

    /// <summary>
    /// Fills what this run could not read with what an earlier one stored, by the rules of the
    /// Linux sweep. Nothing is kept without its date.
    /// </summary>
    public WindowsSnapshot MergedWith(WindowsSnapshot? previous)
    {
        if (previous is null)
            return this;

        var earlier = previous.Inventory;
        var notes = new Dictionary<string, SectionNote>(Notes, StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (section, note) in Notes)
        {
            if (Rows(earlier, section) is not { } rows)
                continue;

            var earlierNote = previous.Notes.GetValueOrDefault(section);
            var from = earlierNote?.KeptFrom ?? earlier.CollectedAt;
            var complete = earlierNote is not { Incomplete: true };
            if (Rows(Inventory, section) is not null && !(complete && Inventory.CollectedAt - from <= SectionNote.KeepComplete))
                continue;

            kept.Add(section);
            notes[section] = note with { KeptFrom = from, Incomplete = !complete || rows.Count >= InventoryCollector.MaxRowsPerSection };
        }

        return new WindowsSnapshot(
            Inventory with
            {
                Services = (kept.Contains("services") ? earlier : Inventory).Services,
                Software = (kept.Contains("software") ? earlier : Inventory).Software,
                Ports = (kept.Contains("ports") ? earlier : Inventory).Ports,
                Gpo = (kept.Contains("gpo") ? earlier : Inventory).Gpo,
                Hotfix = (kept.Contains("hotfix") ? earlier : Inventory).Hotfix,
                Certs = (kept.Contains("certs") ? earlier : Inventory).Certs,
                Tasks = (kept.Contains("tasks") ? earlier : Inventory).Tasks,
            },
            notes);
    }

    private static IReadOnlyCollection<object>? Rows(InventorySnapshot snapshot, string section) => section switch
    {
        "services" => snapshot.Services,
        "software" => snapshot.Software,
        "ports" => snapshot.Ports,
        "gpo" => snapshot.Gpo,
        "hotfix" => snapshot.Hotfix,
        "certs" => snapshot.Certs,
        "tasks" => snapshot.Tasks,
        _ => throw new ArgumentOutOfRangeException(nameof(section), section, "Unknown section"),
    };
}
