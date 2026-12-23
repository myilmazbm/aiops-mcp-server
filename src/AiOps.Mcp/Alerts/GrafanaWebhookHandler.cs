using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Contracts;
using AiOps.Mcp.Tools.Grafana;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Alerts;

/// <summary>
/// POST /webhooks/grafana, the target of a webhook contact point with its default payload. Grafana
/// sends all alerts of a group again whenever one of them changes, and as a reminder; the queue
/// lets each occurrence through once.
/// </summary>
public static partial class GrafanaWebhookHandler
{
    /// <summary>A group can hold the whole fleet, and the orchestrator starts a diagnosis for each alert.</summary>
    public const int MaxAlertsPerNotification = 50;

    private const int MaxFingerprintLength = 64;
    private const string Expected =
        "Not the default payload of a Grafana contact point (alerts[] with status, labels.alertname, fingerprint, startsAt). " +
        "Leave 'Custom payload' empty.";

    /// <summary>Labels that usually name the server, the most specific first. "instance" is what Prometheus scraped.</summary>
    private static readonly string[] ServerLabels = ["host", "hostname", "server", "computer", "nodename", "instance"];

    public static Task<IResult> HandleAsync(
        HttpContext context,
        AlertQueue queue,
        IOptions<AlertsOptions> optionsAccessor,
        ILoggerFactory loggerFactory)
        => AlertWebhook.HandleAsync(context, optionsAccessor.Value, loggerFactory, "Grafana", jsonOnly: true, (payload, logger, sender) =>
        {
            // Read completely before the first one is queued: a bad payload must not be half accepted.
            if (Read(payload) is not var (firing, resolved))
                return (null, Expected);
            var truncated = payload.Prop("truncatedAlerts") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) ? count : 0;

            int accepted = 0, duplicates = 0, overLimit = 0;
            foreach (var alert in firing)
            {
                if ((accepted == MaxAlertsPerNotification || queue.IsHalfFull) && !queue.IsRemembered(alert))
                {
                    overLimit++; // not remembered, so the next notification of the group brings it again
                }
                else if (queue.Enqueue(alert))
                {
                    accepted++;
                    AlertWebhook.LogAccepted(logger, "Grafana", alert, sender);
                }
                else
                {
                    duplicates++;
                }
            }

            logger.Log(overLimit > 0 || truncated > 0 ? LogLevel.Warning : LogLevel.Information,
                "Grafana notification from {RemoteIp}: {Accepted} accepted, {Duplicates} already accepted, {Resolved} resolved, " +
                "{OverLimit} left for a later one (more than {Max} new, or the queue is half full), {Truncated} left out by Grafana",
                sender, accepted, duplicates, resolved, overLimit, MaxAlertsPerNotification, truncated);

            // Also when nothing was new: after anything but 2xx Grafana sends the whole group again.
            return (Results.Accepted(value: new { accepted, duplicates, resolved, overLimit }), null);
        });

    /// <summary>Null when one alert is not what Grafana sends.</summary>
    private static (List<MonitoringAlert> Firing, int Resolved)? Read(JsonElement payload)
    {
        if (payload.Prop("alerts") is not { ValueKind: JsonValueKind.Array } alerts)
            return null;

        var receivedAt = DateTimeOffset.UtcNow;
        var firing = new List<MonitoringAlert>();
        var resolved = 0;
        foreach (var item in alerts.EnumerateArray())
        {
            var status = item.Str("status");
            if (status == "resolved")
                resolved++;
            else if (status == "firing" && Map(item, receivedAt) is { } alert)
                firing.Add(alert);
            else
                return null;
        }

        return (firing, resolved);
    }

    private static MonitoringAlert? Map(JsonElement item, DateTimeOffset receivedAt)
    {
        var labels = item.Prop("labels") ?? default;
        var annotations = item.Prop("annotations") ?? default;

        // For a query without data or with an error Grafana replaces the name of the rule; "alertname"
        // stays in the labels and tells which of the two it is.
        var name = labels.Str("alertname");
        if (name is "DatasourceNoData" or "DatasourceError" && labels.Str("rulename") is { Length: > 0 } rule)
            name = rule;
        name = ScomAlertNormalizer.Clean(name, ScomAlertNormalizer.MaxNameLength);
        var fingerprint = ScomAlertNormalizer.Clean(item.Str("fingerprint"), MaxFingerprintLength);
        if (name is null || fingerprint is null || GrafanaAlertsTool.ParseTime(item.Str("startsAt")) is not { } startsAt)
            return null;

        var severity = ScomAlertNormalizer.Clean(labels.Str("severity"), ScomAlertNormalizer.MaxPriorityLength);
        return new MonitoringAlert
        {
            Source = "grafana",
            // The fingerprint is that of the labels, the same each time the rule fires.
            AlertId = $"{fingerprint}-{startsAt.ToUnixTimeSeconds()}",
            Name = name,
            Description = ScomAlertNormalizer.Clean(
                string.Join(" - ", new[] { annotations.Str("summary"), annotations.Str("description") }.Where(t => !string.IsNullOrWhiteSpace(t))),
                ScomAlertNormalizer.MaxDescriptionLength),
            Severity = NormalizeSeverity(severity),
            Priority = severity,
            Server = ServerLabels.Select(l => ServerName().Match(labels.Str(l) ?? "")).FirstOrDefault(m => m.Success)?.Groups[1].Value,
            TimeRaised = startsAt,
            ReceivedAt = receivedAt,
            Labels = ReadLabels(item),
            // Grafana removes __dashboardUid__ and __panelId__ before it sends; what is left are the links.
            DashboardUid = DashboardInUrl().Match(item.Str("dashboardURL") ?? "") is { Success: true } dashboard ? dashboard.Groups[1].Value : null,
            PanelId = PanelInUrl().Match(item.Str("panelURL") ?? "") is { Success: true } panel ? panel.Groups[1].Value : null,
        };
    }

    /// <summary>
    /// Values are cleaned. A name with a control character is left out instead: cleaned, it could
    /// become equal to another one.
    /// </summary>
    private static Dictionary<string, string> ReadLabels(JsonElement item)
    {
        var truncated = false;
        return item.Labels("labels", ref truncated)
            .Where(l => !l.Key.Any(char.IsControl))
            .ToDictionary(l => l.Key, l => ScomAlertNormalizer.Clean(l.Value, GrafanaApi.MaxNameLength) ?? "", StringComparer.Ordinal);
    }

    /// <summary>Grafana has no severity of its own; the label is a convention. Unknown words are not guessed at.</summary>
    private static string? NormalizeSeverity(string? label) => label?.ToLowerInvariant() switch
    {
        "critical" or "error" or "high" or "page" => "Error",
        "warning" or "warn" or "medium" => "Warning",
        "info" or "information" or "low" => "Information",
        _ => null,
    };

    /// <summary>
    /// A host name or IPv4 address, without the port of an exporter. Not a URL, and not a name
    /// of the machine itself: for the reader of the alert "localhost" is another server.
    /// </summary>
    [GeneratedRegex(@"\A(?!(?i:localhost)(?::|\z)|127\.)([A-Za-z0-9][A-Za-z0-9._-]{0,252})(?::[0-9]{1,5})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ServerName();

    [GeneratedRegex(@"/d/([A-Za-z0-9_-]{1,200})(?:[/?#]|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex DashboardInUrl();

    [GeneratedRegex(@"[?&]viewPanel=([0-9]{1,10})(?:&|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex PanelInUrl();
}
