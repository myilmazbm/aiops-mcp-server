using System.ComponentModel;
using System.Diagnostics;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using AiOps.Mcp.Tools.SearchInventory;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools.Linux;

/// <summary>
/// search_inventory for installations with Linux servers; ToolCatalog offers it in place of
/// SearchInventoryTool. It adds a literal search of the stored snapshots, because a server with
/// thousands of packages cannot be found by one of them through a vector.
/// </summary>
[McpServerToolType]
public static class FleetSearchTool
{
    private const int MaxNamesPerNote = 10;
    private const int MaxNameLength = 200;

    [McpServerTool(Name = "search_inventory", ReadOnly = true)]
    [Description("Searches the nightly inventory snapshots of all Windows and Linux servers. To find where something is installed or listening, put its name in double quotes, e.g. \"log4j\", \"openssl 1.1.1\" or \"port 8443\": all words of one quote must fit the same package, service or port, several quotes are alternatives. These hits carry matches. Without quotes the search also returns servers that are merely similar to the query, e.g. 'web servers with PHP'; they have no matches, which proves nothing. Read notes before you say that no server has something. Libraries packed inside an application, such as a log4j jar, are not in the inventory. Continue with get_linux_inventory for platform 'linux' and with get_inventory for platform 'windows'.")]
    public static async Task<SearchInventoryResult> SearchInventory(
        IEmbeddingClient embeddingClient,
        IVectorIndex vectorIndex,
        IStoredInventory storedInventory,
        IOptions<InventoryOptions> options,
        IOptions<LinuxOptions> linuxOptions,
        ILoggerFactory loggerFactory,
        [Description("Names in double quotes, or a question in natural language")] string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("query is required.");
        if (!storedInventory.Configured && !options.Value.SearchConfigured)
            throw new McpException(
                "search_inventory is not configured: set Inventory:SqlConnectionString, and for the similarity search Inventory:EmbeddingEndpoint and Inventory:QdrantEndpoint.");

        var logger = loggerFactory.CreateLogger("AiOps.Mcp.Tools.search_inventory");
        var stopwatch = Stopwatch.StartNew();
        var linuxServers = linuxOptions.Value.Servers;
        var words = LiteralQuery.Parse(query);
        var notes = new List<string>();

        LiteralResult? literal = null;
        if (!storedInventory.Configured)
        {
            notes.Add("Literal search needs Inventory:SqlConnectionString.");
        }
        else
        {
            try
            {
                literal = words.Searchable
                    ? await LiteralSearch.RunAsync(storedInventory, words, linuxServers, options.Value.Servers, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false)
                    : new LiteralResult([], 0, [], [], [], []);
                AddLiteralNotes(notes, words, literal, options.Value.Servers.Length > 0);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The stored inventory could not be read");
                notes.Add("The stored inventory could not be read; see the log of the service.");
            }
        }

        var results = (literal?.Hits ?? []).Select(hit => new InventorySearchHit
        {
            Server = hit.Server,
            Platform = hit.Platform,
            Score = null,
            Matches = hit.Matches,
            CollectedAt = hit.CollectedAt,
        }).ToList();

        // Whoever quotes a name and finds it does not want servers without it.
        var room = words.Quoted && results.Count > 0 ? 0 : SearchInventoryTool.ResultLimit - results.Count;
        IReadOnlyList<InventorySearchHit>? similar = null;
        if (room > 0 && !options.Value.SearchConfigured)
        {
            notes.Add("Similarity search needs Inventory:EmbeddingEndpoint and Inventory:QdrantEndpoint.");
        }
        else if (room > 0)
        {
            try
            {
                var hits = await SearchInventoryTool.SimilarAsync(embeddingClient, vectorIndex, query, options.Value.Servers, linuxServers, cancellationToken).ConfigureAwait(false);
                similar = hits?.Select(h => SearchInventoryTool.ToHit(h) with { Platform = h.Platform ?? InventoryPlatform.Windows })
                    .Where(h => !results.Exists(r => r.Platform == h.Platform && string.Equals(r.Server, h.Server, StringComparison.OrdinalIgnoreCase)))
                    .Take(room).ToList();
                if (similar is null)
                    notes.Add("The similarity search has no index yet. The nightly inventory sweep creates it; if a night has passed since the installation, see the log of the service.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The similarity search failed");
                notes.Add("The similarity search failed; see the log of the service.");
            }
        }

        if (literal is null && similar is null)
            throw new McpException($"search_inventory could not search. {string.Join(' ', notes)}");

        logger.LogInformation(
            "search_inventory queryLength={QueryLength} literal={LiteralCount} similar={SimilarCount} took {ElapsedMs} ms",
            query.Length, literal?.Total, similar?.Count, stopwatch.ElapsedMilliseconds);

        return new SearchInventoryResult
        {
            Results = [.. results, .. similar ?? []],
            ServersWithMatches = words.Searchable ? literal?.Total : null,
            Notes = notes.Count > 0 ? notes : null,
        };
    }

    private static void AddLiteralNotes(List<string> notes, LiteralQuery words, LiteralResult literal, bool windows)
    {
        if (!words.Quoted && literal.Total == 0)
        {
            // The gaps below would say nothing about servers that are only similar.
            notes.Add("Servers without matches are only similar to the query. To find every server that has something, put its name in double quotes.");
            return;
        }

        if (words.Quoted && words.Ignored > 0)
            notes.Add($"{words.Ignored} of the quoted texts were not searched. A search takes 10 texts of at most 10 words, and a single letter is not enough.");
        if (literal.Total > literal.Hits.Count)
            notes.Add($"{literal.Total} servers match, {literal.Hits.Count} are listed. Add a version to narrow it.");
        if (literal is { Total: > 0, PerText.Count: > 1 })
            notes.Add($"Servers per quoted text: {string.Join(", ", literal.PerText.Select(t => $"\"{TextUtil.Truncate(t.Text, MaxNameLength)}\" {t.Servers}"))}.");
        if (literal.Total == 0 && words.Searchable)
            notes.Add("No stored package, service or port matches the quoted words.");
        if (words.HasUnknownPattern)
            notes.Add("Comparisons (<, >, =, 3+) and wildcards inside a word or before a number are not supported. Search for the name alone; matches show the version.");
        if (windows && words.CanMeanUdpPort)
            notes.Add("UDP ports of Windows servers are not stored.");
        AddNames("No stored inventory yet", literal.Missing);
        AddNames("Incomplete", literal.Incomplete);
        AddNames("Not refreshed for more than 2 days", literal.Stale);

        void AddNames(string label, IReadOnlyList<string> names)
        {
            if (names.Count == 0)
                return;
            var more = names.Count > MaxNamesPerNote ? $" and {names.Count - MaxNamesPerNote} more" : string.Empty;
            notes.Add($"{label}: {string.Join(", ", names.Take(MaxNamesPerNote).Select(n => TextUtil.Truncate(n, MaxNameLength)))}{more}.");
        }
    }
}
