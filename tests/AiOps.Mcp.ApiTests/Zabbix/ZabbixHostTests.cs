using AiOps.Contracts;
using ModelContextProtocol;

namespace AiOps.Mcp.ApiTests.Zabbix;

[Collection(ZabbixCollection.Name)]
public class ZabbixHostTests(ZabbixServer server)
{
    private static ZabbixHostDto Host(GetZabbixHostsResult result, string name) => Check.One(result.Hosts, h => h.Host == name, result, name);

    [SkippableFact]
    public async Task Hosts_show_state_groups_and_failing_items()
    {
        server.Require(Preparation.FailingItem);

        var result = await server.HostsAsync();

        Check.Equal("ok", result.Status, result);
        var first = Host(result, "apitest-srv1");
        Check.Equal("API Test 1", first.Name, result);
        Check.That(first.Enabled && first.Interfaces.Count == 0, result);
        Check.List(["ApiTest"], first.Groups, result);
        Check.Equal(1, first.UnsupportedItems, result);
        Check.Equal(0, Host(result, "apitest-srv10").UnsupportedItems, result);
        Check.That(!Host(result, "apitest-off").Enabled, result);
    }

    /// <summary>
    /// The first host has two templates, one of them in a group the account may not read; the second
    /// host has only that one. Zabbix leaves it out of both without saying so.
    /// </summary>
    [SkippableFact]
    public async Task Only_templates_the_account_may_read_are_listed()
    {
        server.Require();

        var result = await server.HostsAsync("apitest-srv1");

        Check.List(["apitest-template"], Host(result, "apitest-srv1").Templates, result);
        Check.List([], Host(result, "apitest-srv10").Templates, result);
        Check.That(result.Notes is [var note] && note.Contains("may not read", StringComparison.Ordinal), result);
    }

    [SkippableFact]
    public async Task Maintenance_shows_on_the_host()
    {
        server.Require(Preparation.Maintenance);

        var result = await server.HostsAsync();

        var host = Host(result, "apitest-maint");
        Check.That(host is { InMaintenance: true, MaintenanceStopsCollection: false }, result);
        Check.That(host.MaintenanceSince >= server.StartedAt.AddMinutes(-5) && host.MaintenanceSince <= DateTimeOffset.UtcNow, result);
        Check.That(Host(result, "apitest-srv1") is { InMaintenance: false, MaintenanceSince: null }, result);
    }

    [SkippableFact]
    public async Task An_address_that_does_not_answer_is_unavailable()
    {
        server.Require(Preparation.PassiveAgent);

        var result = await server.HostsAsync(onlyUnavailable: true);

        var agent = Check.One(Host(result, ZabbixServer.PassiveHost).Interfaces, _ => true, result);
        Check.That(agent is { Type: "agent", Address: "127.0.0.1:10050", Availability: "unavailable", Error: not null }, result);
        Check.That(result.Hosts.All(h => h.Host is ZabbixServer.PassiveHost or ZabbixServer.ActiveHost), result);
    }

    [SkippableFact]
    public async Task An_active_agent_that_fell_silent_is_unavailable()
    {
        server.Require(Preparation.ActiveAgent);

        if (server.Version < new Version(6, 2))
        {
            var before = await server.HostsAsync();
            Check.That(before.Hosts.Count > 0 && before.Hosts.All(h => h.ActiveAgent is null), before);
            return;
        }

        var result = await server.HostsAsync(onlyUnavailable: true);

        var host = Host(result, ZabbixServer.ActiveHost);
        Check.That(host is { ActiveAgent: "unavailable", Interfaces.Count: 0 }, result);
    }

    [SkippableTheory]
    [InlineData("ApiTest")]
    [InlineData("apitest")]
    public async Task A_group_includes_its_subgroups_but_no_similar_name(string group)
    {
        server.Require();

        var result = await server.HostsAsync(group: group);

        Check.That(new[] { "apitest-srv1", "apitest-srv10", ZabbixServer.PassiveHost }.All(name => result.Hosts.Any(h => h.Host == name)), result);
        Check.That(result.Hosts.All(h => !h.Groups.Contains("ApiTest-Other")), result);
        Check.List(["ApiTest/Web"], Host(result, ZabbixServer.PassiveHost).Groups, result);
    }

    [SkippableFact]
    public async Task A_group_the_account_may_not_read_does_not_exist_for_it()
    {
        server.Require();

        Assert.Contains("No Zabbix host group matches", (await Assert.ThrowsAsync<McpException>(() => server.HostsAsync(group: "Concealed"))).Message);
    }

    [SkippableFact]
    public async Task Hosts_are_found_by_address()
    {
        server.Require();

        var result = await server.HostsAsync("192.0.2.50");

        var host = Check.One(result.Hosts, _ => true, result);
        Check.Equal("apitest-ip50", host.Host, result);
        Check.Equal("192.0.2.50:10050", host.Interfaces.Single().Address, result);
    }
}
