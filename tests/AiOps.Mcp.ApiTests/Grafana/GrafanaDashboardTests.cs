using System.Net;

namespace AiOps.Mcp.ApiTests.Grafana;

[Collection(GrafanaCollection.Name)]
public class GrafanaDashboardTests(GrafanaServer server)
{
    [SkippableFact]
    public async Task Search_finds_a_word_of_the_title()
    {
        server.Require();

        var result = await server.SearchAsync("Orders");

        Check.Equal("ok", result.Status, result);
        var hit = Check.One(result.Dashboards, _ => true, result);
        Check.Equal(GrafanaServer.Overview, hit.Uid, result);
        Check.Equal("Orders database overview", hit.Title, result);
        Check.Equal("API tests", hit.Folder, result);
        Check.List(["apitest"], hit.Tags, result);
        Check.That(hit.Url?.StartsWith(server.Options.Value.Url!, StringComparison.Ordinal) == true, result);
        Check.Equal(HttpStatusCode.OK, await server.Admin.StatusOfAsync(hit.Url!), result);
    }

    [SkippableFact]
    public async Task Search_by_tag_says_when_there_is_more()
    {
        server.Require();

        var all = await server.SearchAsync(tag: "apitest");
        var one = await server.SearchAsync(tag: "apitest", max: 1);

        Check.List([GrafanaServer.Overview, GrafanaServer.Root], all.Dashboards.Select(d => d.Uid).Order(StringComparer.Ordinal), all);
        Check.That(!all.Truncated, all);
        Check.That(one is { Truncated: true, Dashboards.Count: 1 }, one);
    }

    [SkippableFact]
    public async Task A_dashboard_the_account_may_not_see_does_not_show()
    {
        server.Require();

        var search = await server.SearchAsync("Concealed");
        var direct = await server.DashboardAsync(GrafanaServer.Concealed);

        Check.That(search is { Status: "ok", Dashboards.Count: 0 }, search);
        Check.Equal("error", direct.Status, direct);
        Check.That(!ToolResult.Text(direct).Contains("Concealed overview", StringComparison.Ordinal), direct);
    }

    [SkippableFact]
    public async Task An_unknown_dashboard_does_not_exist()
    {
        server.Require();

        var result = await server.DashboardAsync("apitest-nowhere");

        Check.Equal("error", result.Status, result);
        Check.That(result.Error?.Contains("does not exist", StringComparison.Ordinal) == true, result);
    }

    /// <summary>The search has no folder for it, the dashboard names the one Grafana calls it by.</summary>
    [SkippableFact]
    public async Task A_dashboard_outside_all_folders()
    {
        server.Require();

        var search = await server.SearchAsync("Root");
        var dashboard = await server.DashboardAsync(GrafanaServer.Root);

        Check.That(Check.One(search.Dashboards, _ => true, search).Folder is null, search);
        Check.Equal("General", dashboard.Folder, dashboard);
    }

    [SkippableFact]
    public async Task A_dashboard_lists_its_variables_and_panels()
    {
        server.Require(Preparation.LibraryPanel);

        var result = await server.DashboardAsync(GrafanaServer.Overview);

        Check.Equal("ok", result.Status, result);
        Check.Equal("API tests", result.Folder, result);
        Check.List(["job=prometheus", "instance=localhost:9090", "window=5m", "source=prometheus"],
            result.Variables.Select(v => $"{v.Name}={string.Join(",", v.Current)}"), result);
        Check.List(["prometheus", "other"], Check.One(result.Variables, v => v.Name == "job", result).Options, result);
        Check.That(Check.One(result.Variables, v => v.Name == "instance", result) is { Multi: true, IncludeAll: true }, result);
        Check.List(["prometheus"], Check.One(result.Variables, v => v.Name == "source", result).Options, result);

        Check.List(["1", "2", "3", "4", "5", "6", "8", "9", "10", "11", "12", "13"], result.Panels.Select(p => p.Id.ToString()), result);
        var pulse = Check.One(result.Panels, p => p.Id == 1, result);
        Check.That(pulse is { Title: "Pulse", Type: "timeseries", Row: null, DatasourceType: "grafana-testdata-datasource" }, result);
        var up = Check.One(result.Panels, p => p.Id == 8, result);
        Check.Equal("Details", up.Row, result);
        Check.That(up.Queries is [{ Text: "up{job=\"$job\",instance=~\"$instance\"}" }], result);
        var expression = Check.One(result.Panels, p => p.Id == 5, result);
        Check.List(["A: hidden", "B: expression", "C: expression"],
            expression.Queries.Select(q => $"{q.RefId}: {(q.Hidden ? "hidden" : q.DatasourceType)}"), result);

        var shared = Check.One(result.Panels, p => p.Id == 12, result);
        Check.That(shared is { Title: "Shared numbers", LibraryPanel: "Shared numbers", Type: "timeseries", Error: null, Queries.Count: 1 }, result);
    }
}
