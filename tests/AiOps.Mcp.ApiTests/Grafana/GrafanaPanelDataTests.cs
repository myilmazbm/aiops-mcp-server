using ModelContextProtocol;

namespace AiOps.Mcp.ApiTests.Grafana;

[Collection(GrafanaCollection.Name)]
public class GrafanaPanelDataTests(GrafanaServer server)
{
    private const int Pulse = 1;
    private const int OneFails = 2;
    private const int Empty = 3;
    private const int List = 4;
    private const int Expression = 5;
    private const int Gap = 6;
    private const int Up = 8;
    private const int Rate = 9;
    private const int Broken = 10;
    private const int Notes = 11;
    private const int Shared = 12;
    private const int MinimumStep = 13;

    [SkippableFact]
    public async Task A_panel_returns_statistics_per_series()
    {
        server.Require();

        var result = await server.PanelAsync(Pulse);

        Check.Equal("ok", result.Status, result);
        Check.That(result is { DashboardTitle: "Orders database overview", PanelTitle: "Pulse", Unit: "percent", StepSeconds: > 0 }, result);
        var series = Check.One(result.Series, _ => true, result);
        Check.Near(10, series.Min, result);
        Check.Near(20, series.Max, result);
        Check.List(["instance=srv01"], series.Labels.Select(l => $"{l.Key}={l.Value}"), result);
        // Needs the list of data sources, which a Viewer may read.
        Check.That(!result.Notes.Any(n => n.Contains("could not be verified", StringComparison.Ordinal)), result);
    }

    [SkippableFact]
    public async Task Samples_come_oldest_first_and_lie_in_the_window()
    {
        server.Require();

        var result = await server.PanelAsync(Pulse, samples: true);

        var samples = Check.One(result.Series, _ => true, result).Samples!;
        Check.That(samples.Count is > 10 and <= 100, result);
        Check.That(samples.Select(s => s.Timestamp).SequenceEqual(samples.Select(s => s.Timestamp).Order()), result);
        // The source starts at the full minute before the window.
        Check.That(samples[0].Timestamp > result.WindowStart.AddMinutes(-1) && samples[^1].Timestamp <= result.WindowEnd, result);
    }

    /// <summary>Grafana fails the whole request for one bad query. The good one is asked for again.</summary>
    [SkippableFact]
    public async Task One_failing_query_does_not_take_the_others_with_it()
    {
        server.Require();

        var result = await server.PanelAsync(OneFails);

        Check.Equal("partial", result.Status, result);
        Check.Equal("ok", Check.One(result.Queries, q => q.RefId == "A", result).Status, result);
        var failed = Check.One(result.Queries, q => q.RefId == "B", result);
        Check.Equal("error", failed.Status, result);
        Check.That(failed.Error?.Contains("this is an error", StringComparison.Ordinal) == true, result);
        Check.That(result.Series.Any(s => s is { RefId: "A", Count: 3, Last: 3 }), result);
    }

    [SkippableFact]
    public async Task No_data_is_not_an_error()
    {
        server.Require();

        var result = await server.PanelAsync(Empty);

        Check.That(result is { Status: "ok", Error: null, Series.Count: 0, Queries: [{ Status: "nodata" }] }, result);
    }

    [SkippableFact]
    public async Task Rows_that_are_no_series_come_as_a_table()
    {
        server.Require();

        var result = await server.PanelAsync(List);

        var table = Check.One(result.Tables, _ => true, result);
        Check.List(["name", "free"], table.Columns, result);
        Check.List(["srv1,10", "srv2,20"], table.Rows.Select(r => string.Join(",", r)), result);
        Check.Equal(2, table.RowsTotal, result);
    }

    [SkippableFact]
    public async Task An_expression_is_computed_from_a_hidden_query()
    {
        server.Require();

        var result = await server.PanelAsync(Expression);

        Check.Equal("ok", result.Status, result);
        Check.List(["B", "C"], result.Queries.Select(q => q.RefId), result);
        Check.Near(20, Check.One(result.Series, s => s.RefId == "B", result).Last, result);
        Check.Near(40, Check.One(result.Series, s => s.RefId == "C", result).Last, result);
    }

    [SkippableFact]
    public async Task A_gap_is_counted_and_not_read_as_zero()
    {
        server.Require();

        var result = await server.PanelAsync(Gap);

        Check.That(Check.One(result.Series, _ => true, result) is { Count: 2, Missing: 1, Min: 1, Last: 3 }, result);
    }

    [SkippableFact]
    public async Task A_library_panel_runs_the_queries_of_its_element()
    {
        server.Require(Preparation.LibraryPanel);

        var result = await server.PanelAsync(Shared);

        Check.Equal("Shared numbers", result.PanelTitle, result);
        Check.That(Check.One(result.Series, _ => true, result) is { Count: 3, Min: 4, Max: 6 }, result);
    }

    [SkippableFact]
    public async Task Saved_variable_values_select_source_and_series()
    {
        server.Require(Preparation.Prometheus);

        var result = await server.PanelAsync(Up);

        Check.Equal("ok", result.Status, result);
        var series = Check.One(result.Series, _ => true, result);
        Check.Equal("localhost:9090", series.Name, result);
        Check.Near(1, series.Last, result);
        Check.Equal("prometheus", series.Labels.GetValueOrDefault("job"), result);
        Check.Equal("localhost:9090", series.Labels.GetValueOrDefault("instance"), result);
        Check.That(result.StepSeconds >= 15, result); // the scrape interval of the source
    }

    /// <summary>The query has a longer minimum step than its source, and the value it returns is the bucket it used.</summary>
    [SkippableFact]
    public async Task The_step_is_the_one_the_source_applied()
    {
        server.Require(Preparation.Prometheus);

        var result = await server.PanelAsync(MinimumStep);

        Check.Equal("ok", result.Status, result);
        Check.Near(60_000, Check.One(result.Series, _ => true, result).Last, result);
        Check.Near(60, result.StepSeconds, result);
    }

    [SkippableFact]
    public async Task A_new_variable_value_reaches_the_query()
    {
        server.Require(Preparation.Prometheus);

        var other = await server.PanelAsync(Up, new { instance = "other:1" });
        var both = await server.PanelAsync(Up, new { instance = new[] { "localhost:9090", "other:1" } });
        var all = await server.PanelAsync(Up, new { instance = "All" });

        Check.That(other is { Status: "ok", Queries: [{ Status: "nodata" }] }, other);
        Check.That(other.Queries[0].Text?.Contains("other:1", StringComparison.Ordinal) == true, other);
        Check.That(both is { Status: "ok", Series.Count: 1 }, both);
        Check.That(all is { Status: "ok", Series.Count: 1 }, all);
    }

    [SkippableFact]
    public async Task A_time_range_takes_only_saved_values()
    {
        server.Require(Preparation.Prometheus);

        var saved = await server.PanelAsync(Rate);
        Check.Equal("ok", saved.Status, saved);
        Check.That(saved.Queries[0].Text?.Contains("[5m]", StringComparison.Ordinal) == true, saved);

        Assert.Contains("time range", (await Assert.ThrowsAsync<McpException>(() => server.PanelAsync(Rate, new { window = "30d" }))).Message);
    }

    [SkippableFact]
    public async Task A_value_cannot_leave_its_place_in_the_query()
    {
        server.Require();

        var error = await Assert.ThrowsAsync<McpException>(() => server.PanelAsync(Up, new { instance = "x\"} or vector(1" }));

        Assert.Contains("is not allowed for variable 'instance'", error.Message);
    }

    [SkippableFact]
    public async Task An_unused_variable_is_reported()
    {
        server.Require();

        var result = await server.PanelAsync(Pulse, new { job = "other" });

        Check.Equal("ok", result.Status, result);
        Check.That(result.Notes.Any(n => n.EndsWith("do not use: job.", StringComparison.Ordinal)), result);
    }

    [SkippableFact]
    public async Task A_broken_query_passes_on_what_the_source_says()
    {
        server.Require(Preparation.Prometheus);

        var result = await server.PanelAsync(Broken);

        Check.Equal("error", result.Status, result);
        Check.That(result.Error?.Contains("parse error", StringComparison.Ordinal) == true, result);
    }

    [SkippableFact]
    public async Task A_text_panel_has_no_data()
    {
        server.Require();

        var result = await server.PanelAsync(Notes);

        Check.Equal("error", result.Status, result);
        Check.That(result.Error?.Contains("without queries", StringComparison.Ordinal) == true, result);
    }
}
