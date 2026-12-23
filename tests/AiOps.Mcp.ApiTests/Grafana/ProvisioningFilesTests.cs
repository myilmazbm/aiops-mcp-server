using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiOps.Mcp.ApiTests.Grafana;

/// <summary>Offline: Grafana only logs what is wrong with these files and starts without them.</summary>
public class ProvisioningFilesTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Grafana");

    private static Dictionary<string, JsonElement> Dashboards()
        => System.IO.Directory.EnumerateFiles(Path.Combine(Folder, "dashboards"), "*.json", SearchOption.AllDirectories)
            .Select(file => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)))
            .ToDictionary(dashboard => dashboard.GetProperty("uid").GetString()!);

    private static List<int> PanelIds(JsonElement container)
        => container.TryGetProperty("panels", out var panels)
            ? panels.EnumerateArray().SelectMany(p => PanelIds(p).Prepend(p.GetProperty("id").GetInt32())).ToList()
            : [];

    [Fact]
    public void Dashboards_have_the_uids_the_tests_ask_for_and_distinct_panel_ids()
    {
        var dashboards = Dashboards();

        Assert.Equal([GrafanaServer.Overview, GrafanaServer.Root], dashboards.Keys.Order(StringComparer.Ordinal));
        Assert.All(dashboards.Values, d => Assert.Equal(PanelIds(d).Distinct(), PanelIds(d)));
    }

    [Fact]
    public void The_firing_rule_names_a_panel_that_exists()
    {
        var rules = File.ReadAllText(Path.Combine(Folder, "provisioning", "alerting", "rules.yaml"));

        var dashboard = Regex.Match(rules, "__dashboardUid__: (\\S+)").Groups[1].Value;
        var panel = Regex.Match(rules, "__panelId__: \"([0-9]+)\"").Groups[1].Value;

        Assert.Contains(int.Parse(panel), PanelIds(Dashboards()[dashboard]));
        Assert.DoesNotContain("$", rules);
    }

    [Fact]
    public void No_file_names_a_server_of_a_real_network()
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var hosts = Regex.Matches(File.ReadAllText(file), "https?://([^/\\s\"]+)").Select(m => m.Groups[1].Value);
            Assert.All(hosts, host => Assert.Contains(host, new[] { "prometheus:9090", "contoso.local" }));
        }
    }
}
