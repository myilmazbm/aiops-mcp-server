using System.Runtime.CompilerServices;

namespace AiOps.Mcp.Inventory.Search;

/// <summary>The sections of one stored snapshot that can be searched literally, as stored JSON.</summary>
/// <param name="Notes">Always null for Windows, whose sweep keeps none.</param>
public sealed record StoredServer(
    string Platform, string Server, DateTimeOffset CollectedAt, string? Services, string? Software, string? Ports, string? Notes);

public interface IStoredInventory
{
    bool Configured { get; }

    /// <summary>All stored servers, also those that are no longer configured.</summary>
    IAsyncEnumerable<StoredServer> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Streams the snapshots of the whole fleet. The comparison runs here and not in SQL: the JSON
/// writes "+" as an escape sequence, so that LIKE would never find libstdc++, and versions need
/// rules that LIKE does not have.
/// </summary>
public sealed class SqlStoredInventory(InventoryDatabase database) : IStoredInventory
{
    private const string Sql =
        """
        SELECT 'linux', ServerName, CollectedAtUtc, Services, Software, Ports, Notes FROM dbo.LinuxInventory;
        SELECT 'windows', ServerName, CollectedAtUtc, Services, Software, Ports, NULL FROM dbo.ServerInventory;
        """;

    public bool Configured => database.Configured;

    public async IAsyncEnumerable<StoredServer> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = Sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        do
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                yield return new StoredServer(reader.GetString(0), reader.GetString(1), reader.GetUtc(2), Text(3), Text(4), Text(5), Text(6));
        }
        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}
