
namespace AiOps.Mcp.Inventory.Search;

public interface IInventoryIndexer
{
    /// <summary>Embeds a snapshot summary and upserts it into the vector index.</summary>
    Task IndexAsync(WindowsSnapshot snapshot, CancellationToken cancellationToken);

    /// <inheritdoc cref="IndexAsync(WindowsSnapshot, CancellationToken)"/>
    Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken);

    /// <summary>Removes a server from the vector index; no error when it is not there.</summary>
    /// <param name="platform">Null for Windows.</param>
    Task RemoveAsync(string server, string? platform, CancellationToken cancellationToken);
}

/// <summary>Used when embedding/Qdrant is not configured; the sweep then only writes SQL.</summary>
public sealed class NoOpInventoryIndexer : IInventoryIndexer
{
    public Task IndexAsync(WindowsSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RemoveAsync(string server, string? platform, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class QdrantInventoryIndexer(IEmbeddingClient embeddingClient, IVectorIndex vectorIndex) : IInventoryIndexer
{
    public Task IndexAsync(WindowsSnapshot snapshot, CancellationToken cancellationToken)
        => IndexAsync(snapshot.Inventory.Server, platform: null, InventorySummaryBuilder.Build(snapshot.Inventory), snapshot.Notes, snapshot.Inventory.CollectedAt, cancellationToken);

    public Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken)
        => IndexAsync(snapshot.Server, InventoryPlatform.Linux, LinuxSummaryBuilder.Build(snapshot), snapshot.Notes, snapshot.CollectedAt, cancellationToken);

    public Task RemoveAsync(string server, string? platform, CancellationToken cancellationToken)
        => vectorIndex.DeleteAsync(server, platform, cancellationToken);

    private async Task IndexAsync(
        string server, string? platform, string summary, IReadOnlyDictionary<string, SectionNote> notes, DateTimeOffset collectedAt, CancellationToken cancellationToken)
    {
        // How old the rows are says nothing about the server, so it stays out of the vector.
        var vectors = await embeddingClient.EmbedAsync([summary], cancellationToken).ConfigureAwait(false);
        await vectorIndex.UpsertAsync(server, platform, vectors[0], SectionNote.DescribeOlder(notes) + summary, collectedAt, cancellationToken)
            .ConfigureAwait(false);
    }
}
