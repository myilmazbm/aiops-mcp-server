using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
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

    /// <summary>
    /// Searches these servers only. Points of others are left from an earlier configuration and must
    /// not count toward the limit; without a server of their platform no sweep ever removes them.
    /// </summary>
    /// <returns>Null while there is no collection: the sweep creates it.</returns>
    Task<IReadOnlyList<VectorHit>?> SearchAsync(
        float[] vector, int limit, IReadOnlyCollection<string> windowsServers, IReadOnlyCollection<string> linuxServers, CancellationToken cancellationToken);
}

/// <summary>
/// Qdrant-backed index of inventory summary embeddings: one point per server, upserted
/// by deterministic id (no history, mirrors the SQL snapshot semantics).
/// </summary>
public sealed class QdrantVectorIndex : IVectorIndex
{
    /// <summary>
    /// The client has no limit of its own. Without one, a Qdrant that accepts connections but
    /// never answers would hold the nightly sweep forever, and no later night would start.
    /// </summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private readonly InventoryOptions _options;
    private readonly ILogger<QdrantVectorIndex> _logger;
    private readonly Lazy<QdrantClient> _client;
    private readonly SetupGate _collection = new(
        "Qdrant failed recently and is in cooldown; not asked again for every server.", TimeProvider.System);

    public QdrantVectorIndex(IOptions<InventoryOptions> options, ILogger<QdrantVectorIndex> logger)
        : this(options, logger, CallTimeout)
    {
    }

    internal QdrantVectorIndex(IOptions<InventoryOptions> options, ILogger<QdrantVectorIndex> logger, TimeSpan callTimeout)
    {
        _options = options.Value;
        _logger = logger;
        _client = new(() =>
        {
            var uri = new Uri(_options.QdrantEndpoint!, UriKind.Absolute);
            return new QdrantClient(uri.Host, uri.Port, https: uri.Scheme == "https", grpcTimeout: callTimeout);
        });
    }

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

        try
        {
            await UpsertAsync().ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            // The collection was removed since the check, for example with the storage of Qdrant.
            _collection.Reset();
            await UpsertAsync().ConfigureAwait(false);
        }

        async Task UpsertAsync()
        {
            await _collection.EnsureAsync(ct => CreateCollectionAsync(vector.Length, ct), cancellationToken).ConfigureAwait(false);
            await _client.Value.UpsertAsync(_options.QdrantCollection, [point], cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(string server, string? platform, CancellationToken cancellationToken)
    {
        if (await _client.Value.CollectionExistsAsync(_options.QdrantCollection, cancellationToken).ConfigureAwait(false))
        {
            await _client.Value.DeleteAsync(_options.QdrantCollection, PointId(server, platform), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<VectorHit>?> SearchAsync(
        float[] vector, int limit, IReadOnlyCollection<string> windowsServers, IReadOnlyCollection<string> linuxServers, CancellationToken cancellationToken)
    {
        // A list from a settings file can have a null.
        List<Guid> ids =
        [
            .. windowsServers.OfType<string>().Select(s => PointId(s)),
            .. linuxServers.OfType<string>().Select(s => PointId(s, InventoryPlatform.Linux)),
        ];
        if (ids.Count == 0)
            return [];
        var filter = new Filter { Must = { Conditions.HasId(ids) } };
        IReadOnlyList<ScoredPoint> hits;
        try
        {
            hits = await _client.Value.SearchAsync(
                _options.QdrantCollection, vector, filter, limit: (ulong)limit, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            return null;
        }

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

    private async Task CreateCollectionAsync(int vectorSize, CancellationToken cancellationToken)
    {
        if (await _client.Value.CollectionExistsAsync(_options.QdrantCollection, cancellationToken).ConfigureAwait(false))
            return;

        try
        {
            await _client.Value.CreateCollectionAsync(
                _options.QdrantCollection,
                new VectorParams { Size = (ulong)vectorSize, Distance = Distance.Cosine },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.AlreadyExists or StatusCode.InvalidArgument)
        {
            // Another MCP host may have been faster. The answer to that depends on the version of
            // Qdrant, so ask again.
            if (!await _client.Value.CollectionExistsAsync(_options.QdrantCollection, cancellationToken).ConfigureAwait(false))
                throw;
            return;
        }

        _logger.LogInformation(
            "Created Qdrant collection {Collection} (dim {Dim}, cosine)", _options.QdrantCollection, vectorSize);
    }
}
