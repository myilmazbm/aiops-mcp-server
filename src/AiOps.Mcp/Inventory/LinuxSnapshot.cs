using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOps.Contracts;

namespace AiOps.Mcp.Inventory;

/// <param name="Problem">Why the section is not what the server has now.</param>
/// <param name="KeptFrom">The stored rows are from this earlier run; null when they are from this one, or there are none.</param>
/// <param name="Incomplete">The stored rows are themselves incomplete, or there are none.</param>
public sealed record SectionNote(string Problem, DateTimeOffset? KeptFrom, bool Incomplete);

/// <summary>
/// What the nightly sweep stores of one Linux server. The sections are JSON already, so that
/// merging two runs does not depend on what is in them.
/// </summary>
public sealed record LinuxSnapshot
{
    /// <summary>Row limit of the aiops-reader role; the caps on bytes below are the ones that count.</summary>
    public const int MaxRows = 5000;

    /// <summary>
    /// Yesterday's complete list is better than one that a timeout cut. But some servers print a
    /// warning on every run, and theirs must not stay at the state of the first warning forever.
    /// </summary>
    internal static readonly TimeSpan KeepComplete = TimeSpan.FromDays(7);

    private const int MaxProblemLength = 200;

    /// <summary>The default encoder writes pure ASCII, which the varchar columns rely on.</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public required string Server { get; init; }

    /// <summary>Time of the last answer; a section may be older, which its note says.</summary>
    public required DateTimeOffset CollectedAt { get; init; }

    /// <summary>JSON by section name. A section of which nothing is known is absent.</summary>
    public required IReadOnlyDictionary<string, string> Sections { get; init; }

    /// <summary>By section name; empty when everything is complete and from the last run.</summary>
    public required IReadOnlyDictionary<string, SectionNote> Notes { get; init; }

    public T? Read<T>(string section)
        => Sections.TryGetValue(section, out var json) ? JsonSerializer.Deserialize<T>(json, Json) : default;

    public static LinuxSnapshot From(GetLinuxInventoryResult result, DateTimeOffset now)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var notes = new Dictionary<string, SectionNote>(StringComparer.Ordinal);

        // Every server has an os, packages, services, an address and a port (sshd listens).
        // None at all means that a tool or a parser failed; no timer or disk is a fact.
        One("os", result.Os, 4_000);
        // Name and version only: get_linux_inventory has the rest. Multiarch lists a package twice.
        Many("software", result.Software?.Select(p => p.Version is null ? p.Name : $"{p.Name} {p.Version}")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), 180_000, mayBeEmpty: false);
        Many("services", result.Services, 90_000, mayBeEmpty: false);
        Many("ports", result.Ports, 40_000, mayBeEmpty: false);
        Many("disks", result.Disks, 20_000, mayBeEmpty: true);
        // Container hosts have hundreds of interfaces without an address, and they change all the time.
        var interfaces = result.Network?.Interfaces.Where(i => i.Addresses.Count > 0).ToList();
        One("network", interfaces is { Count: > 0 } ? result.Network! with { Interfaces = interfaces } : null, 20_000);
        Many("timers", result.Timers, 20_000, mayBeEmpty: true);

        return new LinuxSnapshot { Server = result.Server, CollectedAt = now, Sections = sections, Notes = notes };

        void One<T>(string section, T? value, int maxBytes) where T : class
        {
            var json = value is null ? null : JsonSerializer.Serialize(value, Json);
            var fits = json?.Length <= maxBytes;
            Store(section, fits ? json : null, fits ? null : json is null ? "returned no rows" : "too large to store");
        }

        void Many<T>(string section, IReadOnlyList<T>? rows, int maxBytes, bool mayBeEmpty)
        {
            var (json, count) = SerializeRows(rows ?? [], maxBytes);
            var problem = count < rows?.Count ? $"only the first {count} of {rows.Count} rows are stored"
                : rows is null || (count == 0 && !mayBeEmpty) ? "returned no rows" : null;
            Store(section, count == 0 && (problem ?? Reported(section)) is not null ? null : json, problem);
        }

        void Store(string section, string? json, string? problem)
        {
            if (json is not null)
                sections[section] = json;
            if ((Reported(section) ?? problem) is { } text)
                notes[section] = new SectionNote(TextUtil.Truncate(text, MaxProblemLength), KeptFrom: null, Incomplete: true);
        }

        string? Reported(string section)
            => result.SectionErrors?.GetValueOrDefault(section)
                ?? (result.TruncatedSections?.Contains(section, StringComparer.Ordinal) == true ? "more rows than the limit" : null);
    }

    /// <summary>
    /// Fills what this run could not read with what an earlier one stored. Nothing good is
    /// replaced without a note, and nothing is kept without its date.
    /// </summary>
    public LinuxSnapshot MergedWith(LinuxSnapshot? previous)
    {
        if (previous is null)
            return this;

        var sections = new Dictionary<string, string>(Sections, StringComparer.Ordinal);
        var notes = new Dictionary<string, SectionNote>(Notes, StringComparer.Ordinal);
        foreach (var (section, note) in Notes)
        {
            if (!previous.Sections.TryGetValue(section, out var rows))
                continue;

            var earlier = previous.Notes.GetValueOrDefault(section);
            var from = earlier?.KeptFrom ?? previous.CollectedAt;
            var complete = earlier is not { Incomplete: true };
            if (Sections.ContainsKey(section) && !(complete && CollectedAt - from <= KeepComplete))
                continue;

            sections[section] = rows;
            notes[section] = new SectionNote(note.Problem, from, Incomplete: !complete);
        }

        return this with { Sections = sections, Notes = notes };
    }

    /// <summary>Cuts at whole rows. A character is a byte here, see <see cref="Json"/>.</summary>
    private static (string Json, int Count) SerializeRows<T>(IReadOnlyList<T> rows, int maxBytes)
    {
        var json = new StringBuilder("[");
        var count = 0;
        foreach (var row in rows)
        {
            var text = JsonSerializer.Serialize(row, Json);
            // The comma before it and the bracket at the end.
            if (json.Length + text.Length + 2 > maxBytes)
                break;
            if (count++ > 0)
                json.Append(',');
            json.Append(text);
        }

        return (json.Append(']').ToString(), count);
    }
}
