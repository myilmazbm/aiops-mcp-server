using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Inventory;

/// <summary>The Linux part of the nightly run: one request per server, one stored row, one vector.</summary>
public sealed class LinuxInventorySweep(
    ILinuxExecutor executor,
    ILinuxInventoryRepository repository,
    Search.IInventoryIndexer indexer,
    IOptions<LinuxOptions> options,
    ILogger<LinuxInventorySweep> logger)
{
    /// <summary>
    /// What is worth most comes first: the role has 25 seconds and 2 MB for the whole answer,
    /// and what does not fit is missing at the end.
    /// </summary>
    private static readonly LinuxRequest Request = new("inventory", ("sections", "os,software,ports,services,timers,disks,network"));

    private enum Outcome { Complete, Incomplete, Unreachable, Failed }

    private readonly LinuxOptions _options = options.Value;

    public bool Configured => _options.Configured;

    public async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        if (_options.Problem() is { } problem)
        {
            logger.LogError("Linux inventory sweep skipped: {Problem}", problem);
            return;
        }

        var servers = _options.Servers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        logger.LogInformation("Linux inventory sweep starting for {ServerCount} servers", servers.Count);

        var outcomes = await FanOut.RunAsync(
            servers, _options.MaxConcurrency, server => SweepAsync(server, cancellationToken), cancellationToken).ConfigureAwait(false);
        var removed = await RemoveAllExceptAsync(servers, cancellationToken).ConfigureAwait(false);

        int Count(Outcome outcome) => outcomes.Count(o => o == outcome);
        logger.LogInformation(
            "Linux inventory sweep finished: {Stored} stored ({Incomplete} incomplete), {Skipped} unreachable, {Failed} failed, {Removed} removed",
            Count(Outcome.Complete) + Count(Outcome.Incomplete), Count(Outcome.Incomplete), Count(Outcome.Unreachable), Count(Outcome.Failed), removed);
    }

    /// <summary>One server's failure must not abort the rest of the sweep.</summary>
    private async Task<Outcome> SweepAsync(string server, CancellationToken cancellationToken)
    {
        try
        {
            var call = await executor.InvokeAsync(server, Request, cancellationToken).ConfigureAwait(false);
            if (call.Status == ServerCallStatus.Unreachable)
            {
                logger.LogWarning("Linux sweep skipped unreachable server {Server}: {Error}", server, call.Error);
                return Outcome.Unreachable;
            }

            if (call.Answer is not { } answer)
            {
                logger.LogError("Linux sweep failed for server {Server}: {Error}", server, call.Error);
                return Outcome.Failed;
            }

            var snapshot = LinuxSnapshot.From(
                LinuxInventoryParser.Parse(server, answer, LinuxInventoryParser.Sections, LinuxSnapshot.MaxRows), DateTimeOffset.UtcNow);
            var problems = string.Join("; ", snapshot.Notes.Select(n => $"{n.Key}: {n.Value.Problem}"));
            if (snapshot.Sections.Count == 0)
            {
                logger.LogError("Linux sweep failed for server {Server}, no section could be read: {Problems}", server, problems);
                return Outcome.Failed;
            }

            if (snapshot.Notes.Count > 0)
            {
                logger.LogWarning("Inventory of {Server} is incomplete: {Problems}", server, problems);
                snapshot = snapshot.MergedWith(await repository.FindAsync(server, cancellationToken).ConfigureAwait(false));
            }

            await repository.UpsertAsync(snapshot, cancellationToken).ConfigureAwait(false);
            await IndexAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return snapshot.Notes.Count > 0 ? Outcome.Incomplete : Outcome.Complete;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Linux sweep failed for server {Server}", server);
            return Outcome.Failed;
        }
    }

    /// <summary>Best-effort, as for Windows: the row is saved already.</summary>
    private async Task IndexAsync(LinuxSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            await indexer.IndexAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Semantic indexing failed for {Server}", snapshot.Server);
        }
    }

    /// <summary>Forgets servers that are no longer configured. An unreachable one still is.</summary>
    private async Task<int> RemoveAllExceptAsync(IReadOnlyList<string> configured, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> stored;
        try
        {
            stored = await repository.ListServersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Linux servers that are no longer configured could not be removed from the inventory");
            return 0;
        }

        var removed = 0;
        foreach (var server in stored.Except(configured, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // The vector first: while the row exists, the next run tries again.
                await indexer.RemoveLinuxAsync(server, cancellationToken).ConfigureAwait(false);
                await repository.DeleteAsync(server, cancellationToken).ConfigureAwait(false);
                removed++;
                logger.LogInformation("Removed {Server} from the inventory: it is no longer in Linux:Servers", server);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Server {Server} could not be removed from the inventory", server);
            }
        }

        return removed;
    }
}
