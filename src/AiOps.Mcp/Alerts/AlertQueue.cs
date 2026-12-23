using System.Threading.Channels;
using AiOps.Contracts;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Alerts;

/// <summary>
/// Bounded in-memory alert queue between the webhook endpoints and the forwarder.
/// On overflow the oldest alert is dropped (and logged) — losing an old alert beats
/// blocking the sender, and nothing is ever persisted centrally by design.
/// Zabbix and Grafana send an alert again while it lasts, so the queue remembers theirs.
/// </summary>
public sealed class AlertQueue
{
    internal const int MaxRemembered = 10_000;

    private readonly Channel<MonitoringAlert> _channel;
    private readonly Lock _gate = new();
    // Newest last; a repeat moves its alert to the end, so what falls out is what no source mentions any more.
    private readonly OrderedDictionary<string, bool> _remembered = new(StringComparer.Ordinal);
    private long _dropped;

    public AlertQueue(IOptions<AlertsOptions> options, ILogger<AlertQueue> logger)
    {
        _channel = Channel.CreateBounded<MonitoringAlert>(
            new BoundedChannelOptions(Math.Max(1, options.Value.QueueCapacity))
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            dropped =>
            {
                Interlocked.Increment(ref _dropped);
                Forget(dropped);
                logger.LogWarning("Alert queue full; dropped oldest alert {AlertId} ({Name})", dropped.AlertId, dropped.Name);
            });
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>False when the same alert was accepted before. A SCOM alert is never held back.</summary>
    public bool Enqueue(MonitoringAlert alert)
    {
        if (alert.Source is not null && !Remember(Key(alert)))
            return false;

        // DropOldest guarantees TryWrite succeeds unless the channel is completed (never is).
        _channel.Writer.TryWrite(alert);
        return true;
    }

    /// <summary>For an alert that did not reach the orchestrator: when the source repeats it, it gets a second chance.</summary>
    public void Forget(MonitoringAlert alert)
    {
        lock (_gate)
            _remembered.Remove(Key(alert));
    }

    public IAsyncEnumerable<MonitoringAlert> ReadAllAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAllAsync(cancellationToken);

    private static string Key(MonitoringAlert alert) => $"{alert.Source}/{alert.AlertId}";

    private bool Remember(string key)
    {
        lock (_gate)
        {
            var isNew = !_remembered.Remove(key);
            _remembered.Add(key, true);
            if (_remembered.Count > MaxRemembered)
                _remembered.RemoveAt(0);
            return isNew;
        }
    }
}
