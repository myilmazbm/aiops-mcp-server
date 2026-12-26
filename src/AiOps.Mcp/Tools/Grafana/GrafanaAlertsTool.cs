using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools.Grafana;

[McpServerToolType]
public static partial class GrafanaAlertsTool
{
    public const int DefaultMaxAlerts = 100;
    /// <summary>Hard cap; requests above it are clamped, never honored.</summary>
    public const int MaxAlertsCeiling = 200;
    public const int MaxAnnotationLength = 500;
    /// <summary>
    /// Instances requested per rule. Well above MaxAlertsCeiling because Grafana lists instances
    /// that recently returned to Normal ahead of the firing ones, and those count against it.
    /// </summary>
    public const int InstancesPerRule = 500;
    /// <summary>
    /// Enough to see how a rule is doing: Grafana lists instances whose state has a reason, such as
    /// "Normal (Error)", first.
    /// </summary>
    private const int InstancesPerRuleInOverview = 20;
    private const string RulesPath = "api/prometheus/grafana/api/v1/rules?includeInternalLabels=true&limit_alerts=";

    /// <summary>Also the order of the result: what is broken now comes first.</summary>
    private static readonly string[] States = ["firing", "error", "nodata", "pending", "recovering"];

    [McpServerTool(Name = "get_grafana_alerts", ReadOnly = true)]
    [Description("Lists current alerts of Grafana-managed alert rules that are not normal: firing, pending (condition met, waiting for the rule's 'for' duration), nodata (the query returned nothing) and error (the rule could not be evaluated). Each entry has the rule, folder, labels, summary/description, since when, the value of each step of the rule (e.g. 'B: 95.3, C: 1': 95.3 was measured, 1 means the threshold is exceeded), whether it is silenced, and the dashboard_uid/panel_id to pass to get_grafana_panel_data. An empty list with status ok and no notes means nothing is alerting; notes name rules that cannot be evaluated and other reasons for an empty list. Alerts of an external Prometheus/Mimir ruler are not included.")]
    public static async Task<GetGrafanaAlertsResult> GetGrafanaAlerts(
        IJsonApiClient client,
        IOptions<GrafanaOptions> options,
        ILoggerFactory loggerFactory,
        [Description("firing | pending | nodata | error (optional; default: all of them)")] string? state = null,
        [Description("Substring of the alert rule name, case-insensitive (optional)")] string? name = null,
        [Description("Maximum alerts to return (default 100, hard cap 200)")] int max_alerts = DefaultMaxAlerts,
        CancellationToken cancellationToken = default)
    {
        var grafana = GrafanaApi.RequireConfigured(options);
        state = string.IsNullOrWhiteSpace(state) ? null : state.Trim().ToLowerInvariant();
        if (state is not null && !States.Contains(state, StringComparer.Ordinal))
            throw new McpException("state must be one of firing, pending, nodata, error.");
        var maxAlerts = Math.Clamp(max_alerts, 1, MaxAlertsCeiling);

        // Grafana applies the state filter to the rule as well as to its instances, and a rule
        // whose instances are only nodata/error counts as inactive: asking for state=nodata
        // returns nothing. So only firing and pending are filtered there; a rule with both kinds
        // of instances counts as firing.
        var stateFilter = state switch
        {
            "firing" => "&state=firing",
            "pending" => "&state=firing&state=pending",
            _ => "",
        };

        var stopwatch = Stopwatch.StartNew();
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        var reply = await GrafanaApi.GetAsync(client, grafana,
            string.Create(CultureInfo.InvariantCulture, $"{RulesPath}{InstancesPerRule}{stateFilter}"), cancellationToken).ConfigureAwait(false);

        var notes = new List<string>();
        var truncated = false;
        List<(GrafanaAlertDto Alert, string Key)> alerts = [];
        if (reply.Status == ServerCallStatus.Ok)
        {
            // A filtered answer leaves out every rule without a match, so it cannot tell "all is well"
            // from "no rule is readable" or "the rules cannot be evaluated".
            var overview = stateFilter.Length == 0 ? reply : await GrafanaApi.GetAsync(client, grafana,
                string.Create(CultureInfo.InvariantCulture, $"{RulesPath}{InstancesPerRuleInOverview}"), cancellationToken).ConfigureAwait(false);
            if (overview.Status == ServerCallStatus.Ok)
                AddRuleNotes(overview.Json, name, notes);
            else
                notes.Add($"Whether all rules can be read and evaluated is unknown: {GrafanaApi.Describe(overview)}");

            alerts = Read(reply.Json, state, name, ref truncated)
                .OrderBy(a => Array.IndexOf(States, a.Alert.State))
                .ThenByDescending(a => a.Alert.ActiveSince ?? DateTimeOffset.MinValue)
                .ToList();
            truncated |= alerts.Count > maxAlerts;
            alerts = alerts.Take(maxAlerts).ToList();
        }

        if (alerts.Exists(a => a.Alert.State != "pending"))
            alerts = await AddAlertmanagerStateAsync(client, grafana, alerts, notes, cancellationToken).ConfigureAwait(false);

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_grafana_alerts").LogInformation(
            "get_grafana_alerts state={State} name={Name} status={Status} alerts={Count} took {ElapsedMs} ms",
            state, GrafanaApi.ForLog(name), reply.Status, alerts.Count, stopwatch.ElapsedMilliseconds);

        return new GetGrafanaAlertsResult
        {
            Status = reply.Status.ToWire(),
            Error = reply.Status == ServerCallStatus.Ok ? null : GrafanaApi.Describe(reply),
            Truncated = truncated,
            Notes = notes,
            Alerts = alerts.Select(a => a.Alert).ToList(),
        };
    }

    private static IEnumerable<(JsonElement Group, JsonElement Rule, string Name)> Rules(JsonElement json)
        => (json.Prop("data")?.Items("groups") ?? []).SelectMany(g => g.Items("rules").Select(r => (g, r, r.Str("name") ?? "(unnamed)")));

    private static bool Matches(string ruleName, string? name) => name is null || ruleName.Contains(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Alerting", "Alerting (NoData)", "Normal (Error, KeepLast)", ... as (firing, null), (firing, NoData), ...</summary>
    private static (string State, string? Reason) StateOf(JsonElement instance)
    {
        var parts = (instance.Str("state") ?? "").Split(" (", 2);
        var state = parts[0].ToLowerInvariant();
        return (state == "alerting" ? "firing" : state, parts.Length > 1 ? parts[1].TrimEnd(')') : null);
    }

    private static List<(GrafanaAlertDto Alert, string Key)> Read(JsonElement json, string? state, string? name, ref bool truncated)
    {
        var alerts = new List<(GrafanaAlertDto, string)>();
        foreach (var (group, rule, ruleName) in Rules(json).Where(r => Matches(r.Name, name)))
        {
            var instances = rule.Items("alerts").ToList();
            truncated |= instances.Count >= InstancesPerRule;
            foreach (var instance in instances)
            {
                var (current, reason) = StateOf(instance);
                if (States.Contains(current, StringComparer.Ordinal) && (state is null || state == current))
                    alerts.Add((Map(group, rule, instance, ruleName, current, reason, ref truncated), Key(instance)));
            }
        }

        return alerts;
    }

    /// <summary>
    /// What an empty list would hide. A rule set to treat an error as "OK" or "Keep Last State" (or
    /// missing data as "OK") stays Normal with health "ok" while it is blind; only the reason behind
    /// the state of its instances tells.
    /// </summary>
    private static void AddRuleNotes(JsonElement json, string? name, List<string> notes)
    {
        var all = Rules(json).ToList();
        var rules = all.Where(r => Matches(r.Name, name)).ToList();
        if (all.Count == 0)
            notes.Add("Grafana returned no alert rules at all: either none exist or the service account cannot read their folders.");
        else if (rules.Count == 0)
            notes.Add($"None of the {all.Count} readable alert rules has '{TextUtil.Truncate(name!, 100)}' in its name.");

        Add("cannot be evaluated and count as normal, so they cannot alert", rules.Where(r => HasNormal(r.Rule, "Error")
            || (r.Rule.Str("health") == "error" && !r.Rule.Items("alerts").Any(i => States.Contains(StateOf(i).State, StringComparer.Ordinal)))));
        Add("get no data and are set to count that as normal", rules.Where(r => HasNormal(r.Rule, "NoData")));
        // Otherwise a paused rule looks healthy. Before 12.1 there is no "isPaused", only the missing evaluation tells.
        Add("are paused or have not been evaluated yet, so they cannot alert", rules.Where(r => r.Rule.Str("type") != "recording"
            && (r.Rule.Flag("isPaused") || (!r.Rule.Items("alerts").Any() && r.Rule.Str("lastEvaluation") is { } evaluated && ParseTime(evaluated) is null))));

        static bool HasNormal(JsonElement rule, string reason) => rule.Items("alerts").Select(StateOf)
            .Any(s => s.State == "normal" && s.Reason?.StartsWith(reason, StringComparison.OrdinalIgnoreCase) == true);

        void Add(string what, IEnumerable<(JsonElement Group, JsonElement Rule, string Name)> affected)
        {
            var names = affected.Select(r => r.Name).ToList();
            if (names.Count > 0)
                notes.Add($"{names.Count} rule(s) {what}: {string.Join(", ", names.Take(5))}{(names.Count > 5 ? ", ..." : "")}.");
        }
    }

    private static GrafanaAlertDto Map(
        JsonElement group, JsonElement rule, JsonElement instance, string ruleName, string state, string? reason, ref bool truncated)
    {
        var annotations = instance.Prop("annotations") ?? default;
        var labels = instance.Labels("labels", ref truncated);
        labels.Remove("alertname");
        labels.Remove("grafana_folder");
        return new GrafanaAlertDto
        {
            Rule = ruleName,
            RuleUid = rule.Str("uid") ?? instance.Prop("labels")?.Str("__alert_rule_uid__"), // "uid" is missing before 11.x
            Folder = group.Str("file"),
            Group = group.Str("name"),
            State = state,
            StateReason = reason,
            ActiveSince = ParseTime(instance.Str("activeAt")),
            Value = ConditionValue(instance.Str("value")),
            Summary = Cut(annotations.Str("summary")),
            Description = Cut(annotations.Str("description")),
            RunbookUrl = Cut(annotations.Str("runbook_url")),
            DashboardUid = annotations.Str("__dashboardUid__"),
            PanelId = annotations.Str("__panelId__"),
            Labels = labels,
            RuleError = Cut(rule.Str("lastError")),
        };
    }

    private static string? Cut(string? text) => string.IsNullOrEmpty(text) ? null : TextUtil.Truncate(text, MaxAnnotationLength);

    /// <summary>Go's zero time stands for "not active".</summary>
    internal static DateTimeOffset? ParseTime(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && time.Year > 1
            ? time.ToUniversalTime()
            : null;

    /// <summary>
    /// The rule status API has the value of the condition only, which for a threshold is 1 and not the
    /// measured value; hence the prefix. Its scientific notation ("9.53e+01") is one small models misread.
    /// </summary>
    private static string? ConditionValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        var text = ScientificNumber().Replace(TextUtil.Truncate(value, MaxAnnotationLength), m =>
            double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : m.Value);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? $"condition: {text}" : text;
    }

    /// <summary>The values of all steps of the rule, which Grafana attaches for notification templates: {"B":95.3,"C":1}.</summary>
    private static string? StepValues(JsonElement alert)
    {
        if (alert.Prop("annotations")?.Str("__values__") is not { } json)
            return null;
        try
        {
            using var values = JsonDocument.Parse(json);
            return values.RootElement.ValueKind != JsonValueKind.Object ? null : Cut(string.Join(", ", values.RootElement.EnumerateObject()
                .OrderBy(v => v.Name, StringComparer.Ordinal).Select(v => $"{v.Name}: {v.Value.Text()}")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"-?[0-9]+(?:\.[0-9]+)?e[+-][0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex ScientificNumber();

    /// <summary>
    /// The rule status API knows neither silences nor the measured values; the Alertmanager has both.
    /// All its alerts are requested, so that one it does not list is unknown rather than "not
    /// silenced". A failure costs the caller these two details, not the alerts.
    /// </summary>
    private static async Task<List<(GrafanaAlertDto, string)>> AddAlertmanagerStateAsync(
        IJsonApiClient client, GrafanaOptions grafana, List<(GrafanaAlertDto Alert, string Key)> alerts,
        List<string> notes, CancellationToken cancellationToken)
    {
        var reply = await GrafanaApi.GetAsync(client, grafana,
            "api/alertmanager/grafana/api/v2/alerts?active=true&silenced=true&inhibited=true", cancellationToken).ConfigureAwait(false);
        if (reply.Status != ServerCallStatus.Ok || reply.Json.ValueKind != JsonValueKind.Array)
        {
            notes.Add($"Whether alerts are silenced is unknown, and values are those of the condition only: {GrafanaApi.Describe(reply)}");
            return alerts;
        }

        var known = reply.Json.EnumerateArray().ToLookup(Key, StringComparer.Ordinal);
        return alerts.Select(a => a.Alert.State == "pending" || !known.Contains(a.Key) ? a : (a.Alert with
        {
            Silenced = known[a.Key].Any(k => k.Prop("status")?.Items("silencedBy").Any() == true),
            // A nodata or error alert may still carry the values of the last good evaluation.
            Value = (a.Alert.State is "nodata" or "error" ? null : known[a.Key].Select(StepValues).FirstOrDefault(v => v is not null)) ?? a.Alert.Value,
        }, a.Key)).ToList();
    }

    /// <summary>
    /// Identity of an instance in both APIs. A nodata/error instance is sent to the Alertmanager
    /// as "DatasourceNoData"/"DatasourceError" with its own name moved to "rulename", so the name
    /// labels are left out and the rule uid stands in for them. Empty labels are dropped on that way.
    /// </summary>
    private static string Key(JsonElement alert)
        => alert.Prop("labels") is not { ValueKind: JsonValueKind.Object } labels ? "" : string.Join('\n', labels.EnumerateObject()
            .Where(l => l.Name is not ("alertname" or "rulename" or "grafana_folder")
                        && (l.Name == "__alert_rule_uid__" || !l.Name.StartsWith("__", StringComparison.Ordinal))
                        && l.Value.Text() is { Length: > 0 })
            .Select(l => $"{l.Name}={l.Value}")
            .Order(StringComparer.Ordinal));
}
