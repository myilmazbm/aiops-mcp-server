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
    private readonly int _capacity;
    private readonly Lock _gate = new();
    // Newest last; a repeat moves its alert to the end, so what falls out is what no source mentions any more.
    // A linked list, because one hostile request can hold thousands of repeats.
    private readonly LinkedList<Key> _remembered = [];
    private readonly Dictionary<Key, LinkedListNode<Key>> _nodes = [];
    private long _dropped;

    public AlertQueue(IOptions<AlertsOptions> options, ILogger<AlertQueue> logger)
    {
        _capacity = Math.Max(1, options.Value.QueueCapacity);
        _channel = Channel.CreateBounded<MonitoringAlert>(
            new BoundedChannelOptions(_capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            dropped =>
            {
                Interlocked.Increment(ref _dropped);
                Forget(dropped);
                logger.LogWarning("Alert queue full; dropped oldest alert {AlertId} ({Name}) from {Source}",
                    dropped.AlertId, dropped.Name, dropped.Source ?? "scom");
            });
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public int WaitingCount => _channel.Reader.Count;

    /// <summary>
    /// From here on Grafana has to wait: its alerts come back with the reminder, while those of SCOM
    /// and Zabbix that a burst pushes out are lost.
    /// </summary>
    public bool IsHalfFull => WaitingCount >= (_capacity + 1) / 2;

    /// <summary>False when the same alert was accepted before. A SCOM alert is never held back.</summary>
    public bool Enqueue(MonitoringAlert alert)
    {
        if (alert.Source is not null && !Remember(new Key(alert)))
            return false;

        // DropOldest guarantees TryWrite succeeds unless the channel is completed (never is).
        _channel.Writer.TryWrite(alert);
        return true;
    }

    public bool IsRemembered(MonitoringAlert alert)
    {
        lock (_gate)
            return _nodes.ContainsKey(new Key(alert));
    }

    /// <summary>For an alert that did not reach the orchestrator: when the source repeats it, it gets a second chance.</summary>
    public void Forget(MonitoringAlert alert)
    {
        lock (_gate)
        {
            if (_nodes.Remove(new Key(alert), out var node))
                _remembered.Remove(node);
        }
    }

    public IAsyncEnumerable<MonitoringAlert> ReadAllAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAllAsync(cancellationToken);

    private bool Remember(Key key)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(key, out var node))
            {
                _remembered.Remove(node);
                _remembered.AddLast(node);
                return false;
            }

            _nodes.Add(key, _remembered.AddLast(key));
            if (_nodes.Count > MaxRemembered)
            {
                _nodes.Remove(_remembered.First!.Value);
                _remembered.RemoveFirst();
            }

            return true;
        }
    }

    /// <summary>
    /// Not the id alone: Zabbix numbers its events, and a forged alert with one of the next numbers
    /// would hold back the real problem that gets it.
    /// </summary>
    private readonly record struct Key(string? Source, string AlertId, string Name, string? Server)
    {
        public Key(MonitoringAlert alert)
            : this(alert.Source, alert.AlertId, alert.Name, alert.Server)
        {
        }
    }
}
