using AiOps.Mcp.Inventory.Search;

namespace AiOps.Mcp.Inventory;

/// <summary>The servers of one table of the inventory.</summary>
public interface IServerRows
{
    /// <summary>The servers whose last run is older than that.</summary>
    Task<IReadOnlyList<string>> ListServersAsync(DateTimeOffset before, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the row if the last run is still older than that, together with what else is stored
    /// of the server: when that fails, the row stays and the next run tries again.
    /// </summary>
    /// <returns>False when another MCP host has reached the server in the meantime.</returns>
    Task<bool> DeleteAsync(string server, DateTimeOffset before, Func<CancellationToken, Task> deleteTheRest, CancellationToken cancellationToken);
}

/// <summary>Forgets servers that are no longer configured. An unreachable one still is.</summary>
internal static class RetiredServers
{
    /// <summary>
    /// Not at once: a mistake in the list can be corrected without a loss, and another MCP host
    /// that uses the same database for servers of its own refreshes them every night. The search
    /// leaves out what is not configured in any case.
    /// </summary>
    internal static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    /// <param name="platform">As in the vector index: null for Windows.</param>
    /// <param name="setting">Where the servers are configured, for the log.</param>
    /// <returns>How many were removed.</returns>
    public static async Task<int> RemoveAsync(
        IServerRows rows, IInventoryIndexer indexer, string? platform, IEnumerable<string> configured, string setting,
        ILogger logger, CancellationToken cancellationToken)
    {
        var before = DateTimeOffset.UtcNow - KeepFor;
        IReadOnlyList<string> stored;
        try
        {
            stored = await rows.ListServersAsync(before, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Servers that are no longer in {Setting} could not be removed from the inventory", setting);
            return 0;
        }

        var removed = 0;
        foreach (var server in stored.Except(configured, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!await rows.DeleteAsync(server, before, ct => indexer.RemoveAsync(server, platform, ct), cancellationToken).ConfigureAwait(false))
                    continue;
                removed++;
                logger.LogInformation("Removed {Server} from the inventory: it is no longer in {Setting}", server, setting);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Server {Server} could not be removed from the inventory", server);
            }
        }

        return removed;
    }
}
