using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace AiOps.Mcp.Inventory.Search;

/// <summary>Values of "platform" in the vector index and in the results of search_inventory.</summary>
internal static class InventoryPlatform
{
    public const string Windows = "windows";
    public const string Linux = "linux";
}

/// <param name="Platform">Null for a Windows server; its points are older than the field.</param>
public sealed record VectorHit(string Server, float Score, string? Summary, DateTimeOffset? CollectedAt, string? Platform = null);

public interface IVectorIndex
{
    /// <param name="platform">Null for a Windows server.</param>
    Task UpsertAsync(string server, string? platform, float[] vector, string summary, DateTimeOffset collectedAt, CancellationToken cancellationToken);
    Task DeleteAsync(string server, string? platform, CancellationToken cancellationToken);

    /// <param name="includeLinux">
    /// False when no Linux servers are configured. Points left from a time when there were some
    /// must not count toward the limit, because no sweep removes them any more.
    /// </param>
    Task<IReadOnlyList<VectorHit>> SearchAsync(float[] vector, int limit, bool includeLinux, CancellationToken cancellationToken);
}

/// <summary>
/// Qdrant-backed index of inventory summary embeddings: one point per server, upserted
/// by deterministic id (no history, mirrors the SQL snapshot semantics).
/// </summary>
public sealed class QdrantVectorIndex(IOptions<InventoryOptions> options, ILogger<QdrantVectorIndex> logger) : IVectorIndex
{
    private readonly InventoryOptions _options = options.Value;
    private readonly Lazy<QdrantClient> _client = new(() =>
    {
        var uri = new Uri(options.Value.QdrantEndpoint!, UriKind.Absolute);
        return new QdrantClient(uri.Host, uri.Port, https: uri.Scheme == "https");
    });

    private readonly SemaphoreSlim _collectionGate = new(1, 1);
    private volatile bool _collectionEnsured;

    /// <summary>
    /// Deterministic point id from the server name. Uppercased invariantly first, so
    /// casing (including Turkish ı → I) never produces a second point for one server. A Linux
    /// and a Windows server of one name are two: no host name contains the slash.
    /// </summary>
    internal static Guid PointId(string server, string? platform = null)
    {
        var name = server.ToUpperInvariant();
        return new(MD5.HashData(Encoding.UTF8.GetBytes(platform is null ? name : $"{platform}/{name}")));
    }

    public async Task UpsertAsync(
        string server, string? platform, float[] vector, string summary, DateTimeOffset collectedAt, CancellationToken cancellationToken)
    {
        await EnsureCollectionAsync(vector.Length, cancellationToken).ConfigureAwait(false);

        var point = new PointStruct
        {
            Id = PointId(server, platform),
            Vectors = vector,
        };
        point.Payload["server"] = server;
        point.Payload["summary"] = summary;
        point.Payload["collectedAt"] = collectedAt.UtcDateTime.ToString("O");
        if (platform is not null)
            point.Payload["platform"] = platform;

        await _client.Value.UpsertAsync(_options.QdrantCollection, [point], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteAsync(string server, string? platform, CancellationToken cancellationToken)
    {
        if (await _client.Value.CollectionExistsAsync(_options.QdrantCollection, cancellationToken).ConfigureAwait(false))
        {
            await _client.Value.DeleteAsync(_options.QdrantCollection, PointId(server, platform), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(float[] vector, int limit, bool includeLinux, CancellationToken cancellationToken)
    {
        // Only the points of Linux servers have the field.
        var filter = includeLinux ? null : new Filter { Must = { Conditions.IsEmpty("platform") } };
        var hits = await _client.Value.SearchAsync(
            _options.QdrantCollection, vector, filter, limit: (ulong)limit, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return hits.Select(hit =>
        {
            var payload = hit.Payload;
            return new VectorHit(
                Server: payload.TryGetValue("server", out var s) ? s.StringValue : hit.Id.Uuid,
                Score: hit.Score,
                Summary: payload.TryGetValue("summary", out var sum) ? sum.StringValue : null,
                CollectedAt: payload.TryGetValue("collectedAt", out var c)
                    && DateTimeOffset.TryParse(c.StringValue, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dto)
                    ? dto
                    : null,
                Platform: payload.TryGetValue("platform", out var p) ? p.StringValue : null);
        }).ToList();
    }

    private async Task EnsureCollectionAsync(int vectorSize, CancellationToken cancellationToken)
    {
        if (_collectionEnsured)
            return;

        await _collectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_collectionEnsured)
                return;

            if (!await _client.Value.CollectionExistsAsync(_options.QdrantCollection, cancellationToken).ConfigureAwait(false))
            {
                await _client.Value.CreateCollectionAsync(
                    _options.QdrantCollection,
                    new VectorParams { Size = (ulong)vectorSize, Distance = Distance.Cosine },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                logger.LogInformation(
                    "Created Qdrant collection {Collection} (dim {Dim}, cosine)", _options.QdrantCollection, vectorSize);
            }

            _collectionEnsured = true;
        }
        finally
        {
            _collectionGate.Release();
        }
    }
}
