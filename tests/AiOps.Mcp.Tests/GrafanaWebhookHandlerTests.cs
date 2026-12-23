using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiOps.Contracts;
using AiOps.Mcp.Alerts;

namespace AiOps.Mcp.Tests;

public class GrafanaWebhookHandlerTests
{
    /// <summary>
    /// The default payload of the webhook integration with every field Grafana documents for it, as
    /// Grafana 11 and later send it: a rule linked to a panel, one without a link, and a resolved alert.
    /// </summary>
    private const string Documented = """
        {
          "receiver": "AIOps",
          "status": "firing",
          "orgId": 1,
          "alerts": [
            {
              "status": "firing",
              "labels": { "alertname": "High memory usage", "grafana_folder": "Linux", "instance": "lnx01.contoso.local:9100", "severity": "critical" },
              "annotations": { "description": "More than 95% in use", "runbook_url": "https://wiki.contoso.local/memory", "summary": "Memory is nearly exhausted" },
              "startsAt": "2026-07-06T12:30:00.157076+03:00",
              "endsAt": "0001-01-01T00:00:00Z",
              "generatorURL": "https://grafana.contoso.local/alerting/grafana/ce1a/view?orgId=1",
              "fingerprint": "c6eadffa33fcdf37",
              "silenceURL": "https://grafana.contoso.local/alerting/silence/new?alertmanager=grafana&matcher=__alert_rule_uid__%3Dce1a&orgId=1",
              "dashboardURL": "https://grafana.contoso.local/d/rYdddlPWk?from=1783326600000&orgId=1&to=1783330260000",
              "panelURL": "https://grafana.contoso.local/d/rYdddlPWk?from=1783326600000&orgId=1&to=1783330260000&viewPanel=77",
              "ruleUID": "ce1a",
              "values": { "B": 96.23943737541908, "C": 1 },
              "valueString": "[ var='B' labels={instance=lnx01.contoso.local:9100} value=96.23943737541908 ]"
            },
            {
              "status": "firing",
              "labels": { "alertname": "High CPU usage", "team": "blue" },
              "annotations": {},
              "startsAt": "2026-07-06T09:35:00Z",
              "endsAt": "0001-01-01T00:00:00Z",
              "generatorURL": "https://grafana.contoso.local/alerting/grafana/ce1b/view?orgId=1",
              "fingerprint": "bc97ff14869b13e3",
              "silenceURL": "https://grafana.contoso.local/alerting/silence/new?alertmanager=grafana&orgId=1",
              "dashboardURL": "",
              "panelURL": "",
              "values": null,
              "valueString": ""
            },
            {
              "status": "resolved",
              "labels": { "alertname": "Disk full" },
              "annotations": {},
              "startsAt": "2026-07-06T08:00:00Z",
              "endsAt": "2026-07-06T09:35:00Z",
              "generatorURL": "",
              "fingerprint": "1a2b3c4d5e6f7a8b",
              "silenceURL": "",
              "dashboardURL": "",
              "panelURL": "",
              "values": null,
              "valueString": ""
            }
          ],
          "groupLabels": {},
          "commonLabels": {},
          "commonAnnotations": {},
          "externalURL": "https://grafana.contoso.local/",
          "version": "1",
          "groupKey": "{}:{}",
          "truncatedAlerts": 0,
          "title": "[FIRING:2, RESOLVED:1]",
          "state": "alerting",
          "message": "**Firing**\n\nValue: B=96.23943737541908, C=1\nLabels:\n - alertname = High memory usage\n"
        }
        """;

    private readonly WebhookTestClient _client = new(GrafanaWebhookHandler.HandleAsync);

    private static JsonObject Labels(params (string Name, string Value)[] labels)
        => new(labels.Select(l => KeyValuePair.Create(l.Name, (JsonNode?)l.Value)));

    private static JsonObject Alert(string fingerprint = "c6eadffa33fcdf37", JsonObject? labels = null, params (string Field, JsonNode? Value)[] changes)
    {
        labels ??= [];
        labels.TryAdd("alertname", "High memory usage");
        var alert = new JsonObject
        {
            ["status"] = "firing",
            ["labels"] = labels,
            ["annotations"] = new JsonObject(),
            ["startsAt"] = "2026-07-06T09:30:00Z",
            ["fingerprint"] = fingerprint,
            ["dashboardURL"] = "",
            ["panelURL"] = "",
        };
        foreach (var (field, value) in changes)
            alert[field] = value;
        return alert;
    }

    private Task<(int Status, JsonElement Answer, List<MonitoringAlert> Queued)> PostAsync(params IEnumerable<JsonObject> alerts)
        => _client.PostAsync(new JsonObject { ["alerts"] = new JsonArray([.. alerts]) }.ToJsonString());

    private static (int Accepted, int Duplicates, int Resolved, int OverLimit) Counts(JsonElement answer)
        => (answer.GetProperty("accepted").GetInt32(), answer.GetProperty("duplicates").GetInt32(),
            answer.GetProperty("resolved").GetInt32(), answer.GetProperty("overLimit").GetInt32());

    [Fact]
    public async Task The_documented_payload_queues_its_firing_alerts()
    {
        var (status, answer, queued) = await _client.PostAsync(Documented);

        Assert.Equal(202, status);
        Assert.Equal((2, 0, 1, 0), Counts(answer));
        Assert.Equal(["High memory usage", "High CPU usage"], queued.Select(a => a.Name));

        var linked = queued[0];
        Assert.Equal("grafana", linked.Source);
        Assert.Equal("c6eadffa33fcdf37-1783330200", linked.AlertId);
        Assert.Equal("Memory is nearly exhausted - More than 95% in use", linked.Description);
        Assert.Equal("Error", linked.Severity);
        Assert.Equal("critical", linked.Priority);
        Assert.Equal("lnx01.contoso.local", linked.Server);
        Assert.Equal(new DateTimeOffset(2026, 7, 6, 9, 30, 0, TimeSpan.Zero).AddTicks(1570760), linked.TimeRaised);
        Assert.Equal(TimeSpan.Zero, linked.TimeRaised!.Value.Offset);
        Assert.Equal("rYdddlPWk", linked.DashboardUid);
        Assert.Equal("77", linked.PanelId);
        Assert.Equal("lnx01.contoso.local:9100", linked.Labels!["instance"]);

        var bare = queued[1];
        Assert.Equal((null, null, null, null), (bare.Description, bare.Severity, bare.Priority, bare.Server));
        Assert.Equal((null, null), (bare.DashboardUid, bare.PanelId));
    }

    [Fact]
    public async Task A_repeated_group_forwards_only_what_is_new_in_it()
    {
        await PostAsync(Alert("a"), Alert("b"));

        var (status, answer, queued) = await PostAsync(Alert("a"), Alert("b"));
        Assert.Equal(202, status); // anything else makes Grafana repeat the group once more
        Assert.Equal((0, 2, 0, 0), Counts(answer));
        Assert.Empty(queued);

        (_, answer, queued) = await PostAsync(Alert("a"), Alert("b"), Alert("c"));
        Assert.Equal((1, 2, 0, 0), Counts(answer));
        Assert.StartsWith("c-", Assert.Single(queued).AlertId);
    }

    [Fact]
    public async Task An_alert_that_fires_again_later_is_forwarded_again()
    {
        await PostAsync(Alert());

        var (_, _, queued) = await PostAsync(Alert(changes: ("startsAt", "2026-07-06T11:00:00Z")));

        Assert.Single(queued);
    }

    [Theory]
    [InlineData("DatasourceNoData", "High memory usage", "High memory usage")]
    [InlineData("DatasourceError", "High memory usage", "High memory usage")]
    [InlineData("DatasourceError", "", "DatasourceError")]
    [InlineData("Disk full", "other", "Disk full")]
    public async Task A_rule_that_cannot_be_evaluated_keeps_its_name(string alertname, string rulename, string expected)
    {
        var (_, _, queued) = await PostAsync(Alert(labels: Labels(("alertname", alertname), ("rulename", rulename))));

        var alert = Assert.Single(queued);
        Assert.Equal(expected, alert.Name);
        Assert.Equal(alertname, alert.Labels!["alertname"]);
    }

    [Theory]
    [InlineData("https://grafana.contoso.local/d/abc?orgId=1", "https://grafana.contoso.local/d/abc?orgId=1&viewPanel=12", "abc", "12")]
    [InlineData("https://www.contoso.local/grafana/d/a_b-C1", "https://www.contoso.local/grafana/d/a_b-C1?viewPanel=3", "a_b-C1", "3")]
    [InlineData("https://grafana.contoso.local/d/abc?from=1&to=2", "https://grafana.contoso.local/d/abc?from=1&to=2&viewPanel=4&x=1", "abc", "4")]
    [InlineData("https://grafana.contoso.local/d/abc/title", "", "abc", null)]
    [InlineData("https://grafana.contoso.local/d/a%20b", "https://grafana.contoso.local/d/a%20b?viewPanel=x", null, null)]
    [InlineData("", "", null, null)]
    public async Task The_linked_panel_is_read_from_the_urls(string dashboardUrl, string panelUrl, string? dashboard, string? panel)
    {
        var (_, _, queued) = await PostAsync(Alert(changes: [("dashboardURL", dashboardUrl), ("panelURL", panelUrl)]));

        var alert = Assert.Single(queued);
        Assert.Equal((dashboard, panel), (alert.DashboardUid, alert.PanelId));
    }

    [Theory]
    [InlineData("srv01.contoso.local:9182", null, "srv01.contoso.local")]
    [InlineData("192.0.2.20:9100", null, "192.0.2.20")]
    [InlineData("192.0.2.20:9100", "SRV_01", "SRV_01")]
    [InlineData("https://www.contoso.local/health", null, null)]
    [InlineData("[2001:db8::1]:9100", null, null)]
    [InlineData("srv01.contoso.local", "not a host", "srv01.contoso.local")]
    // The machine that was measured, but the MCP host for whoever reads the alert.
    [InlineData("localhost:9090", null, null)]
    [InlineData("127.0.0.1:9100", null, null)]
    [InlineData("localhost.contoso.local:9100", null, "localhost.contoso.local")]
    public async Task The_server_is_taken_from_the_labels_that_usually_name_it(string instance, string? host, string? expected)
    {
        var labels = Labels(("instance", instance));
        if (host is not null)
            labels["host"] = host;

        var (_, _, queued) = await PostAsync(Alert(labels: labels));

        Assert.Equal(expected, Assert.Single(queued).Server);
    }

    [Theory]
    [InlineData("CRITICAL", "Error")]
    [InlineData("page", "Error")]
    [InlineData("warning", "Warning")]
    [InlineData("info", "Information")]
    [InlineData("INFO", "Information")]
    [InlineData("sev2", null)]
    public async Task Severity_is_a_convention_and_never_guessed(string label, string? expected)
    {
        var (_, _, queued) = await PostAsync(Alert(labels: Labels(("severity", label))));

        var alert = Assert.Single(queued);
        Assert.Equal(expected, alert.Severity);
        Assert.Equal(label, alert.Priority);
    }

    [Fact]
    public async Task A_large_group_is_forwarded_in_parts()
    {
        var alerts = Enumerable.Range(0, 60).Select(i => $"f{i}").ToList();

        var (status, answer, queued) = await PostAsync(alerts.Select(f => Alert(f)));
        Assert.Equal(202, status);
        Assert.Equal((50, 0, 0, 10), Counts(answer));
        Assert.Equal(50, queued.Count);

        (_, answer, queued) = await PostAsync(alerts.Select(f => Alert(f)));
        Assert.Equal((10, 50, 0, 0), Counts(answer));
        Assert.Equal(10, queued.Count);
    }

    [Fact]
    public async Task An_alert_the_orchestrator_has_is_no_outstanding_one()
    {
        var known = Enumerable.Range(0, 10).Select(i => $"old{i}").ToList();
        await PostAsync(known.Select(f => Alert(f)));

        // Grafana sorts a group by its labels, so what is new can come first.
        var (_, answer, _) = await PostAsync(Enumerable.Range(0, 51).Select(i => $"new{i}").Concat(known).Select(f => Alert(f)));

        Assert.Equal((50, 10, 0, 1), Counts(answer));
    }

    [Fact]
    public async Task A_burst_does_not_push_out_the_alerts_of_others()
    {
        _client.Options.QueueCapacity = 4;
        _client.Queue.Enqueue(new MonitoringAlert { AlertId = "scom", Name = "Disk full", ReceivedAt = DateTimeOffset.UtcNow });
        var burst = Enumerable.Range(0, 6).Select(i => $"f{i}").ToList();

        var (status, answer, queued) = await PostAsync(burst.Select(f => Alert(f)));

        Assert.Equal(202, status);
        Assert.Equal((1, 0, 0, 5), Counts(answer));
        Assert.Equal(["scom", "f0-1783330200"], queued.Select(a => a.AlertId));

        // The rest is not remembered, so it gets its turn with a later notification.
        (_, answer, _) = await PostAsync(burst.Select(f => Alert(f)));
        Assert.Equal((2, 1, 0, 3), Counts(answer));
    }

    [Fact]
    public async Task A_bad_payload_is_not_half_accepted()
    {
        // Reading a property fails on a name with half a surrogate pair, here after "alerts" was found.
        var body = new JsonObject { ["alerts"] = new JsonArray(Alert()) }.ToJsonString();
        body = """{"\ud800aaaaaaaaaaaaaaaaaaaaaaaaaa":1,""" + body[1..];

        var (status, _, queued) = await _client.PostAsync(body);

        Assert.Equal(400, status);
        Assert.Empty(queued);
    }

    public static TheoryData<string> OtherPayloads()
    {
        JsonObject Without(string field)
        {
            var alert = Alert("bad");
            alert.Remove(field);
            return alert;
        }

        string Body(JsonObject bad) => new JsonObject { ["alerts"] = new JsonArray(Alert("good"), bad) }.ToJsonString();

        return
        [
            "[]", "null", "{}", """{"alerts":"none"}""", """{"alerts":["text"]}""", """{"alert_name":"custom","status":"firing"}""",
            Body(Without("labels")), Body(Without("fingerprint")), Body(Without("startsAt")), Body(Without("status")),
            Body(Alert("bad", Labels(("alertname", "")))),
            Body(Alert("bad", changes: ("startsAt", "0001-01-01T00:00:00Z"))),
            Body(Alert("bad", changes: ("status", "pending"))),
        ];
    }

    [Theory]
    [MemberData(nameof(OtherPayloads))]
    public async Task Another_payload_is_refused_as_a_whole(string body)
    {
        var (status, answer, queued) = await _client.PostAsync(body);

        Assert.Equal(400, status);
        Assert.Contains("Custom payload", answer.GetProperty("error").GetString());
        Assert.Empty(queued);
    }

    [Fact]
    public async Task Labels_are_bounded_and_cannot_break_a_line()
    {
        var labels = Labels(("__alert_rule_uid__", "ce1a"), ("evil\nname", "x"), ("note", "two\nlines"), ("long", new string('x', 5000)));
        for (var i = 0; i < 40; i++)
            labels[$"l{i}"] = "v";

        var (_, _, queued) = await PostAsync(Alert(labels: labels));

        var kept = Assert.Single(queued).Labels!;
        Assert.InRange(kept.Count, 1, 30);
        Assert.DoesNotContain(kept.Keys, k => k.Contains('\n') || k.StartsWith("__", StringComparison.Ordinal));
        Assert.Equal("two lines", kept["note"]);
        Assert.Equal(200, kept["long"].Length);
    }

    [Fact]
    public async Task Text_is_one_line_and_bounded()
    {
        var (_, _, queued) = await PostAsync(Alert(
            fingerprint: new string('f', 500),
            labels: Labels(("alertname", "Disk\r\nfull" + new string('x', 5000))),
            changes: ("annotations", Labels(("summary", " "), ("description", new string('d', 5000))))));

        var alert = Assert.Single(queued);
        Assert.StartsWith("Disk  full", alert.Name);
        Assert.Equal(ScomAlertNormalizer.MaxNameLength, alert.Name.Length);
        Assert.Equal(new string('d', ScomAlertNormalizer.MaxDescriptionLength), alert.Description);
        Assert.True(alert.AlertId.Length <= ScomAlertNormalizer.MaxIdLength);
    }

    [Fact]
    public async Task A_start_time_with_nanoseconds_is_read()
    {
        var (_, _, queued) = await PostAsync(Alert(changes: ("startsAt", "2026-07-06T12:30:00.123456789+03:00")));

        Assert.Equal(1783330200, Assert.Single(queued).TimeRaised!.Value.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_hundred_alerts_fit_into_one_notification()
    {
        // Max Alerts 100 is what deploy/README.md recommends. Each alert is generously labelled and
        // repeated in "message", as the default template of Grafana does.
        var message = new StringBuilder();
        var alerts = Enumerable.Range(0, 100).Select(i =>
        {
            var labels = Labels(Enumerable.Range(0, 15).Select(l => ($"label_{l}", $"value-{l}-of-server-{i}.contoso.local")).ToArray());
            var links = "https://grafana.contoso.local/alerting/silence/new?alertmanager=grafana&matcher="
                + Uri.EscapeDataString(labels.ToJsonString());
            var values = $"[ var='B' labels={labels.ToJsonString()} value=96.23943737541908 ], [ var='C' labels={labels.ToJsonString()} value=1 ]";
            var annotations = Labels(("summary", new string('s', 200)), ("description", new string('d', 500)));
            message.Append(labels).Append(annotations).Append(links);
            return Alert($"f{i}", labels, ("annotations", annotations), ("silenceURL", links), ("valueString", values));
        }).ToArray<JsonNode?>();
        var body = new JsonObject { ["alerts"] = new JsonArray(alerts), ["message"] = message.ToString() }.ToJsonString();

        var (status, answer, _) = await _client.PostAsync(body);

        Assert.True(body.Length > 64 * 1024, "This would have fitted into the earlier limit.");
        Assert.Equal(202, status);
        Assert.Equal((50, 0, 0, 50), Counts(answer));
    }

    [Fact]
    public async Task The_forwarded_json_has_the_labels_as_grafana_wrote_them()
    {
        var (_, _, queued) = await PostAsync(Alert(labels: Labels(("Team", "Blue"))));

        // The options the forwarder sends with.
        var json = JsonSerializer.SerializeToElement(Assert.Single(queued), JsonSerializerOptions.Web);

        Assert.Equal("grafana", json.GetProperty("source").GetString());
        Assert.Equal("Blue", json.GetProperty("labels").GetProperty("Team").GetString());
        Assert.False(json.TryGetProperty("dashboardUid", out _));
    }
}
