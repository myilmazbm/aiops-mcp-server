using AiOps.Contracts;

namespace AiOps.Mcp.Inventory.Search;

public interface IInventoryIndexer
{
    /// <summary>Embeds a snapshot summary and upserts it into the vector index.</summary>
    Task IndexAsync(InventorySnapshot snapshot, CancellationToken cancellationToken);

    /// <inheritdoc cref="IndexAsync(InventorySnapshot, CancellationToken)"/>
    Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken);

    /// <summary>Removes a Linux server from the vector index; no error when it is not there.</summary>
    Task RemoveLinuxAsync(string server, CancellationToken cancellationToken);
}

/// <summary>Used when embedding/Qdrant is not configured; the sweep then only writes SQL.</summary>
public sealed class NoOpInventoryIndexer : IInventoryIndexer
{
    public Task IndexAsync(InventorySnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RemoveLinuxAsync(string server, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class QdrantInventoryIndexer(IEmbeddingClient embeddingClient, IVectorIndex vectorIndex) : IInventoryIndexer
{
    public Task IndexAsync(InventorySnapshot snapshot, CancellationToken cancellationToken)
        => IndexAsync(snapshot.Server, platform: null, InventorySummaryBuilder.Build(snapshot), snapshot.CollectedAt, cancellationToken);

    public Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken)
        => IndexAsync(snapshot.Server, InventoryPlatform.Linux, LinuxSummaryBuilder.Build(snapshot), snapshot.CollectedAt, cancellationToken);

    public Task RemoveLinuxAsync(string server, CancellationToken cancellationToken)
        => vectorIndex.DeleteAsync(server, InventoryPlatform.Linux, cancellationToken);

    private async Task IndexAsync(
        string server, string? platform, string summary, DateTimeOffset collectedAt, CancellationToken cancellationToken)
    {
        var vectors = await embeddingClient.EmbedAsync([summary], cancellationToken).ConfigureAwait(false);
        await vectorIndex.UpsertAsync(server, platform, vectors[0], summary, collectedAt, cancellationToken)
            .ConfigureAwait(false);
    }
}
