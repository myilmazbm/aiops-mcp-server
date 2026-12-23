using System.Net;
using AiOps.Contracts;
using AiOps.Mcp.Tools.Grafana;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace AiOps.Mcp.Tests;

public class GrafanaDashboardToolsTests
{
    internal const string DataSources = """
        [{"id":1,"uid":"prom1","orgId":1,"name":"Prometheus","type":"prometheus","typeName":"Prometheus","access":"proxy","url":"http://prom.contoso.local:9090","user":"","database":"","isDefault":true,"jsonData":{}},
         {"id":2,"uid":"prom2","orgId":1,"name":"Prometheus DR","type":"prometheus","access":"proxy","isDefault":false},
         {"id":3,"uid":"sql1","orgId":1,"name":"Inventory SQL","type":"mssql","access":"proxy","isDefault":false},
         {"id":4,"uid":"loki1","orgId":1,"name":"Loki","type":"loki","access":"proxy","isDefault":false},
         {"id":5,"uid":"es1","orgId":1,"name":"Logs","type":"elasticsearch","access":"proxy","isDefault":false}]
        """;

    private const string Dashboard = """
        {"meta":{"type":"db","canEdit":false,"slug":"windows","url":"/grafana/d/dash1/windows","folderTitle":"Windows","folderUid":"win"},
         "dashboard":{"uid":"dash1","title":"Windows hosts","schemaVersion":39,
          "templating":{"list":[
            {"name":"ds","type":"datasource","query":"prometheus","regex":"","current":{"text":"Prometheus","value":"prom1"},"options":[]},
            {"name":"instance","label":"Host","type":"query","multi":true,"includeAll":true,"refresh":1,"options":[],"current":{"text":["All"],"value":["$__all"]},"query":{"query":"label_values(instance)","refId":"x"}},
            {"name":"env","type":"custom","query":"prod,test : tst","options":[],"current":{}}]},
          "panels":[
            {"id":1,"type":"row","title":"CPU","collapsed":false,"panels":[]},
            {"id":2,"type":"timeseries","title":"CPU %","datasource":{"type":"prometheus","uid":"${ds}"},"targets":[{"refId":"A","expr":"avg(cpu{instance=~\"$instance\"})","legendFormat":"{{instance}}"}]},
            {"id":3,"type":"row","title":"Disks","collapsed":true,"panels":[
              {"id":4,"type":"table","title":"Free space","datasource":{"type":"datasource","uid":"-- Mixed --"},"targets":[
                {"refId":"A","datasource":{"type":"mssql","uid":"sql1"},"rawSql":"SELECT * FROM disks","format":"table"},
                {"refId":"B","hide":true,"datasource":"Prometheus DR","expr":"up"},
                {"refId":"C","datasource":{"type":"__expr__","uid":"__expr__"},"type":"math","expression":"$A * 2"}]}]},
            {"id":5,"libraryPanel":{"uid":"lib-1","name":"Shared memory"},"gridPos":{"h":8,"w":12,"x":0,"y":0}},
            {"id":6,"type":"text","title":"Readme","options":{"content":"hi"}}]}}
        """;

    private const string LibraryPanel = """
        {"result":{"id":7,"uid":"lib-1","name":"Shared memory","kind":1,"type":"stat",
          "model":{"type":"stat","title":"Memory","datasource":{"type":"prometheus","uid":"prom1"},"libraryPanel":{"uid":"lib-1","name":"Shared memory"},
                   "targets":[{"refId":"A","expr":"mem"}]},"meta":{"folderName":"General"}}}
        """;

    private static Task<GetGrafanaDashboardResult> Describe(FakeGrafana api, string uid = "dash1")
        => GrafanaDashboardTools.GetGrafanaDashboard(api, FakeGrafana.Options, NullLoggerFactory.Instance, uid);

    [Fact]
    public async Task Search_encodes_the_filter_and_maps_hits()
    {
        var api = new FakeGrafana().On("api/search", """
            [{"id":1,"uid":"dash1","title":"Windows hosts","uri":"db/windows","url":"/grafana/d/dash1/windows","slug":"","type":"dash-db","tags":["windows","prod"],"isStarred":false,"folderId":3,"folderUid":"win","folderTitle":"Windows","folderUrl":"/grafana/dashboards/f/win/windows","sortMeta":0},
             {"id":2,"uid":"dash2","title":"Root one","url":"/grafana/d/dash2/root-one","type":"dash-db","tags":[],"isStarred":false,"sortMeta":0}]
            """);

        var result = await GrafanaDashboardTools.SearchGrafanaDashboards(api, FakeGrafana.Options, NullLoggerFactory.Instance, "cpu & disk", "a=b", 1);

        Assert.Equal("api/search?type=dash-db&limit=2&query=cpu%20%26%20disk&tag=a%3Db", Assert.Single(api.Gets));
        Assert.True(result.Truncated);
        var hit = Assert.Single(result.Dashboards);
        Assert.Equal(("dash1", "Windows hosts", "Windows"), (hit.Uid, hit.Title, hit.Folder));
        Assert.Equal(["windows", "prod"], hit.Tags);
        Assert.Equal("https://monitor.contoso.local/grafana/d/dash1/windows", hit.Url); // sub-path once, not twice
    }

    [Fact]
    public async Task Describes_variables_and_every_kind_of_panel()
    {
        var result = await Describe(new FakeGrafana()
            .On("api/dashboards/uid/dash1", Dashboard).On("api/datasources", DataSources).On("api/library-elements/lib-1", LibraryPanel));

        Assert.Equal(("ok", "Windows hosts", "Windows"), (result.Status, result.Title, result.Folder));
        Assert.False(result.Truncated);

        Assert.Equal(["ds", "instance", "env"], result.Variables.Select(v => v.Name));
        Assert.Equal(["prom1", "prom2"], result.Variables[0].Options);
        Assert.Equal(["All"], result.Variables[1].Current);
        Assert.True(result.Variables[1] is { Multi: true, IncludeAll: true, OptionsTotal: 0, Label: "Host" });
        Assert.Equal(["prod", "tst"], result.Variables[2].Options);

        Assert.Equal([2, 4, 5, 6], result.Panels.Select(p => p.Id));
        Assert.Equal(["CPU", "Disks", null, null], result.Panels.Select(p => p.Row)); // a collapsed row holds only its own panels
        Assert.Equal("avg(cpu{instance=~\"$instance\"})", result.Panels[0].Queries[0].Text);
        Assert.Equal("prometheus", result.Panels[0].DatasourceType);

        var mixed = result.Panels[1];
        Assert.Equal("mixed", mixed.DatasourceType);
        Assert.Equal(["mssql", "prometheus", "expression"], mixed.Queries.Select(q => q.DatasourceType)); // B by name only
        Assert.True(mixed.Queries[1].Hidden);
        Assert.Contains("$A * 2", mixed.Queries[2].Text);

        Assert.Equal(("Memory", "stat", "Shared memory"), (result.Panels[2].Title, result.Panels[2].Type, result.Panels[2].LibraryPanel));
        Assert.Equal("mem", result.Panels[2].Queries[0].Text);
        Assert.Null(result.Panels[3].DatasourceType);
    }

    /// <summary>Grafana completes missing and duplicate ids when it loads a dashboard; a tool that does not loses panels.</summary>
    [Fact]
    public async Task Panels_and_queries_without_a_usable_id_get_the_one_grafana_gives_them()
    {
        var api = new FakeGrafana().On("api/datasources", DataSources).On("api/ds/query", "{}").On("api/dashboards/uid/dash1", """
            {"meta":{},"dashboard":{"title":"Generated","panels":[
              {"id":7,"type":"row","title":"R","collapsed":true,"panels":[{"type":"stat","title":"Nested, no id"}]},
              {"type":"stat","title":"No id","targets":[{"refId":"B","expr":"up"},{"expr":"down"},{"refId":"B","expr":"twice"}]},
              {"id":3,"type":"stat","title":"Three"},
              {"id":3,"type":"stat","title":"Three again","targets":[{"refId":"A","expr":"again"}]}]}}
            """);

        var result = await Describe(api);

        Assert.Equal([(8, "Nested, no id"), (9, "No id"), (3, "Three"), (10, "Three again")], result.Panels.Select(p => (p.Id, p.Title!)));
        Assert.Equal(["B", "A", "C"], result.Panels[1].Queries.Select(q => q.RefId));

        var again = await GrafanaDashboardTools.GetGrafanaPanelData(api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 10);
        Assert.Equal("Three again", again.PanelTitle);
        await GrafanaDashboardTools.GetGrafanaPanelData(api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 9);
        Assert.Equal([("B", "up"), ("A", "down"), ("C", "twice")], api.Posts[1].GetProperty("queries").EnumerateArray()
            .Select(q => (q.GetProperty("refId").GetString()!, q.GetProperty("expr").GetString()!)));
    }

    [Fact]
    public async Task An_unreadable_library_panel_costs_only_that_panel()
    {
        var result = await Describe(new FakeGrafana().On("api/dashboards/uid/dash1", Dashboard)
            .On("api/library-elements/lib-1", HttpStatusCode.Forbidden, """{"message":"You'll need additional permissions"}"""));

        Assert.Equal("partial", result.Status);
        Assert.Contains("additional permissions", result.Panels.Single(p => p.Id == 5).Error);
        Assert.Equal(4, result.Panels.Count);
        Assert.Equal("prometheus", result.Panels[0].DatasourceType); // the data source list was unreadable too
    }

    [Fact]
    public async Task Panels_and_query_texts_are_capped()
    {
        var panels = string.Join(",", Enumerable.Range(1, GrafanaDashboardTools.MaxPanels + 1).Select(i =>
            $$"""{"id":{{i}},"type":"stat","targets":[{"refId":"A","expr":"{{new string('x', 2000)}}"}]}"""));
        var result = await Describe(new FakeGrafana().On("api/dashboards/uid/dash1", $$"""{"dashboard":{"title":"Big","panels":[{{panels}}]},"meta":{} }"""));

        Assert.True(result.Truncated);
        Assert.Equal(GrafanaDashboardTools.MaxPanels, result.Panels.Count);
        Assert.Equal(GrafanaPanelQuery.MaxTextLength, result.Panels[0].Queries[0].Text.Length);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"message":"Dashboard not found"}""", "does not exist")]
    [InlineData(HttpStatusCode.NotAcceptable, """{"message":"dashboard api version not supported, use /apis/... instead"}""", "v2")]
    [InlineData(HttpStatusCode.InternalServerError, """{"message":"boom"}""", "HTTP 500: boom")]
    public async Task Load_failures_are_explained(HttpStatusCode status, string body, string expected)
    {
        var result = await Describe(new FakeGrafana().On("api/dashboards/uid/dash1", status, body));

        Assert.Equal("error", result.Status);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public async Task An_unconverted_v2_dashboard_is_an_error_not_an_empty_dashboard()
    {
        var result = await Describe(new FakeGrafana().On("api/dashboards/uid/dash1", """{"dashboard":{"title":"New","elements":{},"layout":{}},"meta":{}}"""));

        Assert.Equal("error", result.Status);
        Assert.Contains("v2", result.Error);
    }

    [Theory]
    [InlineData("../../admin/settings")]
    [InlineData("a/b")]
    [InlineData("x?y=1")]
    [InlineData("abc\n")]
    [InlineData("..")]
    public async Task A_uid_cannot_change_the_request_path(string uid)
    {
        var api = new FakeGrafana();

        if (uid == "abc\n") // trimmed, then a valid uid
            Assert.Equal("error", (await Describe(api, uid)).Status);
        else
            await Assert.ThrowsAsync<McpException>(() => Describe(api, uid));

        Assert.All(api.Gets, g => Assert.Equal("api/dashboards/uid/abc", g));
    }
}
