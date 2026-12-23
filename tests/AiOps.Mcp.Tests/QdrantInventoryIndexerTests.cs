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
        var snapshot = new LinuxSnapshot
        {
            Server = "web01", CollectedAt = Now, Sections = new Dictionary<string, string>(), Notes = new Dictionary<string, SectionNote>(),
        };

        await _indexer.IndexAsync(snapshot, default);
        await _indexer.RemoveLinuxAsync("web01", default);

        await _index.Received(1).UpsertAsync("web01", "linux", Vector, LinuxSummaryBuilder.Build(snapshot), Now, Arg.Any<CancellationToken>());
        await _index.Received(1).DeleteAsync("web01", "linux", Arg.Any<CancellationToken>());
        Assert.Equal(2, _index.ReceivedCalls().Count());
    }

    [Fact]
    public async Task A_windows_server_keeps_the_point_it_had_before_there_were_platforms()
    {
        var snapshot = new InventorySnapshot { Server = "web01", CollectedAt = Now };

        await _indexer.IndexAsync(snapshot, default);

        await _index.Received(1).UpsertAsync("web01", null, Vector, InventorySummaryBuilder.Build(snapshot), Now, Arg.Any<CancellationToken>());
    }
}
