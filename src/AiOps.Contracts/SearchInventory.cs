namespace AiOps.Contracts;

public sealed record SearchInventoryResult
{
    public required IReadOnlyList<InventorySearchHit> Results { get; init; }

    /// <summary>
    /// All servers that contain the words literally, also those beyond the list. Null when no
    /// literal search took place.
    /// </summary>
    public int? ServersWithMatches { get; init; }

    /// <summary>What the answer does not cover, e.g. servers without a snapshot. Null when there is nothing to say.</summary>
    public IReadOnlyList<string>? Notes { get; init; }
}

public sealed record InventorySearchHit
{
    public required string Server { get; init; }

    /// <summary>windows | linux; null when no Linux servers are configured.</summary>
    public string? Platform { get; init; }

    /// <summary>Cosine similarity score from the vector index (higher is closer); null for a literal hit.</summary>
    public required float? Score { get; init; }

    /// <summary>
    /// Stored packages, services and ports that contain the words of the query. Null when the
    /// server is only similar to it.
    /// </summary>
    public IReadOnlyList<string>? Matches { get; init; }

    /// <summary>Truncated inventory summary of the matching server.</summary>
    public string? Summary { get; init; }

    public DateTimeOffset? CollectedAt { get; init; }
}
