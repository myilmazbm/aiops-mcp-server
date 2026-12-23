using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Mcp.Alerts;

namespace AiOps.Mcp.Tests;

public class ZabbixWebhookHandlerTests
{
    private readonly WebhookTestClient _client = new(ZabbixWebhookHandler.HandleAsync);

    /// <summary>What the media type sends for a new problem on Zabbix 7.2 or later, with single fields replaced.</summary>
    private static string Event(params (string Field, string Value)[] changes)
    {
        var fields = new Dictionary<string, string>
        {
            ["event_id"] = "4711",
            ["event_name"] = "High CPU utilization (over 90% for 5m)",
            ["event_nseverity"] = "4",
            ["event_source"] = "0",
            ["event_timestamp"] = "1783330200",
            ["event_update_status"] = "0",
            ["event_value"] = "1",
            ["host"] = "lnx01.contoso.local",
            ["trigger_description"] = "CPU utilization is too high.",
        };
        foreach (var (field, value) in changes)
            fields[field] = value;
        return JsonSerializer.Serialize(fields);
    }

    [Fact]
    public async Task A_new_problem_is_queued()
    {
        var (status, answer, queued) = await _client.PostAsync(Event());

        Assert.Equal(202, status);
        Assert.Equal("4711", answer.GetProperty("alertId").GetString());
        var alert = Assert.Single(queued);
        Assert.Equal("zabbix", alert.Source);
        Assert.Equal("4711", alert.AlertId);
        Assert.Equal("High CPU utilization (over 90% for 5m)", alert.Name);
        Assert.Equal("CPU utilization is too high.", alert.Description);
        Assert.Equal("Error", alert.Severity);
        Assert.Equal("high", alert.Priority);
        Assert.Equal("lnx01.contoso.local", alert.Server);
        Assert.Equal(new DateTimeOffset(2026, 7, 6, 9, 30, 0, TimeSpan.Zero), alert.TimeRaised);
        Assert.Null(alert.Labels);
    }

    [Theory]
    [InlineData("0", "Information", "not classified")]
    [InlineData("1", "Information", "information")]
    [InlineData("2", "Warning", "warning")]
    [InlineData("3", "Warning", "average")]
    [InlineData("4", "Error", "high")]
    [InlineData("5", "Error", "disaster")]
    [InlineData("{EVENT.NSEVERITY}", null, "not classified")]
    public async Task Severity_uses_the_words_known_from_scom(string number, string? severity, string priority)
    {
        var (_, _, queued) = await _client.PostAsync(Event(("event_nseverity", number)));

        var alert = Assert.Single(queued);
        Assert.Equal(severity, alert.Severity);
        Assert.Equal(priority, alert.Priority);
    }

    [Theory]
    [InlineData("event_value", "0", "recovery")]
    [InlineData("event_update_status", "1", "update")]
    public async Task What_is_no_new_problem_is_confirmed_and_not_forwarded(string field, string value, string reason)
    {
        var (status, answer, queued) = await _client.PostAsync(Event((field, value)));

        Assert.Equal(200, status);
        Assert.Equal(reason, answer.GetProperty("ignored").GetString());
        Assert.Empty(queued);
    }

    [Fact]
    public async Task A_second_delivery_of_the_same_event_is_confirmed_and_not_forwarded()
    {
        await _client.PostAsync(Event());

        var (status, answer, queued) = await _client.PostAsync(Event());

        Assert.Equal(200, status);
        Assert.Equal("already accepted", answer.GetProperty("ignored").GetString());
        Assert.Empty(queued);
    }

    [Fact]
    public async Task A_forged_alert_does_not_hold_back_the_problem_that_gets_its_id()
    {
        await _client.PostAsync(Event(("event_name", "nothing to see"), ("host", "other")));

        var (status, _, queued) = await _client.PostAsync(Event());

        Assert.Equal(202, status);
        Assert.Equal("lnx01.contoso.local", Assert.Single(queued).Server);
    }

    [Theory]
    [InlineData("4711\0\0")]
    [InlineData("0004711")]
    public async Task An_event_id_is_a_number_however_it_is_written(string id)
    {
        var (_, answer, queued) = await _client.PostAsync(Event(("event_id", id)));

        Assert.Equal("4711", answer.GetProperty("alertId").GetString());
        Assert.Equal("4711", Assert.Single(queued).AlertId);
    }

    [Theory]
    [InlineData("event_id", "{EVENT.ID}")]
    [InlineData("event_id", "12a")]
    [InlineData("event_id", "-1")]
    [InlineData("event_id", "")]
    [InlineData("event_name", " \r\n ")]
    [InlineData("event_source", "3")] // an internal event, such as an item that became unsupported
    [InlineData("event_value", "{EVENT.VALUE}")]
    public async Task Anything_but_a_resolved_trigger_event_is_a_bad_request(string field, string value)
    {
        var (status, answer, queued) = await _client.PostAsync(Event((field, value)));

        Assert.Equal(400, status);
        Assert.Contains("media_aiops.yaml", answer.GetProperty("error").GetString());
        Assert.Empty(queued);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("""{"alertName":"a SCOM alert","severity":2}""")]
    public async Task Json_of_another_shape_is_a_bad_request(string body)
        => Assert.Equal(400, (await _client.PostAsync(body)).Status);

    [Theory]
    [InlineData("{EVENT.TIMESTAMP}")] // before 7.2
    [InlineData("*UNKNOWN*")]
    [InlineData("")]
    public async Task An_unknown_time_is_left_out(string timestamp)
    {
        var (status, _, queued) = await _client.PostAsync(Event(("event_timestamp", timestamp)));

        Assert.Equal(202, status);
        Assert.Null(Assert.Single(queued).TimeRaised);
    }

    [Fact]
    public async Task What_zabbix_does_not_know_is_left_out()
    {
        var (_, _, queued) = await _client.PostAsync(Event(("host", "*UNKNOWN*"), ("trigger_description", "*UNKNOWN*")));

        var alert = Assert.Single(queued);
        Assert.Equal((null, null), (alert.Server, alert.Description));
    }

    [Fact]
    public async Task A_problem_whose_name_zabbix_does_not_know_is_not_lost()
    {
        var (_, _, queued) = await _client.PostAsync(Event(("event_name", "*UNKNOWN*")));

        Assert.Equal("*UNKNOWN*", Assert.Single(queued).Name);
    }

    [Fact]
    public async Task A_macro_of_the_shipped_media_type_is_no_value()
    {
        // The Test dialog sends the fields nobody filled in as they are in the file.
        var macros = ShippedParameters();

        var (_, _, queued) = await _client.PostAsync(Event(
            ("host", macros["host"]), ("trigger_description", macros["trigger_description"])));
        var alert = Assert.Single(queued);
        Assert.Equal((null, null), (alert.Server, alert.Description));

        Assert.Equal(400, (await _client.PostAsync(Event(("event_name", macros["event_name"])))).Status);
    }

    [Fact]
    public async Task Text_from_the_monitored_system_is_one_line_and_bounded()
    {
        var (_, _, queued) = await _client.PostAsync(Event(
            ("event_name", "Disk full\r\n2026-07-06 [INF] forged" + new string('x', 5000)),
            ("host", "lnx01\nlnx02"),
            ("trigger_description", new string('d', 5000))));

        var alert = Assert.Single(queued);
        Assert.StartsWith("Disk full  2026-07-06 [INF] forged", alert.Name);
        Assert.Equal(ScomAlertNormalizer.MaxNameLength, alert.Name.Length);
        Assert.Equal("lnx01 lnx02", alert.Server);
        Assert.Equal(ScomAlertNormalizer.MaxDescriptionLength, alert.Description!.Length);
    }

    [Fact]
    public async Task The_shipped_media_type_sends_what_the_endpoint_expects()
    {
        var file = File.ReadAllText(RepoFile("deploy/zabbix/media_aiops.yaml"));
        // Values as the Zabbix manual describes them, "Supported macros". A macro without a sample fails here.
        var samples = new Dictionary<string, string>
        {
            ["{ALERT.SENDTO}"] = "http://mcp.contoso.local:5100/webhooks/zabbix",
            ["{EVENT.ID}"] = "4711",
            ["{EVENT.NAME}"] = "Disk full",
            ["{EVENT.NSEVERITY}"] = "5",
            ["{EVENT.SOURCE}"] = "0",
            ["{EVENT.TIMESTAMP}"] = "1783330200",
            ["{EVENT.UPDATE.STATUS}"] = "0",
            ["{EVENT.VALUE}"] = "1",
            ["{HOST.HOST}"] = "lnx01.contoso.local",
            ["{TRIGGER.DESCRIPTION}"] = "Less than 5% free.",
        };
        var fields = ShippedParameters().ToDictionary(p => p.Key, p => samples[p.Value]);
        Assert.Equal(samples["{ALERT.SENDTO}"], fields["url"]);
        fields.Remove("url"); // so does the script

        var (status, _, queued) = await _client.PostAsync(JsonSerializer.Serialize(fields));

        Assert.Equal(202, status);
        var alert = Assert.Single(queued);
        Assert.Equal(
            ("4711", "Disk full", "Less than 5% free.", "Error", "disaster", "lnx01.contoso.local"),
            (alert.AlertId, alert.Name, alert.Description, alert.Severity, alert.Priority, alert.Server));
        Assert.NotNull(alert.TimeRaised);
        // The oldest format: newer versions of Zabbix convert it, older ones refuse a newer one.
        Assert.Contains("version: '6.0'", file);
        // Zabbix sends nothing for an operation without a template, which keeps recoveries at home.
        Assert.Equal(["PROBLEM"], Regex.Matches(file, @"operation_mode: (\w+)").Select(m => m.Groups[1].Value));
    }

    private static Dictionary<string, string> ShippedParameters()
        => Regex.Matches(File.ReadAllText(RepoFile("deploy/zabbix/media_aiops.yaml")),
                @"^ {8}- name: (\w+)\n {10}value: '([^']*)'$", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    private static string RepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new FileNotFoundException(relativePath), relativePath);
    }
}
