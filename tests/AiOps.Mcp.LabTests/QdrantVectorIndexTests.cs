using System.Text;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Qdrant.Client;

namespace AiOps.Mcp.LabTests;

/// <summary>
/// Real-Qdrant tests for the vector index. Requires a local Qdrant (gRPC on 6334) or
/// AIOPS_QDRANT_ENDPOINT pointing at one; skipped otherwise. Not run in CI.
/// </summary>
public sealed class QdrantVectorIndexTests : IAsyncLifetime
{
    private static readonly string? AskedFor = Environment.GetEnvironmentVariable("AIOPS_QDRANT_ENDPOINT");
    private static readonly string Endpoint = string.IsNullOrEmpty(AskedFor) ? "http://127.0.0.1:6334" : AskedFor;

    private readonly string _collection = $"labtest-{Guid.NewGuid():N}";
    private bool _available;

    private QdrantVectorIndex CreateIndex()
        => new(
            Options.Create(new InventoryOptions { QdrantEndpoint = Endpoint, QdrantCollection = _collection }),
            NullLogger<QdrantVectorIndex>.Instance);

    private static QdrantClient CreateClient()
    {
        var uri = new Uri(Endpoint);
        return new QdrantClient(uri.Host, uri.Port, https: uri.Scheme == "https", grpcTimeout: TimeSpan.FromSeconds(10));
    }

    public async Task InitializeAsync()
    {
        try
        {
            using var client = CreateClient();
            await client.HealthAsync();
            _available = true;
        }
        // A server that was asked for and does not answer is a failure, not a reason to skip.
        catch (Exception) when (string.IsNullOrEmpty(AskedFor))
        {
            _available = false;
        }
    }

    public async Task DisposeAsync()
    {
        if (!_available)
            return;

        using var client = CreateClient();
        try
        {
            await client.DeleteCollectionAsync(_collection);
        }
        catch (Exception)
        {
            // collection may not exist if the test skipped early
        }
    }

    [SkippableFact]
    public async Task Upsert_and_search_round_trip_with_payload()
    {
        Skip.IfNot(_available, "Qdrant not reachable");
        var index = CreateIndex();
        var collectedAt = new DateTimeOffset(2026, 7, 6, 2, 0, 0, TimeSpan.Zero);

        await index.UpsertAsync("SQL01", null, [1f, 0f, 0f, 0f], "server: SQL01\nsoftware: SQL Server", collectedAt, CancellationToken.None);
        await index.UpsertAsync("WEB01", null, [0f, 1f, 0f, 0f], "server: WEB01\nsoftware: IIS", collectedAt, CancellationToken.None);

        var hits = (await index.SearchAsync([0.9f, 0.1f, 0f, 0f], limit: 2, ["sql01", "web01"], [], CancellationToken.None))!;

        Assert.Equal(2, hits.Count);
        Assert.Equal("SQL01", hits[0].Server); // closest first
        Assert.Contains("SQL Server", hits[0].Summary);
        Assert.Equal(collectedAt, hits[0].CollectedAt);
        Assert.True(hits[0].Score > hits[1].Score);
    }

    [SkippableFact]
    public async Task Reupserting_a_server_in_any_casing_keeps_a_single_point()
    {
        Skip.IfNot(_available, "Qdrant not reachable");
        var index = CreateIndex();
        var now = DateTimeOffset.UtcNow;

        await index.UpsertAsync("srv1.contoso.local", null, [1f, 0f, 0f, 0f], "old summary", now, CancellationToken.None);
        await index.UpsertAsync("SRV1.CONTOSO.LOCAL", null, [1f, 0f, 0f, 0f], "new summary", now, CancellationToken.None);

        var hits = (await index.SearchAsync([1f, 0f, 0f, 0f], limit: 10, ["srv1.contoso.local", "SRV1.CONTOSO.LOCAL"], [], CancellationToken.None))!;

        var hit = Assert.Single(hits); // one point, not two
        Assert.Equal("new summary", hit.Summary);
    }

    [SkippableFact]
    public async Task A_linux_and_a_windows_server_of_one_name_are_two_points_and_one_can_be_deleted()
    {
        Skip.IfNot(_available, "Qdrant not reachable");
        var index = CreateIndex();
        var now = DateTimeOffset.UtcNow;
        string[] windows = ["web01"];
        string[] linux = ["web01", "lnx01"];

        // Before the first upsert there is no collection.
        await index.DeleteAsync("web01", "linux", CancellationToken.None);
        Assert.Null(await index.SearchAsync([1f, 0f, 0f, 0f], limit: 10, [.. windows], [.. linux], CancellationToken.None));

        await index.UpsertAsync("web01", null, [1f, 0f, 0f, 0f], "windows summary", now, CancellationToken.None);
        await index.UpsertAsync("web01", "linux", [1f, 0f, 0f, 0f], "linux summary", now, CancellationToken.None);
        await index.UpsertAsync("lnx01", "linux", [1f, 0f, 0f, 0f], "linux summary", now, CancellationToken.None);
        var hits = (await index.SearchAsync([1f, 0f, 0f, 0f], limit: 10, [.. windows], [.. linux], CancellationToken.None))!;
        Assert.Equal([null, "linux", "linux"], hits.Select(h => h.Platform).Order());

        // The others are left out before the limit applies, whichever platform they have.
        hits = (await index.SearchAsync([1f, 0f, 0f, 0f], limit: 1, windows, [], CancellationToken.None))!;
        Assert.Equal("windows summary", Assert.Single(hits).Summary);
        hits = (await index.SearchAsync([1f, 0f, 0f, 0f], limit: 1, [], ["LNX01"], CancellationToken.None))!;
        Assert.Equal("lnx01", Assert.Single(hits).Server);
        Assert.Empty((await index.SearchAsync([1f, 0f, 0f, 0f], limit: 10, ["lnx01"], [], CancellationToken.None))!);

        await index.DeleteAsync("WEB01", "linux", CancellationToken.None);
        hits = (await index.SearchAsync([1f, 0f, 0f, 0f], limit: 10, [.. windows], [.. linux], CancellationToken.None))!;
        Assert.Equal(["lnx01", "web01"], hits.Select(h => h.Server).Order());
    }

    [SkippableFact]
    public async Task A_collection_that_was_removed_is_created_again()
    {
        Skip.IfNot(_available, "Qdrant not reachable");
        var index = CreateIndex();
        await index.UpsertAsync("srv1", null, [1f, 0f, 0f, 0f], "old", DateTimeOffset.UtcNow, CancellationToken.None);
        using (var client = CreateClient())
            await client.DeleteCollectionAsync(_collection);

        // Like the servers of a night: all find out at the same time.
        await Task.WhenAll(Enumerable.Range(1, 20).Select(i => index.UpsertAsync($"srv{i}", null, [1f, 0f, 0f, 0f], "new", DateTimeOffset.UtcNow, CancellationToken.None)));

        Assert.Equal(20, (await index.SearchAsync([1f, 0f, 0f, 0f], limit: 100, [.. Enumerable.Range(1, 500).Select(i => $"srv{i}")], [], CancellationToken.None))!.Count);
    }

    /// <summary>Stands in for bge-m3: texts that share words are close. It knows nothing of meaning.</summary>
    private sealed class WordEmbedder : IEmbeddingClient
    {
        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<float[]>>(texts.Select(text =>
            {
                var vector = new float[1024];
                foreach (var word in text.ToLowerInvariant().Split([' ', ';', ':', '(', ')', '\n', '/'], StringSplitOptions.RemoveEmptyEntries).Distinct())
                    vector[Encoding.UTF8.GetBytes(word).Aggregate(17, (hash, b) => ((hash * 31) + b) & 1023)] = 1;
                return vector;
            }).ToList());
    }

    private sealed class MemoryRepository : ILinuxInventoryRepository
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LinuxSnapshot> _rows = new();
        public Task<LinuxSnapshot?> FindAsync(string server, CancellationToken cancellationToken) => Task.FromResult(_rows.GetValueOrDefault(server));
        public Task<IReadOnlyList<string>> ListServersAsync(DateTimeOffset before, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([.. _rows.Values.Where(r => r.CollectedAt < before).Select(r => r.Server)]);
        public void Age(TimeSpan by)
        {
            foreach (var row in _rows.Values)
                _rows[row.Server] = row with { CollectedAt = row.CollectedAt - by };
        }
        public async Task<bool> DeleteAsync(string server, DateTimeOffset before, Func<CancellationToken, Task> deleteTheRest, CancellationToken cancellationToken)
        {
            await deleteTheRest(cancellationToken);
            return _rows.TryRemove(server, out _);
        }
        public Task UpsertAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken)
        {
            _rows[snapshot.Server] = snapshot;
            return Task.CompletedTask;
        }
    }

    [SkippableFact]
    public async Task A_night_is_indexed_found_and_forgotten()
    {
        Skip.IfNot(_available, "Qdrant not reachable");
        var index = CreateIndex();
        var embedder = new WordEmbedder();
        var indexer = new QdrantInventoryIndexer(embedder, index);
        var repository = new MemoryRepository();
        var inventory = Options.Create(new InventoryOptions { QdrantEndpoint = Endpoint, QdrantCollection = _collection, EmbeddingEndpoint = "http://unused", Servers = ["web01.contoso.local"] });
        string[] servers = ["web01.contoso.local", "db01.contoso.local"];

        LinuxOptions Linux(string[] names) => new() { Servers = names, KnownHostsFile = @"C:\known_hosts" };
        Task SweepAsync(string[] names) => new LinuxInventorySweep(
            new FakeLinuxRole(s => FakeLinuxRole.Healthy(s, s.StartsWith("db", StringComparison.Ordinal) ? "postgresql-server\t16.4-1.el9" : "nginx\t1.26-1.el9")),
            repository, indexer, Options.Create(Linux(names)), NullLogger<LinuxInventorySweep>.Instance).SweepOnceAsync(CancellationToken.None);
        // Without SQL, so that only the similarity search answers.
        Task<SearchInventoryResult> SearchAsync(string query) => FleetSearchTool.SearchInventory(
            embedder, index, new SqlStoredInventory(new InventoryDatabase(inventory, NullLogger<InventoryDatabase>.Instance)), inventory,
            Options.Create(Linux(servers)), NullLoggerFactory.Instance, query, CancellationToken.None);

        await SweepAsync(servers);
        await indexer.IndexAsync(new WindowsSnapshot(new InventorySnapshot
        {
            Server = "web01.contoso.local", CollectedAt = DateTimeOffset.UtcNow, Software = [new SoftwareDto { Name = "Exchange", Version = "15.2" }],
        }, new Dictionary<string, SectionNote>()), CancellationToken.None);

        var found = (await SearchAsync("which linux server runs postgresql-server")).Results;
        Assert.Equal(("db01.contoso.local", "linux"), (found[0].Server, found[0].Platform));
        Assert.Contains("postgresql-server", found[0].Summary, StringComparison.Ordinal);
        Assert.True(found[0].Score > found[1].Score);
        Assert.Equal(("web01.contoso.local", "windows"), ((await SearchAsync("exchange")).Results[0].Server, (await SearchAsync("exchange")).Results[0].Platform));

        // A week later, one has left the configuration. The Windows server of the other name stays.
        repository.Age(TimeSpan.FromDays(8));
        await SweepAsync(servers[..1]);
        found = (await SearchAsync("which linux server runs postgresql-server")).Results;
        Assert.Equal([("web01.contoso.local", "linux"), ("web01.contoso.local", "windows")], found.Select(h => (h.Server, h.Platform!)).Order());
    }
}
