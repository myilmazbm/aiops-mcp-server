using System.Globalization;
using System.Net;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Grafana;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace AiOps.Mcp.Tests;

/// <summary>
/// Answers by path prefix and records what was asked. Failures have the shape JsonApiClient
/// gives them: the status, and "HTTP nnn: " plus the first 300 characters of the body.
/// </summary>
internal sealed class FakeGrafana : IJsonApiClient
{
    public static readonly Microsoft.Extensions.Options.IOptions<GrafanaOptions> Options = MsOptions.Create(
        new GrafanaOptions { Url = "https://monitor.contoso.local/grafana", TokenFile = "token-file" });

    private readonly List<(string Prefix, Func<JsonElement, JsonApiResult> Respond)> _routes = [];

    public List<string> Gets { get; } = [];
    public List<JsonElement> Posts { get; } = [];

    public FakeGrafana On(string prefix, string json) => On(prefix, _ => Ok(json));
    public FakeGrafana On(string prefix, HttpStatusCode status, string body) => On(prefix, _ => Fail(status, body));

    public FakeGrafana On(string prefix, Func<JsonElement, JsonApiResult> respond)
    {
        _routes.Insert(0, (prefix, respond));
        return this;
    }

    public static JsonApiResult Ok(string json) => new()
    {
        Status = ServerCallStatus.Ok, HttpStatus = HttpStatusCode.OK, Json = JsonDocument.Parse(json).RootElement.Clone(),
    };

    public static JsonApiResult Fail(HttpStatusCode status, string body) => new()
    {
        Status = ServerCallStatus.Error, HttpStatus = status, Error = $"HTTP {(int)status}: {(body.Length > 300 ? body[..300] : body)}",
    };

    public Task<JsonApiResult> SendAsync(
        JsonApiOptions options, HttpMethod method, string relativePath, object? body, bool authenticate, CancellationToken cancellationToken)
    {
        Assert.Same(Options.Value, options);
        Assert.True(authenticate);
        var json = body is null ? default : JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
        lock (Posts)
        {
            if (method == HttpMethod.Post)
            {
                Assert.Equal("api/ds/query", relativePath); // the only write-shaped call these tools may make
                Posts.Add(json);
            }
            else
            {
                Assert.Equal(HttpMethod.Get, method);
                Gets.Add(relativePath);
            }
        }

        var route = _routes.FirstOrDefault(r => relativePath.StartsWith(r.Prefix, StringComparison.Ordinal));
        return Task.FromResult(route.Respond is null ? Fail(HttpStatusCode.NotFound, """{"message":"Not found"}""") : route.Respond(json));
    }
}

public class GrafanaAlertsToolTests
{
    private const string Rules = "api/prometheus/grafana/api/v1/rules";
    private const string Alertmanager = "api/alertmanager/grafana/api/v2/alerts";
    private const string NoRules = """{"status":"success","data":{"groups":[]}}""";

    private const string RulesJson = """
        {"status":"success","data":{"groups":[
          {"name":"hosts","file":"Windows","folderUid":"win","interval":60,"rules":[
            {"state":"firing","name":"High CPU","uid":"cpu-rule","health":"ok","type":"alerting","query":"x","duration":300,
             "annotations":{"summary":"template {{ $labels.instance }}"},"labels":{"severity":"critical"},
             "alerts":[
               {"labels":{"alertname":"High CPU","grafana_folder":"Windows","instance":"srv01:9182","severity":"critical","page":"","__alert_rule_uid__":"cpu-rule","__alert_rule_namespace_uid__":"win"},
                "annotations":{"summary":"CPU high on srv01","description":"above 90","__dashboardUid__":"dash1","__panelId__":"2"},
                "state":"Alerting","activeAt":"2026-01-02T03:04:05Z","value":"1e+00"},
               {"labels":{"alertname":"High CPU","grafana_folder":"Windows","instance":"srv02:9182","severity":"critical","__alert_rule_uid__":"cpu-rule"},
                "annotations":{},"state":"Pending","activeAt":"2026-01-02T04:00:00+03:00","value":"1e+00"},
               {"labels":{"alertname":"High CPU","instance":"srv03:9182","__alert_rule_uid__":"cpu-rule"},"annotations":{},
                "state":"Normal (MissingSeries)","activeAt":"0001-01-01T00:00:00Z","value":""}]},
            {"state":"inactive","name":"Disk full","health":"nodata","type":"alerting","query":"x",
             "alerts":[{"labels":{"alertname":"Disk full","volume":"C:","__alert_rule_uid__":"disk-rule"},"annotations":{},"state":"NoData","activeAt":"0001-01-01T00:00:00Z","value":""}]}]},
          {"name":"sql","file":"SQL","rules":[
            {"state":"inactive","name":"Blocking","health":"error","lastError":"login failed","type":"alerting","alerts":[]},
            {"name":"cpu:avg","health":"ok","type":"recording"}]}]}}
        """;

    // Grafana drops empty labels on the way to the Alertmanager, and the nodata instance arrives under
    // another alert name. Only the annotations here have the measured value next to the condition's.
    private const string AlertmanagerJson = """
        [{"annotations":{"summary":"CPU high on srv01","__orgId__":"1","__values__":"{\"B\":95.3,\"C\":1}","__value_string__":"[ var='B' labels={instance=srv01:9182} value=95.3 ], [ var='C' labels={instance=srv01:9182} value=1 ]"},
          "status":{"inhibitedBy":[],"silencedBy":[],"state":"active"},
          "labels":{"alertname":"High CPU","grafana_folder":"Windows","instance":"srv01:9182","severity":"critical","__alert_rule_uid__":"cpu-rule"}},
         {"annotations":{},"endsAt":"2026-01-02T05:00:00Z","fingerprint":"a1","receivers":[{"name":"mail"}],"startsAt":"2026-01-02T03:04:05Z",
          "status":{"inhibitedBy":[],"silencedBy":["b2c3"],"state":"suppressed"},"updatedAt":"2026-01-02T03:05:05Z",
          "labels":{"alertname":"DatasourceNoData","rulename":"Disk full","volume":"C:","grafana_folder":"Windows","__alert_rule_uid__":"disk-rule"}},
         {"status":{"inhibitedBy":["x"],"silencedBy":[],"state":"suppressed"},"labels":{"alertname":"Other","__alert_rule_uid__":"o"}}]
        """;

    private static Task<GetGrafanaAlertsResult> Call(FakeGrafana api, string? state = null, string? name = null, int max = 100)
        => GrafanaAlertsTool.GetGrafanaAlerts(api, FakeGrafana.Options, NullLoggerFactory.Instance, state, name, max);

    [Fact]
    public async Task Maps_instances_and_leaves_out_normal_ones()
    {
        var result = await Call(new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, AlertmanagerJson));

        Assert.Equal("ok", result.Status);
        Assert.Equal(["firing", "nodata", "pending"], result.Alerts.Select(a => a.State));
        var cpu = result.Alerts[0];
        Assert.Equal(("High CPU", "cpu-rule", "Windows", "hosts"), (cpu.Rule, cpu.RuleUid, cpu.Folder, cpu.Group));
        Assert.Equal("CPU high on srv01", cpu.Summary);
        Assert.Equal("above 90", cpu.Description);
        Assert.Equal("B: 95.3, C: 1", cpu.Value); // the measured value, not only the threshold's 1
        Assert.Equal(("dash1", "2"), (cpu.DashboardUid, cpu.PanelId));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), cpu.ActiveSince);
        Assert.Equal(["instance", "page", "severity"], cpu.Labels.Keys.Order());
        Assert.Equal("disk-rule", result.Alerts[1].RuleUid); // Grafana 10 sends it only as a label
        Assert.Null(result.Alerts[1].ActiveSince);
        Assert.Equal("condition: 1", result.Alerts[2].Value); // pending: Grafana reveals nothing else
    }

    [Fact]
    public async Task Tells_silenced_from_not_silenced_and_from_unknown()
    {
        var result = await Call(new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, AlertmanagerJson));

        Assert.False(result.Alerts[0].Silenced);
        Assert.True(result.Alerts[1].Silenced);
        Assert.Null(result.Alerts[2].Silenced);

        // The Alertmanager lists every active alert, so one that is missing has an unknown state.
        var missing = await Call(new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, "[]"));
        Assert.All(missing.Alerts, a => Assert.Null(a.Silenced));
        Assert.Equal("condition: 1", missing.Alerts[0].Value);

        var denied = await Call(new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, HttpStatusCode.Forbidden, """{"message":"Access denied"}"""));
        Assert.Equal("ok", denied.Status);
        Assert.All(denied.Alerts, a => Assert.Null(a.Silenced));
        Assert.Contains(denied.Notes, n => n.Contains("silenced is unknown", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_silence_is_found_although_the_alert_has_an_empty_label()
    {
        var silenced = AlertmanagerJson.Replace("\"silencedBy\":[],\"state\":\"active\"", "\"silencedBy\":[\"s1\"],\"state\":\"suppressed\"", StringComparison.Ordinal);

        Assert.True((await Call(new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, silenced), "firing")).Alerts[0].Silenced);
    }

    /// <summary>With the error state "OK"/"Keep last" or the no-data state "OK", a blind rule has health "ok" and a Normal instance.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("firing")] // Grafana then leaves these rules out of its answer
    public async Task Rules_that_fail_quietly_are_named(string? state)
    {
        const string quiet = """
            {"status":"success","data":{"groups":[{"name":"g","file":"F","rules":[
              {"name":"Broken quietly","state":"inactive","health":"ok","alerts":[{"labels":{},"annotations":{},"state":"Normal (Error)","activeAt":"2026-01-02T03:04:05Z","value":""}]},
              {"name":"Keeps last","state":"inactive","health":"ok","alerts":[{"labels":{},"annotations":{},"state":"Normal (Error, KeepLast)","activeAt":"2026-01-02T03:04:05Z","value":""}]},
              {"name":"Empty query","state":"inactive","health":"ok","alerts":[{"labels":{},"annotations":{},"state":"Normal (NoData)","activeAt":"2026-01-02T03:04:05Z","value":""}]},
              {"name":"Healthy","state":"inactive","health":"ok","alerts":[{"labels":{},"annotations":{},"state":"Normal (MissingSeries)","value":""},{"labels":{},"annotations":{},"state":"Normal","value":""}]}]}]}}
            """;

        var result = await Call(Filtered(quiet, NoRules), state);

        Assert.Equal("ok", result.Status);
        Assert.Empty(result.Alerts);
        Assert.Equal(2, result.Notes.Count);
        Assert.Contains("cannot be evaluated", result.Notes[0]);
        Assert.Contains("Broken quietly, Keeps last.", result.Notes[0]);
        Assert.Contains("no data", result.Notes[1]);
        Assert.Contains("Empty query.", result.Notes[1]);
    }

    /// <summary>
    /// Grafana reports a paused rule like a healthy one. Before 12.1 only the missing evaluation tells,
    /// and an answer without either field says nothing about it.
    /// </summary>
    [Theory]
    [InlineData("\"isPaused\":true,\"type\":\"alerting\"", true)]
    [InlineData("\"lastEvaluation\":\"0001-01-01T00:00:00Z\",\"type\":\"alerting\"", true)]
    [InlineData("\"isPaused\":false,\"lastEvaluation\":\"2026-01-02T03:04:05Z\",\"type\":\"alerting\"", false)]
    [InlineData("\"isPaused\":true,\"lastEvaluation\":\"0001-01-01T00:00:00Z\",\"type\":\"recording\"", false)]
    [InlineData("\"type\":\"alerting\"", false)]
    public async Task A_paused_rule_is_named(string fields, bool noted)
    {
        var rules = $$"""{"data":{"groups":[{"name":"g","file":"F","rules":[{"name":"Disk full","state":"inactive","health":"ok","alerts":[],{{fields}} } ] } ] } }""";

        foreach (var state in new[] { null, "firing" })
        {
            var result = await Call(Filtered(rules, NoRules), state, "disk");
            Assert.Equal("ok", result.Status);
            Assert.Empty(result.Alerts);
            Assert.Equal(noted ? ["1 rule(s) are paused or have not been evaluated yet, so they cannot alert: Disk full."] : [], result.Notes);
        }
    }

    /// <summary>One answer for requests with a state filter and another for those without.</summary>
    private static FakeGrafana Filtered(string all, string filtered)
        => new FakeGrafana().On(Rules, all).On($"{Rules}?includeInternalLabels=true&limit_alerts=500&state=", filtered);

    [Fact]
    public async Task An_empty_list_says_when_no_rule_was_looked_at()
    {
        Assert.Contains("cannot read their folders", Assert.Single((await Call(new FakeGrafana().On(Rules, NoRules), "firing")).Notes));
        Assert.Contains("'Blokcing'", Assert.Single((await Call(new FakeGrafana().On(Rules, RulesJson), name: "Blokcing")).Notes));
        Assert.Contains("'Blokcing'", Assert.Single((await Call(Filtered(RulesJson, NoRules), "pending", "Blokcing")).Notes));
    }

    [Fact]
    public async Task A_failed_look_at_the_other_rules_does_not_cost_the_alerts()
    {
        var api = Filtered("", RulesJson).On(Alertmanager, AlertmanagerJson)
            .On($"{Rules}?includeInternalLabels=true&limit_alerts=20", HttpStatusCode.InternalServerError, """{"message":"boom"}""");

        var result = await Call(api, "firing");

        Assert.Equal("ok", result.Status);
        Assert.Single(result.Alerts);
        Assert.Contains("boom", Assert.Single(result.Notes));
    }

    [Theory]
    [InlineData(GrafanaAlertsTool.InstancesPerRule - 1, false)]
    [InlineData(GrafanaAlertsTool.InstancesPerRule, true)]
    public async Task A_rule_at_the_instance_limit_is_reported_as_truncated(int instances, bool truncated)
    {
        var alerts = string.Join(",", Enumerable.Repeat("""{"labels":{},"annotations":{},"state":"Normal","value":""}""", instances));
        var api = new FakeGrafana().On(Rules, $$"""{"data":{"groups":[{"name":"g","file":"F","rules":[{"name":"r","state":"inactive","health":"ok","alerts":[{{alerts}}] } ] } ] } }""");

        Assert.Equal(truncated, (await Call(api)).Truncated);
    }

    [Fact]
    public async Task Oversized_label_names_are_cut_and_reported()
    {
        var api = new FakeGrafana().On(Alertmanager, "[]").On(Rules, $$"""
            {"data":{"groups":[{"name":"g","file":"F","rules":[{"name":"r","state":"firing","health":"ok","alerts":[
              {"labels":{"{{new string('k', 100_000)}}":"v"},"annotations":{},"state":"Alerting","activeAt":"2026-01-02T00:00:00Z","value":"1e+00"}] } ] } ] } }
            """);

        var result = await Call(api);

        Assert.True(result.Truncated);
        Assert.InRange(JsonSerializer.Serialize(result).Length, 1, 2_000);
    }

    /// <summary>A line break in an argument would let the caller write a second, forged log entry.</summary>
    [Fact]
    public async Task Caller_text_cannot_break_out_of_its_log_line()
    {
        var log = new LogCapture();

        await GrafanaAlertsTool.GetGrafanaAlerts(new FakeGrafana().On(Rules, NoRules), FakeGrafana.Options, log, name: "x\n2026 [INF] forged");
        await GrafanaDashboardTools.SearchGrafanaDashboards(new FakeGrafana().On("api/search", "[]"), FakeGrafana.Options, log, "q\r\nforged", "t\u2028forged");
        await GrafanaDashboardTools.GetGrafanaPanelData(new FakeGrafana(), FakeGrafana.Options, log, "dash1", 2,
            variables: new() { ["v\nforged"] = JsonDocument.Parse("1").RootElement });

        Assert.Equal(3, log.Lines.Count);
        Assert.All(log.Lines, l => Assert.DoesNotContain(l, c => char.IsControl(c) || c == '\u2028'));
        Assert.All(log.Lines, l => Assert.Contains("forged", l)); // still there to be read
    }

    [Theory]
    [InlineData("firing", "&state=firing", "firing")]
    [InlineData("PENDING", "&state=firing&state=pending", "pending")]
    [InlineData("nodata", "", "nodata")] // Grafana would drop the rule, see the comment in the tool
    public async Task Filters_by_state(string state, string sent, string expected)
    {
        var api = new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, "[]");

        var result = await Call(api, state);

        Assert.Equal([expected], result.Alerts.Select(a => a.State));
        Assert.EndsWith($"limit_alerts=500{sent}", api.Gets[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filters_by_name_and_caps()
    {
        var api = new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, "[]");

        Assert.Equal("Disk full", Assert.Single((await Call(api, name: "DISK")).Alerts).Rule);
        var capped = await Call(api, max: 1);
        Assert.True(capped.Truncated);
        Assert.Equal("firing", Assert.Single(capped.Alerts).State);
    }

    [Fact]
    public async Task No_alerts_is_a_normal_answer_but_says_what_it_may_hide()
    {
        var api = new FakeGrafana().On(Rules, RulesJson);
        var failing = await Call(api, name: "Blocking");
        Assert.Equal("ok", failing.Status);
        Assert.Empty(failing.Alerts);
        Assert.Contains("Blocking", Assert.Single(failing.Notes));
        Assert.Single(api.Gets); // nothing to look up in the Alertmanager

        var empty = await Call(new FakeGrafana().On(Rules, NoRules));
        Assert.Equal("ok", empty.Status);
        Assert.Contains("cannot read their folders", Assert.Single(empty.Notes));
    }

    [Fact]
    public async Task Rejects_an_unknown_state_and_reports_api_failures()
    {
        await Assert.ThrowsAsync<McpException>(() => Call(new FakeGrafana(), "broken"));

        var denied = await Call(new FakeGrafana().On(Rules, HttpStatusCode.Unauthorized, """{"message":"Invalid API key","traceID":""}"""));
        Assert.Equal("error", denied.Status);
        Assert.Contains("rejected the API token", denied.Error);
        Assert.Contains("Invalid API key", denied.Error);

        var down = await Call(new FakeGrafana().On(Rules, _ => new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" }));
        Assert.Equal(("unreachable", "No response within 30 s"), (down.Status, down.Error));
    }

    [Fact]
    public async Task Is_culture_independent()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            // A classic condition yields the measured value itself, in scientific notation.
            var classic = RulesJson.Replace("\"value\":\"1e+00\"", "\"value\":\"9.53e+01\"", StringComparison.Ordinal);
            Assert.Equal("condition: 95.3", Assert.Single((await Call(new FakeGrafana().On(Rules, classic).On(Alertmanager, "[]"), "FIRING", "HIGH")).Alerts).Value);
            Assert.Equal("B: 95.3, C: 1", Assert.Single((await Call(new FakeGrafana().On(Rules, RulesJson).On(Alertmanager, AlertmanagerJson), "FIRING", "HIGH")).Alerts).Value);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task Unconfigured_is_reported()
        => await Assert.ThrowsAsync<McpException>(() => GrafanaAlertsTool.GetGrafanaAlerts(
            new FakeGrafana(), MsOptions.Create(new GrafanaOptions()), NullLoggerFactory.Instance));
}
