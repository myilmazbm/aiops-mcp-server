using System.Globalization;
using System.Text.Json;

namespace AiOps.Mcp.Inventory;

/// <param name="Problem">Why the section is not what the server has now.</param>
/// <param name="KeptFrom">The stored rows are from this earlier run; null when they are from this one, or there are none.</param>
/// <param name="Incomplete">The stored rows are themselves incomplete, or there are none.</param>
public sealed record SectionNote(string Problem, DateTimeOffset? KeptFrom, bool Incomplete)
{
    public const int MaxProblemLength = 200;

    /// <summary>
    /// Yesterday's complete list is better than one that a timeout cut. But some servers print a
    /// warning on every run, and theirs must not stay at the state of the first warning forever.
    /// </summary>
    internal static readonly TimeSpan KeepComplete = TimeSpan.FromDays(7);

    /// <summary>The notes of one server as they are stored, by section name.</summary>
    internal static string? Write(IReadOnlyDictionary<string, SectionNote> notes)
        => notes.Count == 0 ? null : JsonSerializer.Serialize(notes, LinuxSnapshot.Json);

    internal static IReadOnlyDictionary<string, SectionNote> Read(string? json)
        => (json is null ? null : JsonSerializer.Deserialize<Dictionary<string, SectionNote>>(json, LinuxSnapshot.Json))
            ?? new Dictionary<string, SectionNote>(StringComparer.Ordinal);

    /// <summary>For the log.</summary>
    internal static string Describe(IReadOnlyDictionary<string, SectionNote> notes)
        => string.Join("; ", notes.Select(n => $"{n.Key}: {n.Value.Problem}"));

    /// <summary>
    /// First line of a stored summary, whose date is that of the last run: "older rows: ports
    /// (2026-12-19)". Empty when nothing was kept.
    /// </summary>
    internal static string DescribeOlder(IReadOnlyDictionary<string, SectionNote> notes)
    {
        var older = notes.Where(n => n.Value.KeptFrom is not null).OrderBy(n => n.Key, StringComparer.Ordinal)
            .Select(n => string.Create(CultureInfo.InvariantCulture, $"{n.Key} ({n.Value.KeptFrom:yyyy-MM-dd})")).ToList();
        return older.Count == 0 ? string.Empty : $"older rows: {string.Join(", ", older)}\n";
    }
}
