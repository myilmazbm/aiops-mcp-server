namespace AiOps.Mcp.ApiTests.Grafana;

[Collection(GrafanaCollection.Name)]
public class GrafanaAlertTests(GrafanaServer server)
{
    [SkippableFact]
    public async Task Alerts_come_by_urgency_without_those_the_account_may_not_see()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync();

        Check.Equal("ok", result.Status, result);
        Check.List(["firing", "error", "nodata", "pending"], result.Alerts.Select(a => a.State).Distinct(), result);
        Check.List(["Api error", "Api firing", "Api nodata", "Api nodata fires", "Api pending", "Api silenced"],
            result.Alerts.Select(a => a.Rule).Order(StringComparer.Ordinal), result);
        Check.That(!ToolResult.Text(result).Contains("oncealed", StringComparison.Ordinal), result);
        Check.That(!result.Notes.Any(n => n.Contains("unknown", StringComparison.Ordinal)), result);
    }

    [SkippableFact]
    public async Task A_firing_alert_carries_measured_value_labels_and_panel()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(name: "api FIRING");

        var alert = Check.One(result.Alerts, _ => true, result);
        Check.Equal("apitest-firing", alert.RuleUid, result);
        Check.Equal("API tests", alert.Folder, result);
        Check.Equal("apitest", alert.Group, result);
        Check.Equal("B: 95.3, C: 1", alert.Value, result);
        Check.List(["instance=srv01", "team=apitest"], alert.Labels.Select(l => $"{l.Key}={l.Value}").Order(StringComparer.Ordinal), result);
        Check.Equal(false, alert.Silenced, result);
        Check.Equal(GrafanaServer.Overview, alert.DashboardUid, result);
        Check.Equal("1", alert.PanelId, result);
        Check.Equal("Too high", alert.Summary, result);
        Check.Equal("The pulse is above 90", alert.Description, result);
        Check.Equal("https://contoso.local/runbooks/pulse", alert.RunbookUrl, result);
        // Grafana may have run for a while before the tests started.
        Check.That(alert.ActiveSince > server.StartedAt.AddMinutes(-30) && alert.ActiveSince <= DateTimeOffset.UtcNow.AddMinutes(1), result);
        Check.That(alert is { StateReason: null, RuleError: null }, result);
    }

    [SkippableFact]
    public async Task A_silence_shows()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(name: "Api silenced");

        Check.Equal(true, Check.One(result.Alerts, _ => true, result).Silenced, result);
    }

    [SkippableFact]
    public async Task A_pending_alert_has_only_the_value_of_its_condition()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(name: "Api pending");

        var alert = Check.One(result.Alerts, _ => true, result);
        Check.Equal("pending", alert.State, result);
        Check.Equal("condition: 1", alert.Value, result);
        Check.That(alert.Silenced is null, result);
    }

    [SkippableFact]
    public async Task Missing_data_shows_as_nodata_or_as_the_reason_for_firing()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(name: "Api nodata");

        var nodata = Check.One(result.Alerts, a => a.Rule == "Api nodata", result);
        Check.That(nodata is { State: "nodata", Value: null, Silenced: false }, result);
        var fires = Check.One(result.Alerts, a => a.Rule == "Api nodata fires", result);
        Check.That(fires is { State: "firing", StateReason: "NoData" }, result);
    }

    [SkippableFact]
    public async Task A_rule_that_cannot_be_evaluated_says_why()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(state: "error");

        var alert = Check.One(result.Alerts, _ => true, result);
        Check.Equal("Api error", alert.Rule, result);
        Check.That(alert.RuleError?.Contains("this is an error", StringComparison.Ordinal) == true, result);
        Check.Equal(false, alert.Silenced, result);
    }

    [SkippableTheory]
    [InlineData("firing", "Api firing | Api nodata fires | Api silenced")]
    [InlineData("pending", "Api pending")]
    [InlineData("nodata", "Api nodata")]
    [InlineData("error", "Api error")]
    public async Task A_state_filter_returns_that_state_only(string state, string rules)
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(state);

        Check.Equal(rules, string.Join(" | ", result.Alerts.Select(a => a.Rule).Order(StringComparer.Ordinal)), result);
        Check.That(result.Alerts.All(a => a.State == state), result);
    }

    /// <summary>These count as normal, so without a note nobody would learn that they cannot alert.</summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("firing")]
    public async Task Blind_rules_are_named_in_the_notes(string? state)
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(state);

        Check.That(result.Notes.Any(n => n.Contains("cannot be evaluated", StringComparison.Ordinal) && n.EndsWith(": Api error ok.", StringComparison.Ordinal)), result);
        Check.That(result.Notes.Any(n => n.Contains("get no data", StringComparison.Ordinal) && n.EndsWith(": Api nodata ok.", StringComparison.Ordinal)), result);
        Check.That(result.Notes.Any(n => n.Contains("are paused", StringComparison.Ordinal) && n.EndsWith(": Api paused.", StringComparison.Ordinal)), result);
    }

    [SkippableFact]
    public async Task An_unknown_name_is_told_from_no_alert()
    {
        server.Require(Preparation.Alerts);

        var result = await server.AlertsAsync(name: "nothing like this");

        Check.Equal(0, result.Alerts.Count, result);
        // The concealed rule is not counted either.
        Check.That(result.Notes.Any(n => n.StartsWith("None of the 9 readable alert rules", StringComparison.Ordinal)), result);
    }
}
