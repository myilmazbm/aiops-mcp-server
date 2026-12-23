namespace AiOps.Mcp.Alerts;

public sealed class AlertsOptions
{
    public const string SectionName = "Alerts";

    /// <summary>
    /// URL of the separate orchestrator service that turns alerts into LLM diagnostics.
    /// Empty means alerts are accepted and logged but not forwarded.
    /// </summary>
    public string? ForwardUrl { get; set; }

    /// <summary>In-memory only — no alert is persisted (architecture invariant). Grafana gets half of it.</summary>
    public int QueueCapacity { get; set; } = 1000;

    /// <summary>
    /// Requests larger than this are rejected with 413. Grafana repeats each alert several times in
    /// a message (labels, silence link, values, and all of it as text), a few KB per alert, and a
    /// rejected message comes back just as large.
    /// </summary>
    public int MaxBodyBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Optional source allow-list (exact IPs), one for all alert webhooks. Authentication is
    /// network-level (firewall/IPsec via GPO) — no shared secrets, per the no-credentials-in-config rule.
    /// </summary>
    public string[] AllowedSourceIps { get; set; } = [];

    public int ForwardAttempts { get; set; } = 3;

    public int ForwardRetryDelayMs { get; set; } = 1000;
}
