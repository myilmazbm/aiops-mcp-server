using System.Text.Json.Serialization;

namespace AiOps.Contracts;

/// <summary>
/// Normalized alert as accepted by the webhook endpoints and forwarded to the (separate)
/// orchestrator service. Nothing is persisted; the queue is in-memory only. What is forwarded for
/// a SCOM alert is an existing contract: new properties are left out of the JSON unless set.
/// </summary>
public sealed record MonitoringAlert
{
    public required string AlertId { get; init; }

    public required string Name { get; init; }

    /// <summary>Truncated at ingestion; raw SCOM descriptions can carry large PII-laden dumps.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// Error | Warning | Information, whatever the source calls it. Null when the source gave
    /// none; a SCOM channel that sends some other word has it passed on as it is.
    /// </summary>
    public string? Severity { get; init; }

    /// <summary>The source's own, finer word: SCOM priority, Zabbix severity, Grafana label "severity".</summary>
    public string? Priority { get; init; }

    /// <summary>The monitoring object's server, when derivable.</summary>
    public string? Server { get; init; }

    public DateTimeOffset? TimeRaised { get; init; }

    /// <summary>When the webhook accepted the alert (UTC).</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>zabbix | grafana. Absent for SCOM.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    /// <summary>Grafana only: the labels of the alert instance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>Grafana only: the panel the rule is linked to; pass both to get_grafana_panel_data.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DashboardUid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PanelId { get; init; }
}
