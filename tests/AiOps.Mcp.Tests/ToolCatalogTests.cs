using AiOps.Mcp.Inventory;
using AiOps.Mcp.Tools;
using AiOps.Mcp.Tools.GetEvents;
using AiOps.Mcp.Tools.Linux;
using AiOps.Mcp.Tools.Scom;
using AiOps.Mcp.Tools.SearchInventory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tests;

public class ToolCatalogTests
{
    private static List<string> NamespacesFor(params (string Key, string Value)[] settings)
        => ToolCatalog.For(new ConfigurationBuilder()
                .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build())
            .Select(t => t.Namespace!).Distinct().ToList();

    [Fact]
    public void An_existing_installation_keeps_exactly_its_tools()
    {
        var types = ToolCatalog.For(new ConfigurationBuilder().Build());

        Assert.Contains(typeof(GetEventsTool), types);
        Assert.Contains(typeof(ScomTools), types);
        Assert.DoesNotContain(types, t => t.Namespace is "AiOps.Mcp.Tools.Linux" or "AiOps.Mcp.Tools.Zabbix" or "AiOps.Mcp.Tools.Grafana");
    }

    [Theory]
    [InlineData("Linux:Servers:0", "lnx01.contoso.local", "AiOps.Mcp.Tools.Linux")]
    [InlineData("Zabbix:Url", "https://zabbix.contoso.local", "AiOps.Mcp.Tools.Zabbix")]
    [InlineData("Grafana:Url", "https://grafana.contoso.local", "AiOps.Mcp.Tools.Grafana")]
    public void Configuring_one_integration_offers_only_its_tools(string key, string value, string expected)
    {
        var integrations = NamespacesFor((key, value))
            .Where(n => n is "AiOps.Mcp.Tools.Linux" or "AiOps.Mcp.Tools.Zabbix" or "AiOps.Mcp.Tools.Grafana");

        Assert.Equal([expected], integrations);
    }

    [Fact]
    public void The_host_really_registers_the_tools()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Linux:Servers:0"] = "lnx01.contoso.local",
                ["Zabbix:Url"] = "https://zabbix.contoso.local",
                ["Grafana:Url"] = "https://grafana.contoso.local",
            }).Build();
        var services = new ServiceCollection();

        services.AddMcpServer().WithConfiguredTools(configuration);

        using var provider = services.BuildServiceProvider();
        var names = provider.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ToList();
        Assert.Equal(names.Distinct().Count(), names.Count);
        Assert.Superset(
            new HashSet<string>
            {
                "resolve_servers", "get_events", "get_counters", "get_inventory", "search_inventory", "run_readonly",
                "get_scom_alerts", "get_scom_health", "get_scom_performance", "get_scom_inventory",
                "get_scom_alert_detail", "get_scom_state_changes", "get_scom_monitoring_health",
                "get_linux_servers", "get_linux_logs", "get_linux_metrics", "get_linux_inventory",
                "get_zabbix_problems", "get_zabbix_problem_detail", "get_zabbix_hosts", "get_zabbix_metrics",
                "get_grafana_alerts", "search_grafana_dashboards", "get_grafana_dashboard", "get_grafana_panel_data",
            },
            names.ToHashSet());
    }

    [Theory]
    [InlineData(false, typeof(SearchInventoryTool), typeof(FleetSearchTool))]
    [InlineData(true, typeof(FleetSearchTool), typeof(SearchInventoryTool))]
    public void Search_inventory_is_offered_once_with_the_query_as_its_only_argument(bool linux, Type expected, Type other)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [linux ? "Linux:Servers:0" : "Unrelated"] = "lnx01.contoso.local" }).Build();
        var types = ToolCatalog.For(configuration);
        Assert.Contains(expected, types);
        Assert.DoesNotContain(other, types);

        // A parameter whose type is not a registered service is shown to the LLM as an argument.
        var services = new ServiceCollection().AddLogging().AddInventory(configuration).AddLinux(configuration);
        services.AddMcpServer().WithConfiguredTools(configuration);
        using var provider = services.BuildServiceProvider();
        var tool = Assert.Single(provider.GetServices<McpServerTool>(), t => t.ProtocolTool.Name == "search_inventory");
        Assert.Equal(["query"], tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }
}
