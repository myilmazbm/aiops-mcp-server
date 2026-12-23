using AiOps.Contracts;
using AiOps.Mcp.Alerts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Tests;

public class AlertQueueTests
{
    private static AlertQueue Queue(int capacity = 1000)
        => new(Options.Create(new AlertsOptions { QueueCapacity = capacity }), NullLogger<AlertQueue>.Instance);

    private static MonitoringAlert Alert(string? source, string id)
        => new() { Source = source, AlertId = id, Name = "Disk full", ReceivedAt = DateTimeOffset.UtcNow };

    [Fact]
    public async Task A_repeated_alert_is_queued_once()
    {
        var queue = Queue();

        Assert.True(queue.Enqueue(Alert("zabbix", "1")));
        Assert.False(queue.Enqueue(Alert("zabbix", "1")));

        Assert.Single(await WebhookTestClient.DrainAsync(queue));
    }

    [Fact]
    public async Task Repeated_scom_alerts_are_all_queued()
    {
        var queue = Queue();

        Assert.True(queue.Enqueue(Alert(null, "1")));
        Assert.True(queue.Enqueue(Alert(null, "1")));

        Assert.Equal(2, (await WebhookTestClient.DrainAsync(queue)).Count);
    }

    [Fact]
    public void The_same_id_of_another_source_is_another_alert()
    {
        var queue = Queue();

        Assert.True(queue.Enqueue(Alert("zabbix", "1")));
        Assert.True(queue.Enqueue(Alert("grafana", "1")));
    }

    [Fact]
    public void An_alert_dropped_from_a_full_queue_gets_a_second_chance()
    {
        var queue = Queue(capacity: 1);
        queue.Enqueue(Alert("grafana", "dropped"));
        queue.Enqueue(Alert("grafana", "kept"));

        Assert.False(queue.Enqueue(Alert("grafana", "kept")));
        Assert.True(queue.Enqueue(Alert("grafana", "dropped")));
    }

    [Fact]
    public void The_log_tells_whose_alert_a_full_queue_dropped()
    {
        var log = new LogCapture();
        var queue = new AlertQueue(Options.Create(new AlertsOptions { QueueCapacity = 1 }), log.CreateLogger<AlertQueue>());

        queue.Enqueue(Alert(null, "a"));
        queue.Enqueue(Alert("zabbix", "b"));
        queue.Enqueue(Alert("zabbix", "c"));

        Assert.Collection(log.Lines, l => Assert.EndsWith("a (Disk full) from scom", l), l => Assert.EndsWith("b (Disk full) from zabbix", l));
    }

    [Fact]
    public void What_no_source_mentions_any_more_is_forgotten_first()
    {
        var queue = Queue(capacity: 2 * AlertQueue.MaxRemembered); // an overflow would forget alerts as well
        queue.Enqueue(Alert("grafana", "still firing"));
        queue.Enqueue(Alert("grafana", "old"));
        for (var i = 0; i < AlertQueue.MaxRemembered - 2; i++)
            queue.Enqueue(Alert("grafana", $"{i}"));

        Assert.False(queue.Enqueue(Alert("grafana", "still firing")));
        queue.Enqueue(Alert("grafana", "one too many"));

        Assert.False(queue.Enqueue(Alert("grafana", "still firing")));
        Assert.True(queue.Enqueue(Alert("grafana", "old")));
    }
}
