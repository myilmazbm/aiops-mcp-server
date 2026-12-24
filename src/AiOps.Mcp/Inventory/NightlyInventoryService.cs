using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Inventory;

/// <summary>
/// The one proactive part of the system: a nightly sweep that refreshes every server's
/// inventory snapshot. Everything else is strictly reactive.
/// </summary>
public sealed class NightlyInventoryService(
    InventoryCollector collector,
    IServiceProvider serviceProvider,
    Search.IInventoryIndexer indexer,
    LinuxInventorySweep linuxSweep,
    IOptions<InventoryOptions> inventoryOptions,
    IOptions<RemotingOptions> remotingOptions,
    ILogger<NightlyInventoryService> logger) : BackgroundService
{
    /// <summary>
    /// Everything a sweep waits for has a limit of its own. This is for the case that one of them
    /// does not hold: a single endless wait would otherwise be the end of all later nights.
    /// </summary>
    private static readonly TimeSpan NightLimit = TimeSpan.FromHours(20);

    private readonly InventoryOptions _options = inventoryOptions.Value;

    internal bool Enabled
        => !string.IsNullOrEmpty(_options.SqlConnectionString) && (_options.Servers.Length > 0 || linuxSweep.Configured);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            logger.LogWarning("Nightly inventory sweep disabled: no SQL connection string or no servers configured");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = DelayUntilNextRun(DateTimeOffset.Now, _options.NightlyHourLocal);
            logger.LogInformation("Next inventory sweep in {Delay}", delay);

            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await RunNightAsync(NightLimit, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Any failure — a bad sweep, a scheduling edge case — must not kill the host
                // (BackgroundService default is StopHost); the loop simply tries again.
                logger.LogError(ex, "Nightly inventory loop iteration failed");
            }
        }
    }

    /// <summary>Next occurrence of the given local hour, strictly in the future.</summary>
    internal static DateTimeOffset NextRun(DateTimeOffset now, int hourLocal)
    {
        hourLocal = Math.Clamp(hourLocal, 0, 23);
        var todayRun = new DateTimeOffset(now.Year, now.Month, now.Day, hourLocal, 0, 0, now.Offset);
        return todayRun > now ? todayRun : todayRun.AddDays(1);
    }

    /// <summary>
    /// Non-negative delay from <paramref name="now"/> to the next run. Sampling the clock
    /// once (rather than reading DateTimeOffset.Now twice around NextRun) and clamping to
    /// zero prevents a negative Task.Delay argument at the hour boundary — which would throw
    /// ArgumentOutOfRangeException past the OCE-only catch and fault the whole host.
    /// </summary>
    internal static TimeSpan DelayUntilNextRun(DateTimeOffset now, int hourLocal)
    {
        var delay = NextRun(now, hourLocal) - now;
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    /// <summary>One run, which is left behind when it does not end.</summary>
    internal async Task RunNightAsync(TimeSpan limit, CancellationToken stoppingToken)
    {
        using var night = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        night.CancelAfter(limit);
        try
        {
            await RunConfiguredAsync(night.Token).WaitAsync(night.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError("The inventory sweep did not end within {Limit} and was given up; the next night starts as planned", limit);
        }
    }

    /// <summary>The Windows and the Linux part, whichever is configured. Neither can stop the other.</summary>
    internal Task RunConfiguredAsync(CancellationToken cancellationToken)
    {
        return Task.WhenAll(
            _options.Servers.Length > 0 ? GuardedAsync("Windows", SweepOnceAsync) : Task.CompletedTask,
            linuxSweep.Configured ? GuardedAsync("Linux", linuxSweep.SweepOnceAsync) : Task.CompletedTask);

        async Task GuardedAsync(string part, Func<CancellationToken, Task> sweep)
        {
            try
            {
                await sweep(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The {Part} part of the nightly inventory sweep failed", part);
            }
        }
    }

    /// <summary>The Windows part.</summary>
    public async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        // Resolved lazily so the repository (and its SQL connection) is only touched when a sweep runs.
        var repository = serviceProvider.GetRequiredService<IInventoryRepository>();

        logger.LogInformation("Inventory sweep starting for {ServerCount} servers", _options.Servers.Length);
        var stored = 0;
        var incomplete = 0;
        var skipped = 0;
        var failed = 0;

        await FanOut.RunAsync<object?>(
            _options.Servers,
            remotingOptions.Value.MaxConcurrency,
            async server =>
            {
                // One server's failure (collection or SQL) must not abort the rest of the sweep.
                try
                {
                    var result = await collector.CollectAsync(server, InventoryCollector.AllSections, cancellationToken)
                        .ConfigureAwait(false);

                    // Never overwrite a good snapshot with an empty one.
                    var snapshot = WindowsSnapshot.From(result);
                    var problems = SectionNote.Describe(snapshot.Notes);
                    if (snapshot.Empty && result.Outcomes[^1] is { Unreachable: true } last)
                    {
                        Interlocked.Increment(ref skipped);
                        logger.LogWarning("Inventory sweep skipped unreachable server {Server}: {Error}", server, last.Error);
                        return null;
                    }

                    if (snapshot.Empty)
                    {
                        Interlocked.Increment(ref failed);
                        logger.LogError("Inventory sweep failed for server {Server}, no section could be read: {Problems}", server, problems);
                        return null;
                    }

                    if (snapshot.Notes.Count > 0)
                    {
                        logger.LogWarning("Inventory of {Server} is incomplete: {Problems}", server, problems);
                        snapshot = snapshot.MergedWith(await repository.FindAsync(server, cancellationToken).ConfigureAwait(false));
                    }

                    await repository.UpsertAsync(snapshot, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref stored);
                    if (snapshot.Notes.Count > 0)
                        Interlocked.Increment(ref incomplete);

                    // Semantic indexing is best-effort: an embedding/Qdrant outage must not
                    // count the server as failed — the SQL snapshot above is already saved.
                    try
                    {
                        await indexer.IndexAsync(snapshot, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Semantic indexing failed for {Server}", server);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    logger.LogError(ex, "Inventory sweep failed for server {Server}", server);
                }

                return null;
            },
            cancellationToken).ConfigureAwait(false);

        // When not one server could be read, the list itself may be wrong: "a,b" as one name.
        var removed = stored == 0 ? 0 : await RetiredServers.RemoveAsync(
            repository, indexer, platform: null, _options.Servers, "Inventory:Servers", logger, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Inventory sweep finished: {Stored} stored ({Incomplete} incomplete), {Skipped} unreachable, {Failed} failed, {Removed} removed",
            stored, incomplete, skipped, failed, removed);
    }
}
