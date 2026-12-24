using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using NSubstitute;

namespace AiOps.Mcp.Tests;

/// <summary>Without the platform, a Linux server would replace or delete the vector of a Windows server of the same name.</summary>
public class QdrantInventoryIndexerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly float[] Vector = [1f];

    private readonly IEmbeddingClient _embedder = Substitute.For<IEmbeddingClient>();
    private readonly IVectorIndex _index = Substitute.For<IVectorIndex>();
    private readonly QdrantInventoryIndexer _indexer;

    public QdrantInventoryIndexerTests()
    {
        _embedder.EmbedAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>()).Returns([Vector]);
        _indexer = new QdrantInventoryIndexer(_embedder, _index);
    }

    [Fact]
    public async Task A_linux_server_is_stored_and_removed_as_one()
    {
        // What was kept from an earlier run is told with the summary; the vector does not change.
        var snapshot = new LinuxSnapshot
        {
            Server = "web01", CollectedAt = Now, Sections = new Dictionary<string, string>(), Notes = Notes,
        };

        await _indexer.IndexAsync(snapshot, default);
        await _indexer.RemoveAsync("web01", "linux", default);

        await _embedder.Received(1).EmbedAsync(Arg.Is<IReadOnlyList<string>>(t => t.Single() == LinuxSummaryBuilder.Build(snapshot)), Arg.Any<CancellationToken>());
        await _index.Received(1).UpsertAsync("web01", "linux", Vector, Older + LinuxSummaryBuilder.Build(snapshot), Now, Arg.Any<CancellationToken>());
        await _index.Received(1).DeleteAsync("web01", "linux", Arg.Any<CancellationToken>());
        Assert.Equal(2, _index.ReceivedCalls().Count());
    }

    [Fact]
    public async Task A_windows_server_keeps_the_point_it_had_before_there_were_platforms()
    {
        var inventory = new InventorySnapshot { Server = "web01", CollectedAt = Now };
        var summary = InventorySummaryBuilder.Build(inventory);

        await _indexer.IndexAsync(new WindowsSnapshot(inventory, new Dictionary<string, SectionNote>()), default);
        await _indexer.IndexAsync(new WindowsSnapshot(inventory, Notes), default);
        await _indexer.RemoveAsync("web01", platform: null, default);

        await _embedder.Received(2).EmbedAsync(Arg.Is<IReadOnlyList<string>>(t => t.Single() == summary), Arg.Any<CancellationToken>());
        await _index.Received(1).UpsertAsync("web01", null, Vector, summary, Now, Arg.Any<CancellationToken>());
        await _index.Received(1).UpsertAsync("web01", null, Vector, Older + summary, Now, Arg.Any<CancellationToken>());
        await _index.Received(1).DeleteAsync("web01", null, Arg.Any<CancellationToken>());
    }

    private const string Older = "older rows: ports (2026-12-19), software (2026-12-18)\n";

    private static readonly Dictionary<string, SectionNote> Notes = new()
    {
        ["software"] = new("Access denied", new DateTimeOffset(2026, 12, 18, 23, 0, 0, TimeSpan.Zero), Incomplete: false),
        ["tasks"] = new("Invalid class", null, Incomplete: true), // nothing was kept
        ["ports"] = new("Access denied", new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero), Incomplete: false),
    };
}
