using System.Globalization;
using System.Numerics;
using System.Text.Json;
using AiOps.Contracts;

namespace AiOps.Mcp.Inventory.Search;

/// <param name="CollectedAt">The oldest of the sections that match.</param>
/// <param name="Matches">For people and the LLM to read: "software openssl-libs 1.1.1k-12.el8_9".</param>
internal sealed record LiteralHit(string Platform, string Server, DateTimeOffset CollectedAt, IReadOnlyList<string> Matches);

/// <param name="Total">All servers that match, also beyond <see cref="LiteralSearch.MaxServers"/>.</param>
/// <param name="PerText">The same number for each text of the query, because one can hide another.</param>
/// <param name="Missing">Configured servers without a stored snapshot.</param>
/// <param name="Incomplete">
/// Servers whose searched sections are not all there. The reason is left out, because it can be
/// text of that server, which must not speak in an answer about all of them.
/// </param>
/// <param name="Stale">Servers that the last runs did not refresh, with the date.</param>
internal sealed record LiteralResult(
    IReadOnlyList<LiteralHit> Hits, int Total, IReadOnlyList<(string Text, int Servers)> PerText,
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
                var gaps = new List<string>();
                if (Search(row, query, gaps) is { } found)
                    hits.Add((found.Phrases, new LiteralHit(row.Platform, server, found.CollectedAt, found.Matches)));
                if (gaps.Count > 0)
                    incomplete.Add($"{server} ({string.Join("; ", gaps)})");
            }
            catch (JsonException)
            {
                incomplete.Add($"{server} (unreadable)");
            }
        }

        hits = hits.OrderByDescending(h => BitOperations.PopCount((uint)h.Phrases)).ThenBy(h => h.Hit.Server, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Hit.Platform, StringComparer.Ordinal).ToList();
        return new LiteralResult(
            Cut(hits, h => h.Phrases, MaxServers).ConvertAll(h => h.Hit), hits.Count,
            query.Texts.Select((text, i) => (text, hits.Count(h => (h.Phrases & (1 << i)) != 0))).ToList(),
            Sorted(expected.Values.SelectMany(e => e.Values)), Sorted(incomplete), Sorted(stale));

        static Dictionary<string, string> BySpelling(IEnumerable<string> servers)
            => servers.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(s => s, StringComparer.OrdinalIgnoreCase);
        static List<string> Sorted(IEnumerable<string> names) => names.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static (int Phrases, DateTimeOffset CollectedAt, List<string> Matches)? Search(
        StoredServer row, LiteralQuery query, List<string> gaps)
    {
        var linux = row.Platform == InventoryPlatform.Linux;
        var notes = SqlLinuxInventoryRepository.ReadNotes(row.Notes);
        var collectedAt = row.CollectedAt;
        var phrases = 0;
        var section = 1 << LiteralQuery.MaxPhrases;
        var matches = new List<(int Groups, string Text)>();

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
        var shown = Cut(matches, m => m.Groups, MaxMatches).ConvertAll(m => m.Text);
        if (matches.Count > shown.Count)
            shown.Add($"and {matches.Count - shown.Count} more");
        return (phrases, collectedAt, shown);

        // The text is made for matches only: a fleet has more than a million rows.
        void Section<T>(string name, string? json, Func<T, (string Name, string? Version)> words, Func<T, string> text)
        {
            var rows = json is null ? null : JsonSerializer.Deserialize<List<T>>(json, JsonSerializerOptions.Web);
            var note = notes.GetValueOrDefault(name);
            if (rows is null)
                gaps.Add($"{name}: missing");
            else if (note is not null)
                gaps.Add($"{name}: {(note.KeptFrom is { } from ? $"rows of {Date(from)}" : "perhaps not all rows")}");
            // The sweep for Windows cuts there and keeps no trace of it.
            else if (!linux && rows.Count >= InventoryCollector.MaxRowsPerSection)
                gaps.Add($"{name}: only the first {InventoryCollector.MaxRowsPerSection} rows are stored");

            var kind = name == "software" ? name : name[..^1];
            var found = (rows ?? []).Select(r => (Row: r, Words: words(r)))
                .Select(r => (r.Row, r.Words.Name, Phrases: query.Fits(r.Words.Name, r.Words.Version))).Where(r => r.Phrases != 0)
                .Select(r => (r.Name, r.Phrases, Text: TextUtil.Truncate($"{kind} {text(r.Row)}", MaxMatchLength)))
                .OrderBy(r => r.Name.Length).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Text, StringComparer.Ordinal).ToList();
            matches.AddRange(found.Select(r => (r.Phrases | section, r.Text)));
            phrases = found.Aggregate(phrases, (all, r) => all | r.Phrases);
            section <<= 1;
            if (found.Count > 0 && note?.KeptFrom < collectedAt)
                collectedAt = note.KeptFrom.Value;
        }
    }

    /// <summary>
    /// Cuts a list so that a large group does not hide a small one: nginx has a dozen packages
    /// and one port. The groups take turns; the order of the list stays.
    /// </summary>
    /// <param name="groups">A bit for each group of the item: the texts it fits, and its section.</param>
    private static List<T> Cut<T>(List<T> items, Func<T, int> groups, int max)
    {
        if (items.Count <= max)
            return items;

        var all = items.Aggregate(0, (bits, item) => bits | groups(item));
        var picked = new SortedSet<int>();
        for (var share = 1; picked.Count < max; share++)
        {
            for (var group = 1; group <= all && picked.Count < max; group <<= 1)
            {
                bool InGroup(int index) => (groups(items[index]) & group) != 0;
                if (picked.Count(InGroup) < share
                    && Enumerable.Range(0, items.Count).FirstOrDefault(i => !picked.Contains(i) && InGroup(i), -1) is >= 0 and var next)
                    picked.Add(next);
            }
        }

        return picked.Select(i => items[i]).ToList();
    }

    private static string Port(int port, string protocol, string? owner) => $"port {port}/{protocol} {owner}";

    private static string Details(params string?[] values)
        => values.OfType<string>().ToList() is { Count: > 0 } known ? $" ({string.Join(", ", known)})" : string.Empty;

    private static string Date(DateTimeOffset time) => time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
