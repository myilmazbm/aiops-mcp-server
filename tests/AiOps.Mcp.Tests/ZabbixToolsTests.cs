using System.Globalization;
using System.Reflection;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tests;

/// <summary>Response shapes follow the examples in the Zabbix manual (6.0, 7.0, 7.4, 8.0).</summary>
public class ZabbixToolsTests
{
    private const string OneProblem = """
        [{"eventid":"1245463","objectid":"15112","clock":"1472457242","name":"Zabbix agent is unreachable for 5 minutes",
          "severity":"3","acknowledged":"1","suppressed":"0","opdata":"Current value: 0","cause_eventid":"0",
          "tags":[{"tag":"scope","value":"availability"},{"tag":"error","value":""}]}]
        """;

    private static readonly string[] Severities = ["not classified", "information", "warning", "average", "high", "disaster"];

    private static string Trigger(string id, string host = "lnx01", string maintenance = "0")
        => $$"""{"triggerid":"{{id}}","hosts":[{"hostid":"10084","name":"{{host}}","maintenance_status":"{{maintenance}}"}]}""";

    private static string Problems(int count, int firstSeverity = 0) => "[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
        $$"""{"eventid":"{{1000 - i}}","objectid":"{{i}}","clock":"1472457242","name":"p{{i}}","severity":"{{(firstSeverity + i) % 6}}","acknowledged":"0","suppressed":"0","opdata":""}""")) + "]";

    /// <summary>Answers trigger.get with every trigger that was asked for.</summary>
    private static string TriggersFor(JsonElement parameters)
        => "[" + string.Join(",", parameters.GetProperty("triggerids").EnumerateArray().Select(id => Trigger(id.GetString()!))) + "]";

    private static Task<GetZabbixProblemsResult> GetProblems(
        FakeZabbix zabbix, string? host = null, string? group = null, int severity = 0, bool acknowledged = true, bool suppressed = false, int? hours = null, int max = 100)
        => ZabbixTools.GetZabbixProblems(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, host, group, severity, acknowledged, suppressed, hours, max);

    private static Task<GetZabbixProblemDetailResult> GetDetail(FakeZabbix zabbix, string eventId = "1245463")
        => ZabbixTools.GetZabbixProblemDetail(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, eventId);

    private static Task<GetZabbixHostsResult> GetHosts(FakeZabbix zabbix, string? name = null, string? group = null, bool unavailable = false, int max = 100)
        => ZabbixTools.GetZabbixHosts(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, name, group, unavailable, max);

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(v => v.ToString()).ToArray();

    // --- get_zabbix_problems ---

    [Theory]
    [InlineData("6.0.40", false)]
    [InlineData("6.4.21", true)]
    [InlineData("7.0.5", true)]
    [InlineData("8.0.0", true)]
    public async Task Problems_are_mapped_and_unknown_fields_are_not_requested(string version, bool knowsCause)
    {
        var zabbix = new FakeZabbix(version).On("problem.get", OneProblem).On("trigger.get", $"[{Trigger("15112", maintenance: "1")}]");

        var result = await GetProblems(zabbix);

        Assert.Equal("ok", result.Status);
        var problem = Assert.Single(result.Problems);
        Assert.Equal("1245463", problem.EventId);
        Assert.Equal("average", problem.Severity);
        Assert.Equal(new DateTimeOffset(2016, 8, 29, 7, 54, 2, TimeSpan.Zero), problem.Since);
        Assert.Equal(["lnx01"], problem.Hosts);
        Assert.Equal("Current value: 0", problem.OperationalData);
        Assert.True(problem.Acknowledged);
        Assert.False(problem.Suppressed);
        Assert.True(problem.InMaintenance);
        Assert.Equal(["scope:availability", "error"], problem.Tags);
        Assert.Null(problem.CauseEventId);

        var sent = zabbix.To("problem.get").Single().Params;
        // From 7.0 on problem.get rejects a field it does not know, so this one is version-bound.
        Assert.Equal(knowsCause, Strings(sent.GetProperty("output")).Contains("cause_eventid"));
        Assert.Equal("eventid", sent.GetProperty("sortfield").GetString());
        Assert.Equal("DESC", sent.GetProperty("sortorder").GetString());
        Assert.Equal(101, sent.GetProperty("limit").GetInt32());
        Assert.False(sent.GetProperty("suppressed").GetBoolean());
        foreach (var absent in new[] { "acknowledged", "severities", "time_from", "hostids", "groupids" })
            Assert.False(sent.TryGetProperty(absent, out _), absent);
    }

    [Fact]
    public async Task Problem_filters_run_in_zabbix()
    {
        var zabbix = new FakeZabbix("7.0.5");
        var before = DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeSeconds();

        await GetProblems(zabbix, severity: 4, acknowledged: false, suppressed: true, hours: 6, max: 5000);

        var sent = zabbix.To("problem.get").Single().Params;
        Assert.Equal(["4", "5"], Strings(sent.GetProperty("severities")));
        Assert.False(sent.GetProperty("acknowledged").GetBoolean());
        Assert.False(sent.TryGetProperty("suppressed", out _));
        Assert.InRange(sent.GetProperty("time_from").GetInt64(), before, before + 60);
        Assert.Equal(ZabbixTools.MaxProblemsCeiling + 1, sent.GetProperty("limit").GetInt32());
        // Nothing found, so there is no trigger to resolve.
        Assert.Empty(zabbix.To("trigger.get"));
    }

    [Fact]
    public async Task Every_severity_has_its_zabbix_name()
    {
        var zabbix = new FakeZabbix("7.0.5").On("problem.get", Problems(6)).On("trigger.get", TriggersFor);

        Assert.Equal(Severities, (await GetProblems(zabbix)).Problems.Select(p => p.Severity));
    }

    [Fact]
    public async Task Hosts_are_resolved_in_one_call_and_truncation_is_reported()
    {
        var zabbix = new FakeZabbix("7.0.5").On("problem.get", Problems(4)).On("trigger.get", TriggersFor);

        var result = await GetProblems(zabbix, max: 3);

        Assert.True(result.Truncated);
        Assert.Equal(["1000", "999", "998"], result.Problems.Select(p => p.EventId));
        Assert.Equal(["0", "1", "2"], Strings(Assert.Single(zabbix.To("trigger.get")).Params.GetProperty("triggerids")));
    }

    [Fact]
    public async Task Problems_of_disabled_hosts_are_counted_not_listed()
    {
        var zabbix = new FakeZabbix("7.0.5").On("problem.get", Problems(3)).On("trigger.get", $"[{Trigger("1")}]");

        var result = await GetProblems(zabbix);

        Assert.Equal("ok", result.Status);
        Assert.Equal(["p1"], result.Problems.Select(p => p.Name));
        Assert.Equal(2, result.HiddenInactive);
        Assert.True(zabbix.To("trigger.get").Single().Params.GetProperty("monitored").GetBoolean());
    }

    /// <summary>Applies limit and eventid_till as problem.get does. The event ids count down from 1000.</summary>
    private static string Page(int count, JsonElement parameters)
    {
        var till = parameters.TryGetProperty("eventid_till", out var last) ? int.Parse(last.GetString()!, CultureInfo.InvariantCulture) : int.MaxValue;
        return "[" + string.Join(",", JsonDocument.Parse(Problems(count)).RootElement.EnumerateArray()
            .Where(e => int.Parse(e.GetProperty("eventid").GetString()!, CultureInfo.InvariantCulture) <= till)
            .Take(parameters.GetProperty("limit").GetInt32())) + "]";
    }

    private static string Monitored(JsonElement parameters, params string[] ids)
        => "[" + string.Join(",", Strings(parameters.GetProperty("triggerids")).Intersect(ids).Select(id => Trigger(id))) + "]";

    [Fact]
    public async Task Problems_of_disabled_hosts_do_not_use_up_the_limit()
    {
        var zabbix = new FakeZabbix("7.0.5").On("problem.get", p => Page(9, p)).On("trigger.get", p => Monitored(p, "5", "7", "8"));

        var result = await GetProblems(zabbix, max: 2);

        Assert.Equal(("ok", true), (result.Status, result.Truncated));
        Assert.Equal(["p5", "p7"], result.Problems.Select(p => p.Name));
        Assert.Equal(6, result.HiddenInactive);
        // The second request starts at the first problem that was not looked at yet.
        Assert.Equal("998", zabbix.To("problem.get").ElementAt(1).Params.GetProperty("eventid_till").GetString());
        Assert.Equal(2, zabbix.To("problem.get").Count());
    }

    [Fact]
    public async Task Giving_up_among_disabled_hosts_is_partial()
    {
        var zabbix = new FakeZabbix("7.0.5").On("trigger.get", "[]").On("problem.get", p => "[" + string.Join(",",
            Enumerable.Repeat("""{"eventid":"7","objectid":"1","clock":"1472457242","name":"p","severity":"1"}""", p.GetProperty("limit").GetInt32())) + "]");

        var result = await GetProblems(zabbix, max: 5);

        Assert.Equal(("partial", true), (result.Status, result.Truncated));
        Assert.Contains("disabled", result.Error);
        Assert.Equal(ZabbixTools.MaxProblemPages, zabbix.To("problem.get").Count());
    }

    [Fact]
    public async Task A_failed_further_request_keeps_the_problems_found_so_far()
    {
        var zabbix = new FakeZabbix("7.0.5").On("trigger.get", p => Monitored(p, "1")).On("problem.get", p => p.TryGetProperty("eventid_till", out _)
            ? new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" }
            : FakeZabbix.Rpc($"\"result\":{Page(9, p)}"));

        var result = await GetProblems(zabbix, max: 2);

        Assert.Equal(("partial", true), (result.Status, result.Truncated));
        Assert.Contains("No response within 30 s", result.Error);
        Assert.Equal(["p1"], result.Problems.Select(p => p.Name));
    }

    [Fact]
    public async Task Problems_survive_a_failed_host_lookup_as_partial()
    {
        var zabbix = new FakeZabbix("7.0.5").On("problem.get", OneProblem)
            .On("trigger.get", _ => FakeZabbix.RpcError("No permissions to call \"trigger.get\"."));

        var result = await GetProblems(zabbix);

        Assert.Equal("partial", result.Status);
        Assert.Contains("trigger.get", result.Error);
        Assert.Empty(Assert.Single(result.Problems).Hosts);
        Assert.Equal(0, result.HiddenInactive);
    }

    [Theory]
    [InlineData(ServerCallStatus.Unreachable, "unreachable")]
    [InlineData(ServerCallStatus.Error, "error")]
    public async Task Transport_failures_become_the_status(ServerCallStatus status, string expected)
    {
        var zabbix = new FakeZabbix("7.0.5").On("problem.get", _ => new JsonApiResult { Status = status, Error = "why" });

        var result = await GetProblems(zabbix);

        Assert.Equal(expected, result.Status);
        Assert.Equal("why", result.Error);
    }

    [Fact]
    public async Task An_exact_host_name_wins_over_longer_names()
    {
        var zabbix = new FakeZabbix("7.0.5").On("host.get", """[{"hostid":"1","host":"srv1","name":"srv1"}]""");

        await GetProblems(zabbix, host: " srv1 ");

        var lookup = Assert.Single(zabbix.To("host.get")).Params;
        Assert.Equal("srv1", lookup.GetProperty("filter").GetProperty("host").GetString());
        Assert.True(lookup.GetProperty("searchByAny").GetBoolean());
        Assert.Equal(["1"], Strings(zabbix.To("problem.get").Single().Params.GetProperty("hostids")));
    }

    [Fact]
    public async Task A_complete_address_never_matches_a_longer_one()
    {
        // 192.0.2.5 is a part of 192.0.2.50; the answer would describe another machine.
        var zabbix = new FakeZabbix("7.0.5").On("host.get", p => p.TryGetProperty("filter", out _)
            ? "[]" : """[{"hostid":"50","host":"web50","name":"web50"}]""");

        var error = await Assert.ThrowsAsync<McpException>(() => GetProblems(zabbix, host: "192.0.2.5"));
        Assert.DoesNotContain("shorter", error.Message, StringComparison.Ordinal);
        Assert.Equal(["host", "name", "dns", "ip"],
            Assert.Single(zabbix.To("host.get")).Params.GetProperty("filter").EnumerateObject().Select(p => p.Name));

        // An incomplete address can only mean "part of".
        await GetProblems(zabbix, host: "192.0.2");
        Assert.Equal(["50"], Strings(zabbix.To("problem.get").Single().Params.GetProperty("hostids")));
    }

    [Fact]
    public async Task An_exact_address_selects_its_host_but_a_host_name_goes_first()
    {
        var zabbix = new FakeZabbix("7.0.5").On("host.get", """[{"hostid":"1","host":"web5","name":"Web 5"}]""");
        await GetProblems(zabbix, host: "192.0.2.5");
        Assert.Equal(["1"], Strings(zabbix.To("problem.get").Single().Params.GetProperty("hostids")));

        // The second host was found by its DNS name only.
        zabbix.On("host.get", """[{"hostid":"1","host":"srv1","name":"srv1"},{"hostid":"2","host":"srv1-snmp","name":"srv1-snmp"}]""");
        await GetProblems(zabbix, host: "srv1");
        Assert.Equal(["1"], Strings(zabbix.To("problem.get").Last().Params.GetProperty("hostids")));
    }

    [Fact]
    public async Task A_partial_host_name_selects_every_match()
    {
        var zabbix = new FakeZabbix("7.0.5").On("host.get", p => p.TryGetProperty("filter", out _)
            ? "[]" : """[{"hostid":"1","host":"web1","name":"web1"},{"hostid":"2","host":"web2","name":"web2"}]""");

        await GetProblems(zabbix, host: "web");

        var search = zabbix.To("host.get").Last().Params.GetProperty("search");
        Assert.Equal(["host", "name", "dns", "ip"], search.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["1", "2"], Strings(zabbix.To("problem.get").Single().Params.GetProperty("hostids")));
    }

    [Fact]
    public async Task An_exact_group_includes_its_subgroups_but_not_its_neighbours()
    {
        var zabbix = new FakeZabbix("7.0.5").On("hostgroup.get",
            """[{"groupid":"1","name":"Linux"},{"groupid":"2","name":"Linux servers"},{"groupid":"3","name":"Linux/Web"}]""");

        await GetProblems(zabbix, group: "linux");

        Assert.Equal(["1", "3"], Strings(zabbix.To("problem.get").Single().Params.GetProperty("groupids")));

        await GetHosts(zabbix, group: "linux");
        Assert.Equal(["1", "3"], Strings(zabbix.To("host.get").Single().Params.GetProperty("groupids")));
    }

    [Fact]
    public async Task Bad_problem_filters_are_refused_with_a_reason()
    {
        var zabbix = new FakeZabbix("7.0.5");

        Assert.Contains("min_severity", (await Assert.ThrowsAsync<McpException>(() => GetProblems(zabbix, severity: 6))).Message);
        Assert.Contains("No Zabbix host matches 'nope'", (await Assert.ThrowsAsync<McpException>(() => GetProblems(zabbix, host: "nope"))).Message);
        Assert.Contains("No Zabbix host group matches 'nope'", (await Assert.ThrowsAsync<McpException>(() => GetProblems(zabbix, group: "nope"))).Message);
        Assert.Empty(zabbix.To("problem.get"));
    }

    [Fact]
    public async Task A_host_filter_that_matches_too_much_is_refused()
    {
        var hosts = "[" + string.Join(",", Enumerable.Range(0, 201).Select(i => $$"""{"hostid":"{{i}}","host":"a{{i}}","name":"a{{i}}"}""")) + "]";
        var zabbix = new FakeZabbix("7.0.5").On("host.get", hosts);

        Assert.Contains("more than 200", (await Assert.ThrowsAsync<McpException>(() => GetProblems(zabbix, host: "a"))).Message);
    }

    // --- get_zabbix_problem_detail ---

    private static FakeZabbix DetailFake(string version, string recoveryId = "0") => new FakeZabbix(version)
        .On("event.get", p => p.GetProperty("eventids")[0].GetString() == "1245463"
            ? $$"""
                [{"eventid":"1245463","objectid":"15112","clock":"1472457242","name":"Service httpd is down","severity":"4",
                  "acknowledged":"1","suppressed":"1","opdata":"","r_eventid":"{{recoveryId}}",
                  "hosts":[{"hostid":"10084","name":"lnx01","maintenance_status":"0"}],
                  "tags":[{"tag":"service","value":"httpd"}],
                  "suppression_data":[{"suppress_until":"1472511600"}],
                  "acknowledges":[
                    {"clock":"1472457300","username":"operator","action":"14","message":"looking into it","new_severity":"5"},
                    {"clock":"1472457290","action":"32","message":"","new_severity":"0"}]}]
                """
            : """[{"eventid":"1245468","clock":"1472457842"}]""")
        .On("trigger.get", p => p.TryGetProperty("expandExpression", out _)
            ? """
                [{"triggerid":"15112","expression":"last(/lnx01/mysql.ping[tcp://db01,monitor,Placeholder1])=0 and last(/lnx01/proc.num[httpd])<5",
                  "recovery_expression":"","comments":"Restart httpd.","error":"","dependencies":[{"triggerid":"900"}]}]
                """
            : """[{"triggerid":"900","description":"db01 is down","priority":"5","value":"1","hosts":[{"hostid":"2","name":"db01"}]}]""")
        .On("item.get", """
            [{"itemid":"1","name":"MySQL ping","key_":"mysql.ping[tcp://db01,monitor,Placeholder1]","units":"","value_type":"3","history":"7d",
              "trends":"365d","state":"1","error":"Cannot connect","lastvalue":"0","lastclock":"0","hosts":[{"hostid":"10084","name":"lnx01"}]},
             {"itemid":"2","name":"Number of {$P}","name_resolved":"Number of httpd","key_":"proc.num[httpd]","units":"","value_type":"3","history":"7d",
              "trends":"365d","state":"0","error":"","lastvalue":"0","lastclock":"1472457240","hosts":[{"hostid":"10084","name":"lnx01"}]}]
            """);

    [Theory]
    [InlineData("6.0.40", "select_acknowledges")]
    [InlineData("6.4.21", "select_acknowledges")]
    [InlineData("7.0.5", "selectAcknowledges")]
    [InlineData("8.0.0", "selectAcknowledges")]
    public async Task Detail_joins_condition_items_dependencies_and_updates(string version, string acknowledges)
    {
        var zabbix = DetailFake(version);

        var result = await GetDetail(zabbix, " 1245463 ");

        Assert.Equal("ok", result.Status);
        Assert.False(result.Truncated);
        var problem = result.Problem!;
        Assert.True(problem.Open);
        Assert.Null(problem.ResolvedAt);
        Assert.Equal("high", problem.Severity);
        Assert.Equal(new DateTimeOffset(2016, 8, 29, 23, 0, 0, TimeSpan.Zero), problem.SuppressedUntil);
        Assert.Equal("last(/lnx01/mysql.ping[...])=0 and last(/lnx01/proc.num[httpd])<5", problem.Expression);
        Assert.Null(problem.RecoveryExpression);
        Assert.Equal("Restart httpd.", problem.Description);

        var upstream = Assert.Single(problem.DependsOn);
        Assert.Equal(("db01 is down", true, "disaster"), (upstream.Name, upstream.InProblem, upstream.Severity));
        Assert.Equal(["db01"], upstream.Hosts);

        Assert.Equal(["mysql.ping[...]", "proc.num[httpd]"], problem.Items.Select(i => i.Key));
        // Only 7.0 and later resolve macros in item names.
        Assert.Equal(version[0] == '6' ? "Number of {$P}" : "Number of httpd", problem.Items[1].Name);
        // "0" at time 0 is how Zabbix says "no value"; reading it as zero would be a wrong finding.
        Assert.Null(problem.Items[0].LastValue);
        Assert.True(problem.Items[0].Unsupported);
        Assert.Equal("Cannot connect", problem.Items[0].Error);
        Assert.Equal("0", problem.Items[1].LastValue);

        Assert.Equal(["acknowledged", "commented", "severity changed"], problem.Updates[0].Actions);
        Assert.Equal(("operator", "looking into it", "disaster"), (problem.Updates[0].User, problem.Updates[0].Message, problem.Updates[0].NewSeverity));
        Assert.Equal(["suppressed"], problem.Updates[1].Actions);
        Assert.Null(problem.Updates[1].User);
        Assert.Null(problem.Updates[1].NewSeverity);

        Assert.True(zabbix.To("event.get").Single().Params.TryGetProperty(acknowledges, out _));
        Assert.DoesNotContain("Placeholder1", JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task A_disabled_trigger_is_no_dependency()
    {
        var zabbix = DetailFake("7.0.5");
        zabbix.On("trigger.get", p => p.TryGetProperty("monitored", out _) ? "[]"
            : p.TryGetProperty("expandExpression", out _) ? """[{"triggerid":"15112","expression":"1","dependencies":[{"triggerid":"900"}]}]"""
            : """[{"triggerid":"900","description":"old switch is down","priority":"5","value":"1"}]""");

        var result = await GetDetail(zabbix);

        Assert.Equal("ok", result.Status);
        Assert.Empty(result.Problem!.DependsOn);
        // The problem itself is still explained when its own host was disabled since.
        Assert.Equal("1", result.Problem.Expression);
    }

    /// <summary>Zabbix 8.0 records what a maintenance window did in the same list. An entry without an action would tell nothing.</summary>
    [Theory]
    [InlineData(512, "suppressed by maintenance")]
    [InlineData(1024, "unsuppressed by maintenance")]
    [InlineData(2048, "changed by event processing")]
    public async Task Updates_made_by_the_server_itself_are_named(int action, string expected)
    {
        var zabbix = new FakeZabbix("8.0.0").On("event.get", $$"""
            [{"eventid":"1245463","objectid":"1","clock":"1472457242","name":"n","severity":"4","suppressed":"1","r_eventid":"0",
              "acknowledges":[{"clock":"1472457300","action":"{{action}}","message":"","new_severity":"0"}]}]
            """);

        var update = Assert.Single((await GetDetail(zabbix)).Problem!.Updates);

        Assert.Equal([expected], update.Actions);
        Assert.Null(update.User);
    }

    /// <summary>Zabbix quotes the item key in its evaluation errors, with all parameters.</summary>
    [Fact]
    public async Task Errors_hide_the_same_key_parameters_as_the_expression()
    {
        const string Error = "Cannot evaluate function last(/lnx01/mysql.ping[\\\"tcp://db01\\\",monitor,Placeholder1]): item is not supported.";
        const string Shown = "Cannot evaluate function last(/lnx01/mysql.ping[...]): item is not supported.";
        var zabbix = DetailFake("6.0.40")
            .On("trigger.get", $$"""[{"triggerid":"15112","expression":"1","error":"Cannot evaluate expression: {{Error}}","dependencies":[]}]""")
            .On("item.get", $$"""[{"itemid":"1","name":"calculated","key_":"calc","value_type":"0","state":"1","error":"{{Error}}"}]""")
            .On("host.get", """[{"hostid":"1","host":"lnx01","name":"lnx01"}]""");

        var problem = (await GetDetail(zabbix)).Problem!;
        var metrics = await ZabbixMetricsTool.GetZabbixMetrics(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, "lnx01");

        Assert.Equal("Cannot evaluate expression: " + Shown, problem.TriggerError);
        Assert.Equal(Shown, Assert.Single(problem.Items).Error);
        Assert.Equal(Shown, Assert.Single(metrics.Series).Error);
    }

    [Theory]
    [InlineData("1472457242", "1472511600", false)]
    [InlineData("0", "1472511600", true)]
    [InlineData("0", "0", true)]
    public async Task A_suppression_without_end_is_not_hidden_by_one_that_ends(string first, string second, bool indefinitely)
    {
        var zabbix = new FakeZabbix("7.0.5").On("event.get", $$"""
            [{"eventid":"1245463","objectid":"1","clock":"1472457242","name":"n","severity":"4","suppressed":"1","r_eventid":"0",
              "suppression_data":[{"suppress_until":"{{first}}"},{"suppress_until":"{{second}}"}]}]
            """);

        var problem = (await GetDetail(zabbix)).Problem!;

        Assert.Equal(indefinitely, problem.SuppressedIndefinitely);
        Assert.Equal(indefinitely ? null : new DateTimeOffset(2016, 8, 29, 23, 0, 0, TimeSpan.Zero), problem.SuppressedUntil);
    }

    [Fact]
    public async Task A_resolved_problem_carries_its_recovery_time()
    {
        var result = await GetDetail(DetailFake("7.0.5", recoveryId: "1245468"));

        Assert.False(result.Problem!.Open);
        Assert.Equal(new DateTimeOffset(2016, 8, 29, 8, 4, 2, TimeSpan.Zero), result.Problem.ResolvedAt);
    }

    [Fact]
    public async Task An_unknown_event_is_notfound_and_a_bad_id_is_refused()
    {
        var zabbix = new FakeZabbix("7.0.5");

        Assert.Equal("notfound", (await GetDetail(zabbix)).Status);
        foreach (var bad in new[] { "", "12a", "-5", "1;2" })
            await Assert.ThrowsAsync<McpException>(() => GetDetail(zabbix, bad));
        Assert.Single(zabbix.To("event.get"));
    }

    [Fact]
    public async Task A_failure_after_the_event_is_partial_and_stops_further_calls()
    {
        var zabbix = DetailFake("7.0.5", recoveryId: "1245468")
            .On("trigger.get", _ => new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" });

        var result = await GetDetail(zabbix);

        Assert.Equal("partial", result.Status);
        Assert.Contains("No response within 30 s", result.Error);
        Assert.Equal("Service httpd is down", result.Problem!.Name);
        // Known from the event alone, so it must not turn into "open" because the time is missing.
        Assert.False(result.Problem.Open);
        Assert.Empty(zabbix.To("item.get"));
    }

    [Fact]
    public async Task Long_texts_and_lists_in_the_detail_are_cut()
    {
        var items = "[" + string.Join(",", Enumerable.Range(0, 21).Select(i =>
            $$"""{"itemid":"{{i}}","name":"i{{i}}","key_":"k","value_type":"4","state":"0","lastvalue":"{{new string('v', 900)}}","lastclock":"1472457240"}""")) + "]";
        var zabbix = DetailFake("7.0.5").On("item.get", items).On("trigger.get", $$"""
            [{"triggerid":"15112","expression":"{{new string('e', 5000)}}","comments":"{{new string('c', 5000)}}","dependencies":[]}]
            """);

        var result = await GetDetail(zabbix);

        Assert.True(result.Truncated);
        Assert.Equal(ZabbixTools.MaxDetailRows, result.Problem!.Items.Count);
        Assert.All(result.Problem.Items, i => Assert.Equal(ZabbixTools.MaxValueLength, i.LastValue!.Length));
        Assert.Equal(ZabbixTools.MaxCommentLength, result.Problem.Description!.Length);
        Assert.Equal(ZabbixTools.MaxExpressionLength, result.Problem.Expression!.Length);
    }

    // --- get_zabbix_hosts ---

    private static string Host(string groupsProperty, string extra = "") => $$"""
        [{"hostid":"10084","host":"lnx01","name":"Linux 01","status":"0","maintenance_status":"1","maintenance_type":"1","maintenance_from":"1472457242"{{extra}},
          "interfaces":[
            {"interfaceid":"1","type":"1","useip":"1","ip":"192.0.2.10","dns":"","port":"10050","available":"2","error":"Get value from agent failed: timed out","errors_from":"1472457242"},
            {"interfaceid":"2","type":"2","useip":"0","ip":"","dns":"lnx01.contoso.local","port":"161","available":"1","error":"","errors_from":"0"}],
          "{{groupsProperty}}":[{"groupid":"2","name":"Linux servers"}],
          "parentTemplates":[{"templateid":"3","name":"Linux by Zabbix agent"}]}]
        """;

    [Theory]
    [InlineData("6.0.40", "selectGroups", "groups", "")]
    [InlineData("6.2.9", "selectHostGroups", "hostgroups", ",\"active_available\":\"1\"")]
    [InlineData("7.4.0", "selectHostGroups", "hostgroups", ",\"active_available\":\"1\"")]
    public async Task Hosts_report_availability_per_interface(string version, string select, string groups, string extra)
    {
        var zabbix = new FakeZabbix(version).On("host.get", Host(groups, extra))
            .On("item.get", """[{"itemid":"1","hostid":"10084"},{"itemid":"2","hostid":"10084"}]""");

        var result = await GetHosts(zabbix, name: "lnx");

        Assert.Equal("ok", result.Status);
        var host = Assert.Single(result.Hosts);
        Assert.Equal(("lnx01", "Linux 01", true), (host.Host, host.Name, host.Enabled));
        Assert.True(host.InMaintenance);
        Assert.True(host.MaintenanceStopsCollection);
        Assert.Equal(new DateTimeOffset(2016, 8, 29, 7, 54, 2, TimeSpan.Zero), host.MaintenanceSince);
        Assert.Equal(extra.Length == 0 ? null : "available", host.ActiveAgent);
        Assert.Equal(["Linux servers"], host.Groups);
        Assert.Equal(["Linux by Zabbix agent"], host.Templates);
        Assert.Equal(2, host.UnsupportedItems);

        Assert.Equal(("agent", "192.0.2.10:10050", "unavailable"), (host.Interfaces[0].Type, host.Interfaces[0].Address, host.Interfaces[0].Availability));
        Assert.Contains("timed out", host.Interfaces[0].Error);
        Assert.NotNull(host.Interfaces[0].UnavailableSince);
        Assert.Equal(("snmp", "lnx01.contoso.local:161", "available"), (host.Interfaces[1].Type, host.Interfaces[1].Address, host.Interfaces[1].Availability));
        Assert.Null(host.Interfaces[1].UnavailableSince);

        var sent = zabbix.To("host.get").Single().Params;
        Assert.True(sent.TryGetProperty(select, out _));
        Assert.Equal(extra.Length > 0, Strings(sent.GetProperty("output")).Contains("active_available"));
        Assert.False(sent.TryGetProperty("monitored_hosts", out _));
        var counted = zabbix.To("item.get").Single().Params;
        Assert.Equal(1, counted.GetProperty("filter").GetProperty("state").GetInt32());
        Assert.Equal(["10084"], Strings(counted.GetProperty("hostids")));
    }

    [Theory]
    [InlineData("6.0.40", new[] { "available" })]
    [InlineData("7.0.5", new[] { "available", "active_available" })]
    public async Task Only_unavailable_is_filtered_by_zabbix_and_skips_disabled_hosts(string version, string[] fields)
    {
        var zabbix = new FakeZabbix(version);

        var result = await GetHosts(zabbix, unavailable: true, max: 7);

        Assert.Empty(result.Hosts);
        var sent = zabbix.To("host.get").Single().Params;
        Assert.Equal(fields, sent.GetProperty("filter").EnumerateObject().Select(p => p.Name));
        Assert.All(sent.GetProperty("filter").EnumerateObject(), p => Assert.Equal(2, p.Value.GetInt32()));
        Assert.True(sent.GetProperty("searchByAny").GetBoolean());
        Assert.True(sent.GetProperty("monitored_hosts").GetBoolean());
        Assert.Equal(8, sent.GetProperty("limit").GetInt32());
        Assert.Empty(zabbix.To("item.get"));
    }

    [Fact]
    public async Task Missing_unsupported_counts_are_null_not_zero()
    {
        var zabbix = new FakeZabbix("7.0.5").On("host.get", Host("hostgroups"))
            .On("item.get", _ => FakeZabbix.RpcError("No permissions to call \"item.get\"."));

        var result = await GetHosts(zabbix);

        Assert.Equal("partial", result.Status);
        Assert.Null(Assert.Single(result.Hosts).UnsupportedItems);
        Assert.Equal(0, Assert.Single((await GetHosts(zabbix.On("item.get", "[]"))).Hosts).UnsupportedItems);
    }

    /// <summary>Zabbix does not say that it left templates out. ZabbixHostTests in the API tests shows that it does.</summary>
    [Theory]
    [InlineData("6.0.40", "groups")]
    [InlineData("8.0.0", "hostgroups")]
    public async Task A_host_without_templates_comes_with_the_possible_reason(string version, string groups)
    {
        var all = Host(groups);
        var none = all.Replace("""{"templateid":"3","name":"Linux by Zabbix agent"}""", "", StringComparison.Ordinal);
        var mixed = $"[{all.Trim()[1..^1]},{none.Trim()[1..^1]}]";

        Assert.Empty((await GetHosts(new FakeZabbix(version).On("host.get", all))).Notes);
        Assert.Empty((await GetHosts(new FakeZabbix(version))).Notes);
        foreach (var answer in new[] { none, mixed })
        {
            var result = await GetHosts(new FakeZabbix(version).On("host.get", answer));
            Assert.Equal("ok", result.Status);
            Assert.Empty(result.Hosts[^1].Templates);
            Assert.Contains("may not read", Assert.Single(result.Notes));
        }
    }

    [Fact]
    public async Task Host_list_is_capped()
    {
        var hosts = "[" + string.Join(",", Enumerable.Range(0, 3).Select(i => $$"""{"hostid":"{{i}}","host":"h{{i}}","name":"h{{i}}","status":"1"}""")) + "]";

        var result = await GetHosts(new FakeZabbix("7.0.5").On("host.get", hosts), max: 2);

        Assert.True(result.Truncated);
        Assert.Equal(["h0", "h1"], result.Hosts.Select(h => h.Host));
        Assert.All(result.Hosts, h => Assert.False(h.Enabled));
    }

    // --- all tools ---

    /// <summary>
    /// Fields that hold credentials, scripts or macros in the host, interface and item objects,
    /// plus the "extend" that would return all of them.
    /// </summary>
    [Theory]
    [InlineData("6.0.40")]
    [InlineData("8.0.0")]
    public async Task No_request_asks_for_a_field_that_can_hold_a_secret(string version)
    {
        var zabbix = DetailFake(version).On("problem.get", OneProblem)
            .On("host.get", """[{"hostid":"10084","host":"lnx01","name":"lnx01"}]""")
            .On("hostgroup.get", """[{"groupid":"1","name":"Linux"}]""");

        await GetProblems(zabbix, "lnx01", "Linux");
        await GetDetail(zabbix);
        await GetHosts(zabbix, "lnx01", "Linux", unavailable: true);
        await ZabbixMetricsTool.GetZabbixMetrics(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, "lnx01", "cpu");

        string[] forbidden =
        [
            "extend", "details", "community", "authpassphrase", "privpassphrase", "securityname", "ipmi_username", "ipmi_password",
            "password", "params", "parameters", "posts", "headers", "query_fields", "url", "http_proxy", "ssl_key_password",
            "privatekey", "selectMacros", "selectInventory", "selectPreprocessing", "macros", "tls_psk", "tls_psk_identity", "jmx_endpoint",
        ];
        Assert.All(zabbix.Requests, r =>
        {
            var text = r.Params.GetRawText();
            Assert.All(forbidden, field => Assert.DoesNotContain($"\"{field}\"", text));
            // Without an explicit list the API returns every field.
            Assert.True(r.Method == "apiinfo.version" || r.Params.TryGetProperty("output", out _), r.Method);
        });
    }

    /// <summary>The log is the record of what was asked. The text reaches it twice: from the tool and from the SDK, which logs exception messages.</summary>
    [Theory]
    [InlineData("x\n2026-01-01 10:00:00.000 +00:00 [INF] get_zabbix_hosts name=forged")]
    [InlineData("x\u2028y")]
    [InlineData("x\u001b[2Ky")]
    [InlineData(null)]
    public async Task Text_that_could_forge_a_log_entry_is_refused(string? text)
    {
        text ??= new string('x', ZabbixTools.MaxArgumentLength + 1);
        var zabbix = new FakeZabbix("7.0.5");

        Func<Task>[] calls =
        [
            () => GetProblems(zabbix, host: text), () => GetProblems(zabbix, group: text),
            () => GetHosts(zabbix, name: text), () => GetHosts(zabbix, group: text),
            () => ZabbixMetricsTool.GetZabbixMetrics(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, text),
            () => ZabbixMetricsTool.GetZabbixMetrics(zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, "srv1", text),
        ];

        foreach (var call in calls)
            Assert.DoesNotContain(text, (await Assert.ThrowsAsync<McpException>(call)).Message, StringComparison.Ordinal);
        Assert.Empty(zabbix.Requests);
    }

    [Fact]
    public async Task Unconfigured_tools_say_which_setting_is_missing()
    {
        var zabbix = new FakeZabbix("7.0.5");
        var empty = Options.Create(new ZabbixOptions());

        var error = await Assert.ThrowsAsync<McpException>(() => ZabbixTools.GetZabbixHosts(zabbix.Api, empty, NullLoggerFactory.Instance));

        Assert.Contains("Zabbix:Url", error.Message);
        Assert.Empty(zabbix.Requests);
    }

    [Fact]
    public void Every_tool_is_declared_read_only()
    {
        var tools = new[] { typeof(ZabbixTools), typeof(ZabbixMetricsTool) }
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()).OfType<McpServerToolAttribute>().ToList();

        Assert.Equal(["get_zabbix_hosts", "get_zabbix_metrics", "get_zabbix_problem_detail", "get_zabbix_problems"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, t => Assert.True(t.ReadOnly));
    }
}
