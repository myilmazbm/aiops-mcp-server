using System.Globalization;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Alerts;

/// <summary>
/// POST /webhooks/zabbix, called by the media type in deploy/zabbix/media_aiops.yaml, whose
/// parameters are the fields read here. Only new problems are forwarded: the orchestrator starts a
/// diagnosis per alert, and a recovery or an acknowledgement is no reason for one.
/// </summary>
public static class ZabbixWebhookHandler
{
    private const string Expected =
        "Expected the fields of deploy/zabbix/media_aiops.yaml for a trigger event: event_source 0, a numeric event_id, " +
        "event_name, event_value 0 or 1. The Test dialog of Zabbix sends macros unresolved: enter values there.";

    public static Task<IResult> HandleAsync(
        HttpContext context,
        AlertQueue queue,
        IOptions<AlertsOptions> optionsAccessor,
        ILoggerFactory loggerFactory)
        => AlertWebhook.HandleAsync(context, optionsAccessor.Value, loggerFactory, "Zabbix", (payload, logger, sender) =>
        {
            if (Read(payload) is not { } alert)
                return (null, Expected);

            var ignored = payload.Text("event_value") == "0" ? "recovery"
                : payload.Text("event_update_status") == "1" ? "update"
                : queue.Enqueue(alert) ? null
                : "already accepted"; // a retry after a timeout, a further escalation step or a second recipient
            if (ignored is null)
            {
                AlertWebhook.LogAccepted(logger, "Zabbix", alert, sender);
                return (Results.Accepted(value: new { alertId = alert.AlertId }), null);
            }

            logger.LogInformation("Zabbix event {AlertId} from {RemoteIp} not forwarded: {Reason}", alert.AlertId, sender, ignored);
            return (Results.Ok(new { alertId = alert.AlertId, ignored }), null);
        });

    /// <summary>Null when this is not a trigger event with its macros resolved.</summary>
    private static MonitoringAlert? Read(JsonElement payload)
    {
        var eventId = payload.Text("event_id");
        var name = Field("event_name", ScomAlertNormalizer.MaxNameLength);
        if (payload.Text("event_source") != "0"
            || !ulong.TryParse(eventId, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || name is null
            || payload.Text("event_value") is not ("0" or "1"))
            return null;

        return new MonitoringAlert
        {
            Source = "zabbix",
            AlertId = eventId,
            Name = name,
            Description = Field("trigger_description", ScomAlertNormalizer.MaxDescriptionLength),
            // The split the official PagerDuty media type of Zabbix makes.
            Severity = payload.Text("event_nseverity") switch
            {
                "0" or "1" => "Information",
                "2" or "3" => "Warning",
                "4" or "5" => "Error",
                _ => null,
            },
            Priority = payload.Severity("event_nseverity"),
            Server = Field("host", ScomAlertNormalizer.MaxServerLength),
            // Before Zabbix 7.2 the macro stays unresolved. {EVENT.DATE} and {EVENT.TIME} are no way
            // out: they are in the time zone of the recipient, and a wrong time is worse than none.
            TimeRaised = payload.Time("event_timestamp"),
            ReceivedAt = DateTimeOffset.UtcNow,
        };

        string? Field(string property, int maxLength)
            => ScomAlertNormalizer.Clean(payload.Text(property, int.MaxValue), maxLength);
    }
}
