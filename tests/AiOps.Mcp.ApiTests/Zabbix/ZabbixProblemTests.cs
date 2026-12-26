using ModelContextProtocol;

namespace AiOps.Mcp.ApiTests.Zabbix;

[Collection(ZabbixCollection.Name)]
public class ZabbixProblemTests(ZabbixServer server)
{
    private const string Disk = "Disk full on API Test 1";

    [SkippableFact]
    public async Task Problems_come_newest_first_with_host_severity_and_operational_data()
    {
        server.Require(Preparation.Problems, Preparation.Updates);

        var result = await server.ProblemsAsync();

        Check.Equal("ok", result.Status, result);
        var ids = result.Problems.Select(p => ulong.Parse(p.EventId)).ToList();
        Check.That(ids.SequenceEqual(ids.OrderDescending()), result);
        string[] expected = ["Downstream down", "Upstream down", Disk, "Login fails", "Switch down", "Port down", "Alarm on 5", "Alarm on 50"];
        Check.That(expected.All(name => result.Problems.Count(p => p.Name == name) == 1), result, "each of " + string.Join(", ", expected));

        var disk = Check.One(result.Problems, p => p.Name == Disk, result);
        Check.Equal(server.EventId("disk"), disk.EventId, result);
        Check.List(["API Test 1"], disk.Hosts, result);
        Check.Equal("disaster", disk.Severity, result); // raised by the update, was "high"
        Check.List(["scope:capacity"], disk.Tags, result);
        Check.That(disk.OperationalData?.StartsWith("Current: 95.3", StringComparison.Ordinal) == true, result);
        Check.That(disk.Acknowledged && !disk.Suppressed && !disk.InMaintenance, result);
        Check.That(disk.Since >= server.StartedAt.AddMinutes(-1) && disk.Since <= DateTimeOffset.UtcNow.AddMinutes(1), result);
        Check.Equal("average", Check.One(result.Problems, p => p.Name == "Login fails", result).Severity, result);
        Check.That(result.Problems.All(p => p.Name != "Batch job failed"), result, "no resolved problem");
    }

    [SkippableFact]
    public async Task Problems_of_a_host_the_account_may_not_read_do_not_show()
    {
        server.Require(Preparation.Problems);

        var result = await server.ProblemsAsync(suppressed: true);
        var hosts = await server.HostsAsync();

        Check.That(!ToolResult.Text(result).Contains("oncealed", StringComparison.Ordinal), result);
        Check.That(!ToolResult.Text(hosts).Contains("oncealed", StringComparison.Ordinal), hosts);
        Check.That(hosts.Hosts.All(h => h.Host != "Zabbix server"), hosts);
        Assert.Contains("No Zabbix host matches", (await Assert.ThrowsAsync<McpException>(() => server.ProblemsAsync(ZabbixServer.HiddenHost))).Message);
        Check.Equal("notfound", (await server.DetailAsync(server.EventId("concealed"))).Status, null);
    }

    [SkippableFact]
    public async Task Problems_of_a_disabled_host_do_not_use_up_the_list()
    {
        // Without the maintenance its problem would be the newest one that shows.
        server.Require(Preparation.Problems, Preparation.Maintenance);

        var result = await server.ProblemsAsync(group: "ApiTest-Other", max: 1);

        Check.Equal(1, result.Problems.Count, result);
        Check.That(result.Problems[0].Name.StartsWith("Alarm on 5", StringComparison.Ordinal), result);
        Check.That(result.HiddenInactive >= 1, result);
        Check.That(result.Truncated, result);
    }

    [SkippableFact]
    public async Task A_list_that_is_cut_says_so()
    {
        server.Require(Preparation.Problems);

        var result = await server.ProblemsAsync(host: "apitest-srv1", max: 2);

        Check.Equal(2, result.Problems.Count, result);
        Check.That(result.Truncated, result);
    }

    [SkippableFact]
    public async Task Suppressed_problems_only_show_when_asked_for()
    {
        server.Require(Preparation.Maintenance, Preparation.Suppression);
        string[] suppressed = server.Version >= new Version(6, 2)
            ? ["Alarm during maintenance", "Held without an end", "Held for two hours"] : ["Alarm during maintenance"];

        var usual = await server.ProblemsAsync();
        var all = await server.ProblemsAsync(suppressed: true);

        Check.That(usual.Problems.All(p => !p.Suppressed && !suppressed.Contains(p.Name)), usual);
        Check.That(suppressed.All(name => all.Problems.Any(p => p.Name == name && p.Suppressed)), all);
        Check.That(Check.One(all.Problems, p => p.Name == "Alarm during maintenance", all).InMaintenance, all);
    }

    [SkippableFact]
    public async Task Filters_reach_the_server()
    {
        server.Require(Preparation.Problems, Preparation.Updates);

        var open = await server.ProblemsAsync(acknowledged: false);
        Check.That(open.Problems.Count > 0 && open.Problems.All(p => p.Name != Disk), open);

        var severe = await server.ProblemsAsync(minSeverity: 4);
        Check.List([Disk, "Upstream down"], severe.Problems.Select(p => p.Name).Order(StringComparer.Ordinal), severe);

        var all = await server.ProblemsAsync();
        var recent = await server.ProblemsAsync(hours: 1);
        Check.List(all.Problems.Select(p => p.Name), recent.Problems.Select(p => p.Name), recent);
    }

    [SkippableTheory]
    [InlineData("apitest-srv1")]
    [InlineData("APITEST-SRV1")]
    [InlineData("API Test 1")]
    public async Task An_exact_name_selects_only_that_host(string host)
    {
        server.Require(Preparation.Problems);

        var result = await server.ProblemsAsync(host);

        Check.That(result.Problems.Count > 0 && result.Problems.All(p => p.Hosts is ["API Test 1"]), result);
    }

    [SkippableFact]
    public async Task Part_of_a_name_selects_every_host_that_contains_it()
    {
        server.Require(Preparation.Problems);

        var result = await server.ProblemsAsync("test 1");

        Check.List(["API Test 1", "API Test 10"], result.Problems.SelectMany(p => p.Hosts).Distinct().Order(StringComparer.Ordinal), result);
    }

    [SkippableFact]
    public async Task An_address_never_selects_a_longer_one()
    {
        server.Require(Preparation.Problems);

        var result = await server.ProblemsAsync("192.0.2.5");
        var unknown = await Assert.ThrowsAsync<McpException>(() => server.ProblemsAsync("192.0.2.7"));

        Check.List(["Alarm on 5"], result.Problems.Select(p => p.Name), result);
        Assert.Contains("Try the host name", unknown.Message);
    }

    [SkippableTheory]
    [InlineData("apitest-*")]
    [InlineData("apitest_srv1")]
    [InlineData("apitest%")]
    public async Task Characters_with_a_meaning_in_a_search_are_taken_literally(string host)
    {
        server.Require();

        Assert.Contains("No Zabbix host matches", (await Assert.ThrowsAsync<McpException>(() => server.ProblemsAsync(host))).Message);
    }

    [SkippableFact]
    public async Task Detail_explains_an_open_problem()
    {
        server.Require(Preparation.Updates);

        var result = await server.DetailAsync(server.EventId("disk"));

        Check.Equal("ok", result.Status, result);
        var problem = result.Problem!;
        Check.That(problem.Open && problem.ResolvedAt is null, result);
        Check.That(problem.Expression?.Contains("/apitest-srv1/api.disk", StringComparison.Ordinal) == true && problem.Expression.Contains("90", StringComparison.Ordinal), result);
        Check.That(problem.RecoveryExpression?.Contains("80", StringComparison.Ordinal) == true, result);
        Check.Equal("Free space on API Test 1", problem.Description, result);
        Check.That(problem.TriggerError is null, result);

        var item = Check.One(problem.Items, _ => true, result);
        Check.Equal("Disk used", item.Name, result);
        Check.Equal("api.disk", item.Key, result);
        Check.Equal("API Test 1", item.Host, result);
        Check.Near(95.3, double.Parse(item.LastValue ?? "0", System.Globalization.CultureInfo.InvariantCulture), result);

        var update = Check.One(problem.Updates, _ => true, result);
        Check.List(["acknowledged", "commented", "severity changed"], update.Actions, result);
        Check.Equal("looking into it", update.Message, result);
        Check.Equal("disaster", update.NewSeverity, result);
        // The account may not see other users, and the role grants it nothing to find out.
        Check.That(update.User is null, result);
    }

    [SkippableFact]
    public async Task Detail_reports_an_item_that_fails()
    {
        server.Require(Preparation.FailingItem);

        // The trigger is evaluated after the item has failed, and its state is stored later still.
        var result = await Eventually.GetAsync(
            () => server.DetailAsync(server.EventId("login")), r => r.Problem?.TriggerError is not null, TimeSpan.FromMinutes(1), "the trigger has an error");

        Check.That(result.Problem!.Expression?.Contains("api.login[...]", StringComparison.Ordinal) == true, result);
        var item = Check.One(result.Problem.Items, _ => true, result);
        Check.Equal("api.login[...]", item.Key, result);
        Check.That(item is { Unsupported: true, Error: not null }, result);
    }

    [SkippableFact]
    public async Task Detail_names_only_the_dependencies_the_account_may_read()
    {
        server.Require(Preparation.Problems);

        var result = await server.DetailAsync(server.EventId("dependent"));

        var upstream = Check.One(result.Problem!.DependsOn, _ => true, result);
        Check.Equal("Upstream down", upstream.Name, result);
        Check.Equal("disaster", upstream.Severity, result);
        Check.List(["API Test 1"], upstream.Hosts, result);
        Check.That(upstream.InProblem, result);
        Check.That(!ToolResult.Text(result).Contains("oncealed", StringComparison.Ordinal), result);
    }

    [SkippableFact]
    public async Task Detail_leaves_out_a_dependency_on_a_disabled_host()
    {
        server.Require(Preparation.Problems);

        var result = await server.DetailAsync(server.EventId("orphan"));

        Check.Equal("ok", result.Status, result);
        Check.List([], result.Problem!.DependsOn.Select(d => d.Name), result);
        Check.Equal("1", await server.StoredValueAsync("off"), result);
    }

    [SkippableFact]
    public async Task Detail_still_knows_a_problem_that_ended()
    {
        server.Require(Preparation.Problems);

        var result = await server.DetailAsync(server.EventId("done"));
        var unknown = await server.DetailAsync("999999999");

        Check.Equal("ok", result.Status, result);
        Check.That(!result.Problem!.Open && result.Problem.ResolvedAt >= result.Problem.Since, result);
        Check.Equal("notfound", unknown.Status, unknown);
    }

    [SkippableFact]
    public async Task Detail_tells_when_a_maintenance_ends()
    {
        server.Require(Preparation.Maintenance);
        var records = server.Version >= new Version(8, 0);

        // Since 8.0 the server also writes the suppression into the history of the problem.
        var result = await Eventually.GetAsync(
            () => server.DetailAsync(server.EventId("maintained")),
            r => r.Problem is { Suppressed: true } p && (!records || p.Updates.Count > 0), TimeSpan.FromMinutes(1), "the suppression is recorded");

        var problem = result.Problem!;
        Check.That(problem.InMaintenance && !problem.SuppressedIndefinitely, result);
        Check.That(problem.SuppressedUntil > DateTimeOffset.UtcNow && problem.SuppressedUntil < DateTimeOffset.UtcNow.AddMinutes(62), result);
        if (records)
        {
            var update = Check.One(problem.Updates, _ => true, result);
            Check.List(["suppressed by maintenance"], update.Actions, result);
            Check.That(update.User is null, result);
        }
    }

    [SkippableFact]
    public async Task Detail_tells_how_long_an_operator_suppressed_a_problem()
    {
        server.Require(Preparation.Suppression);
        Skip.If(server.Version < new Version(6, 2), "Operators can suppress problems since 6.2.");

        var held = await server.DetailAsync(server.EventId("held"));
        var until = await server.DetailAsync(server.EventId("until"));

        Check.That(held.Problem is { Suppressed: true, SuppressedIndefinitely: true, SuppressedUntil: null }, held);
        Check.That(until.Problem is { Suppressed: true, SuppressedIndefinitely: false }, until);
        Check.Equal(server.SuppressedUntil, until.Problem!.SuppressedUntil ?? default, until);
        Check.That(until.Problem.Updates.Any(u => u.Actions.Contains("suppressed")), until);
    }

    [SkippableFact]
    public async Task A_symptom_names_its_cause()
    {
        server.Require(Preparation.Ranking);
        Skip.If(server.Version < new Version(6, 4), "Causes and symptoms exist since 6.4.");

        var list = await server.ProblemsAsync();
        var detail = await server.DetailAsync(server.EventId("symptom"));

        Check.Equal(server.EventId("cause"), Check.One(list.Problems, p => p.Name == "Port down", list).CauseEventId, list);
        Check.Equal(server.EventId("cause"), detail.Problem?.CauseEventId, detail);
        Check.That(detail.Problem!.Updates.Any(u => u.Actions.Contains("ranked as symptom")), detail);
    }

    [SkippableFact]
    public async Task Every_update_says_what_was_done()
    {
        server.Require(Preparation.Updates, Preparation.Suppression, Preparation.Ranking, Preparation.Maintenance);

        foreach (var problem in (await server.ProblemsAsync(suppressed: true)).Problems)
        {
            var detail = await server.DetailAsync(problem.EventId);
            Check.Equal("ok", detail.Status, detail);
            Check.That(detail.Problem!.Updates.All(u => u.Actions.Count > 0), detail);
        }
    }
}
