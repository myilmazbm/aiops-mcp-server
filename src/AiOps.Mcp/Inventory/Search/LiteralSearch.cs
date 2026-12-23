using System.Globalization;
using System.Text.Json;
using AiOps.Contracts;

namespace AiOps.Mcp.Inventory.Search;

/// <param name="CollectedAt">The oldest of the sections that match.</param>
/// <param name="Matches">For people and the LLM to read: "software openssl-libs 1:1.1.1k-12.el8_9".</param>
internal sealed record LiteralHit(string Platform, string Server, DateTimeOffset CollectedAt, IReadOnlyList<string> Matches);

/// <param name="Total">All servers that match, also beyond <see cref="LiteralSearch.MaxServers"/>.</param>
/// <param name="Missing">Configured servers without a stored snapshot.</param>
/// <param name="Incomplete">Servers whose searched sections are not all there, with the reason.</param>
/// <param name="Stale">Servers that the last runs did not refresh, with the date.</param>
internal sealed record LiteralResult(
    IReadOnlyList<LiteralHit> Hits, int Total,
    IReadOnlyList<string> Missing, IReadOnlyList<string> Incomplete, IReadOnlyList<string> Stale);

/// <summary>
/// Finds the servers whose stored packages, services or ports contain the words of a query.
/// One vector per server cannot answer "where is package X" among thousands of names.
/// </summary>
internal static class LiteralSearch
{
    /// <summary>Hard caps; they protect the LLM context.</summary>
    public const int MaxServers = 50;
    public const int MaxMatches = 5;
    private const int MaxMatchLength = 200;

    /// <summary>Two nights: one failed run is ordinary.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(48);

    public static async Task<LiteralResult> RunAsync(
        IStoredInventory inventory, LiteralQuery query, IEnumerable<string> linuxServers, IEnumerable<string> windowsServers,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The rows of servers that were removed from the configuration do not count.
        var expected = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            [InventoryPlatform.Linux] = BySpelling(linuxServers),
            [InventoryPlatform.Windows] = BySpelling(windowsServers),
        };
        var hits = new List<(int Phrases, LiteralHit Hit)>();
        var incomplete = new List<string>();
        var stale = new List<string>();

        await foreach (var row in inventory.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!expected[row.Platform].Remove(row.Server, out var server))
                continue;
            if (now - row.CollectedAt > Fresh)
                stale.Add($"{server} ({Date(row.CollectedAt)})");

            try
            {
                var phrases = new HashSet<int>();
                var gaps = new List<string>();
                if (Search(row, query, phrases, gaps) is { } found)
                    hits.Add((phrases.Count, new LiteralHit(row.Platform, server, found.CollectedAt, found.Matches)));
                if (gaps.Count > 0)
                    incomplete.Add($"{server} ({string.Join("; ", gaps)})");
            }
            catch (JsonException)
            {
                incomplete.Add($"{server} (unreadable)");
            }
        }

        return new LiteralResult(
            hits.OrderByDescending(h => h.Phrases).ThenBy(h => h.Hit.Server, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Hit.Platform, StringComparer.Ordinal).Take(MaxServers).Select(h => h.Hit).ToList(),
            hits.Count,
            Sorted(expected.Values.SelectMany(e => e.Values)), Sorted(incomplete), Sorted(stale));

        static Dictionary<string, string> BySpelling(IEnumerable<string> servers)
            => servers.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(s => s, StringComparer.OrdinalIgnoreCase);
        static List<string> Sorted(IEnumerable<string> names) => names.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static (DateTimeOffset CollectedAt, List<string> Matches)? Search(
        StoredServer row, LiteralQuery query, HashSet<int> phrases, List<string> gaps)
    {
        var linux = row.Platform == InventoryPlatform.Linux;
        var notes = SqlLinuxInventoryRepository.ReadNotes(row.Notes);
        var collectedAt = row.CollectedAt;
        var matches = new List<string>();

        if (linux)
        {
            Section<string>("software", row.Software, p => p.IndexOf(' ') is > 0 and var i ? (p[..i], p[(i + 1)..]) : (p, null), p => p);
            Section<LinuxService>("services", row.Services, s => (s.Name, null), s => $"{s.Name}{Details(s.State, s.StartType)}");
            Section<LinuxPort>("ports", row.Ports, p => (Port(p.Port, p.Protocol, p.Unit ?? p.User), null),
                p => $"{p.Port}/{p.Protocol} on {p.Address}{Details(p.Unit ?? p.User)}");
        }
        else
        {
            Section<SoftwareDto>("software", row.Software, s => (s.Name, s.Version), s => $"{s.Name} {s.Version}".TrimEnd());
            Section<ServiceDto>("services", row.Services, s => ($"{s.Name} {s.DisplayName}", null),
                s => $"{s.Name} {s.DisplayName}".TrimEnd() + Details(s.Status, s.StartType));
            Section<ListeningPortDto>("ports", row.Ports, p => (Port(p.Port, "tcp", p.ProcessName), null),
                p => $"{p.Port}/tcp on {p.Address}{Details(p.ProcessName)}");
        }

        if (matches.Count == 0)
            return null;
        if (matches.Count > MaxMatches)
            matches = [.. matches.Take(MaxMatches), $"and {matches.Count - MaxMatches} more"];
        return (collectedAt, matches);

        // The text is made for matches only: a fleet has more than a million rows.
        void Section<T>(string name, string? json, Func<T, (string Name, string? Version)> words, Func<T, string> text)
        {
            var rows = json is null ? null : JsonSerializer.Deserialize<List<T>>(json, JsonSerializerOptions.Web);
            var note = notes.GetValueOrDefault(name);
            if (note is not null)
                gaps.Add($"{name}: {note.Problem}{(note.KeptFrom is { } from ? $"; rows of {Date(from)}" : "")}");
            else if (rows is null)
                gaps.Add($"{name}: not collected");
            // The sweep for Windows cuts there and keeps no trace of it.
            else if (!linux && rows.Count >= InventoryCollector.MaxRowsPerSection)
                gaps.Add($"{name}: only the first {InventoryCollector.MaxRowsPerSection} rows are stored");

            var kind = name == "software" ? name : name[..^1];
            var found = (rows ?? []).Select(r => (Row: r, Words: words(r)))
                .Where(r => query.Fits(r.Words.Name, r.Words.Version, phrases))
                .Select(r => (r.Words.Name, Text: TextUtil.Truncate($"{kind} {text(r.Row)}", MaxMatchLength)))
                .OrderBy(r => r.Name.Length).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Text, StringComparer.Ordinal)
                .Select(r => r.Text).ToList();
            matches.AddRange(found);
            if (found.Count > 0 && note?.KeptFrom < collectedAt)
                collectedAt = note.KeptFrom.Value;
        }
    }

    private static string Port(int port, string protocol, string? owner) => $"port {port}/{protocol} {owner}";

    private static string Details(params string?[] values)
        => values.OfType<string>().ToList() is { Count: > 0 } known ? $" ({string.Join(", ", known)})" : string.Empty;

    private static string Date(DateTimeOffset time) => time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
