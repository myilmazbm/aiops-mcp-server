using AiOps.Contracts;
using ModelContextProtocol;

namespace AiOps.Mcp.ApiTests.Zabbix;

[Collection(ZabbixCollection.Name)]
public class ZabbixMetricsTests(ZabbixServer server)
{
    private const string Host = "apitest-srv1";

    private static ZabbixMetricSeriesDto Only(GetZabbixMetricsResult result)
    {
        Check.Equal("ok", result.Status, result);
        return Check.One(result.Series, _ => true, result);
    }

    [SkippableFact]
    public async Task A_short_window_is_computed_from_every_value()
    {
        server.Require(Preparation.Trends);

        var result = await server.MetricsAsync(Host, "Load", hours: 6);

        var load = Only(result);
        Check.Equal("API Test 1", result.Host, result);
        Check.Equal("history", load.Source, result);
        Check.Equal("%", load.Units, result);
        Check.Equal(6, load.SampleCount, result);
        Check.Near(5, load.Min, result);
        Check.Near(60, load.Max, result);
        Check.Near(185 / 6.0, load.Avg, result);
        Check.Near(5, load.Last, result);
        Check.Equal(server.ThisHour.AddHours(-4).AddMinutes(1), load.FirstSampleAt ?? default, result);
    }

    [SkippableFact]
    public async Task A_long_window_gives_the_same_statistics_from_hourly_rows()
    {
        server.Require(Preparation.Trends);

        var result = await server.MetricsAsync(Host, "Load", hours: 24);

        var load = Only(result);
        Check.Equal("trends", load.Source, result);
        Check.Equal(6, load.SampleCount, result);
        Check.Near(5, load.Min, result);
        Check.Near(60, load.Max, result);
        Check.Near(185 / 6.0, load.Avg, result);
        Check.Near(5, load.Last, result);
        Check.Equal(server.ThisHour.AddHours(-4), load.FirstSampleAt ?? default, result);
    }

    /// <summary>1, 2, 2 | 4, 4 | 7: Zabbix stores 1 and 4 as the averages of the first two hours. The contract warns about it.</summary>
    [SkippableFact]
    public async Task Hourly_averages_of_integers_are_rounded_down()
    {
        server.Require(Preparation.Trends);

        var values = await server.MetricsAsync(Host, "Count", hours: 6);
        var hourly = await server.MetricsAsync(Host, "Count", hours: 24);

        Check.Near(20 / 6.0, Only(values).Avg, values);
        Check.Near(3, Only(hourly).Avg, hourly);
        Check.That(Only(hourly) is { Min: 1, Max: 7, SampleCount: 6 }, hourly);
    }

    [SkippableFact]
    public async Task Samples_come_oldest_first()
    {
        server.Require(Preparation.Trends);

        var values = await server.MetricsAsync(Host, "Load", hours: 6, samples: true);
        var hourly = await server.MetricsAsync(Host, "Load", hours: 24, samples: true);

        Check.That(Only(values).Samples!.Select(s => s.Value).SequenceEqual([10, 20, 60, 40, 50, 5]), values);
        Check.That(Only(hourly).Samples!.Select(s => s.Value).SequenceEqual([30, 45, 5]), hourly);
    }

    [SkippableFact]
    public async Task Text_and_missing_values_are_told_apart()
    {
        server.Require(Preparation.Trends);

        var text = await server.MetricsAsync(Host, "Release");
        var never = await server.MetricsAsync(Host, "Never");

        Check.That(Only(text) is { Source: "last_value", LastText: "release 4.2", Last: null, LastValueAt: not null }, text);
        // Zabbix answers with value "0" at time 0 here.
        Check.That(Only(never) is { Source: "last_value", LastText: null, Last: null, LastValueAt: null }, never);
    }

    [SkippableFact]
    public async Task Harmless_key_parameters_are_shown()
    {
        server.Require(Preparation.Trends);

        var result = await server.MetricsAsync(Host, "vfs.fs");

        Check.Equal("vfs.fs.size[/data,pused]", Only(result).Key, result);
        Check.Near(12.5, Only(result).Last, result);
    }

    [SkippableFact]
    public async Task Macros_in_item_names_are_resolved()
    {
        server.Require();
        Skip.If(server.Version < new Version(7, 0), "Resolved item names exist since 7.0.");

        // Written by the server, some time after the item was created.
        var result = await Eventually.GetAsync(
            () => server.MetricsAsync(Host, "volume data"), r => r.Series.Count > 0, TimeSpan.FromMinutes(1), "the item name is resolved");

        Check.Equal("Volume data", Only(result).Name, result);
    }

    [SkippableFact]
    public async Task An_ambiguous_host_is_refused_with_the_candidates()
    {
        server.Require();

        var error = await Assert.ThrowsAsync<McpException>(() => server.MetricsAsync("apitest-srv"));

        Assert.Contains("API Test 1, API Test 10", error.Message);
    }
}
