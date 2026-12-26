using System.Globalization;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace AiOps.Mcp.Tests;

public class ZabbixMetricsToolTests
{
    /// <summary>2026-09-17 10:30:00 UTC, half way into an hour.</summary>
    private static readonly DateTimeOffset Now = new(2026, 9, 17, 10, 30, 0, TimeSpan.Zero);
    private static readonly long End = Now.ToUnixTimeSeconds();
    private static readonly long ThisHour = End - 1800;

    private static string Item(string id, int type = 0, string history = "31d", string trends = "365d", string last = "42.5", string name = "", string key = "system.cpu.util", string units = "%")
        => $$"""
            {"itemid":"{{id}}","name":"{{(name.Length > 0 ? name : "Item " + id)}}","key_":"{{key}}","units":"{{units}}","value_type":"{{type}}",
             "history":"{{history}}","trends":"{{trends}}","state":"0","error":"","lastvalue":"{{last}}","lastclock":"{{End - 30}}"}
            """;

    private static FakeZabbix Zabbix(params string[] items) => new FakeZabbix("7.0.5")
        .On("host.get", """[{"hostid":"10084","host":"lnx01","name":"Linux 01"}]""")
        .On("item.get", $"[{string.Join(",", items)}]");

    private static string Value(string item, long clock, string value) => $$"""{"itemid":"{{item}}","clock":"{{clock}}","value":"{{value}}"}""";

    private static string Trend(string item, long clock, int count, string min, string avg, string max)
        => $$"""{"itemid":"{{item}}","clock":"{{clock}}","num":"{{count}}","value_min":"{{min}}","value_avg":"{{avg}}","value_max":"{{max}}"}""";

    private static Task<GetZabbixMetricsResult> Read(FakeZabbix zabbix, int hours, int maxSeries = 50, bool samples = false, string? item = null)
        => ZabbixMetricsTool.ReadAsync(zabbix.Api, "lnx01", item, hours, maxSeries, samples, Now, CancellationToken.None);

    [Theory]
    [InlineData(6, "31d", "365d", "History")]
    [InlineData(7, "31d", "365d", "Trends")]
    [InlineData(6, "1h", "365d", "Trends")]          // history is gone before the window starts
    [InlineData(1, "0", "365d", "Trends")]
    [InlineData(1, "1h", "365d", "History")]
    [InlineData(720, "31d", "0", "History")]         // nothing else exists
    [InlineData(720, "1d", "0", "History")]
    [InlineData(720, "31d", "7d", "History")]        // trends are gone before the window starts
    [InlineData(720, "14d", "7d", "History")]        // neither covers it: the one reaching further back
    [InlineData(720, "7d", "14d", "Trends")]
    [InlineData(1, "0", "0", "None")]
    [InlineData(6, "{$HISTORY}", "{$TRENDS}", "History")]
    [InlineData(24, "{$HISTORY}", "{$TRENDS}", "Trends")]
    public void The_source_depends_on_window_and_retention(int hours, string history, string trends, string expected)
        => Assert.Equal(expected, ZabbixMetricsTool.ChooseSource(hours, ZabbixJson.Period(history), ZabbixJson.Period(trends)).ToString());

    [Fact]
    public async Task A_short_window_is_summarized_from_history_one_request_per_value_type()
    {
        var zabbix = Zabbix(Item("1"), Item("2", type: 3, last: "7", units: "B")).On("history.get", p => p.GetProperty("history").GetInt32() == 0
            ? $"[{Value("1", End - 60, "0.5")},{Value("1", End - 120, "2.5")},{Value("1", End - 180, "1.5")}]"
            : $"[{Value("2", End - 60, "7")}]");

        var result = await Read(zabbix, hours: 2);

        Assert.Equal("ok", result.Status);
        Assert.Equal("Linux 01", result.Host);
        Assert.Equal(Now.AddHours(-2), result.WindowStart);
        var cpu = result.Series[0];
        Assert.Equal(("history", 3L, 0.5, 1.5, 2.5), (cpu.Source, cpu.SampleCount, cpu.Min!.Value, cpu.Avg!.Value, cpu.Max!.Value));
        Assert.Equal((42.5, "%"), (cpu.Last!.Value, cpu.Units));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(End - 180), cpu.FirstSampleAt);
        Assert.Null(cpu.Samples);
        Assert.Equal(7, result.Series[1].Avg);

        Assert.Equal([0, 3], zabbix.To("history.get").Select(r => r.Params.GetProperty("history").GetInt32()));
        Assert.All(zabbix.To("history.get"), r =>
        {
            Assert.Equal(End - 7200, r.Params.GetProperty("time_from").GetInt64());
            Assert.Equal(ZabbixMetricsTool.MaxRowsPerRequest + 1, r.Params.GetProperty("limit").GetInt32());
            Assert.Equal("DESC", r.Params.GetProperty("sortorder").GetString());
        });
        Assert.Empty(zabbix.To("trend.get"));
    }

    [Fact]
    public async Task A_long_window_uses_trends_and_takes_the_newest_two_hours_from_history()
    {
        var zabbix = Zabbix(Item("1"))
            .On("trend.get", $"[{Trend("1", ThisHour - 7200, 60, "1", "2", "3")},{Trend("1", ThisHour - 24 * 3600, 30, "0.5", "5", "9")}]")
            .On("history.get", $"[{Value("1", End - 60, "97")},{Value("1", End - 120, "3")}]");

        var series = Assert.Single((await Read(zabbix, hours: 24)).Series);

        // The spike a minute ago is in no trend row yet; it has to be in the maximum anyway.
        Assert.Equal(("trends", 92L, 0.5, 97d), (series.Source, series.SampleCount, series.Min!.Value, series.Max!.Value));
        Assert.Equal((60 * 2 + 30 * 5 + 97 + 3) / 92d, series.Avg!.Value, 10);

        var trends = zabbix.To("trend.get").Single().Params;
        var history = zabbix.To("history.get").Single().Params;
        // Starts on the hour, and the two sources neither overlap nor leave a gap.
        Assert.Equal(ThisHour - 24 * 3600, trends.GetProperty("time_from").GetInt64());
        Assert.Equal(ThisHour - 3600 - 1, trends.GetProperty("time_till").GetInt64());
        Assert.Equal(ThisHour - 3600, history.GetProperty("time_from").GetInt64());
        Assert.False(trends.TryGetProperty("sortfield", out _));
    }

    [Fact]
    public async Task Items_without_raw_values_use_trends_up_to_now()
    {
        var zabbix = Zabbix(Item("1", history: "0")).On("trend.get", $"[{Trend("1", ThisHour - 3600, 60, "1", "2", "3")}]");

        var series = Assert.Single((await Read(zabbix, hours: 3)).Series);

        Assert.Equal(("trends", 60L), (series.Source, series.SampleCount));
        Assert.Equal(End, zabbix.To("trend.get").Single().Params.GetProperty("time_till").GetInt64());
        Assert.Empty(zabbix.To("history.get"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(24)]
    public async Task Items_with_one_hour_of_raw_values_still_show_the_running_hour(int hours)
    {
        var zabbix = Zabbix(Item("1", history: "1h"))
            .On("trend.get", $"[{Trend("1", ThisHour - 3600, 60, "1", "2", "3")}]")
            .On("history.get", $"[{Value("1", End - 60, "97")}]");

        var series = Assert.Single((await Read(zabbix, hours)).Series);

        Assert.Equal(("trends", 61L, 97d), (series.Source, series.SampleCount, series.Max!.Value));
        Assert.Equal(ThisHour - 1, zabbix.To("trend.get").Single().Params.GetProperty("time_till").GetInt64());
        Assert.Equal(ThisHour, zabbix.To("history.get").Single().Params.GetProperty("time_from").GetInt64());
    }

    [Theory]
    [InlineData("31d", "7d", 720, "ok")]
    [InlineData("14d", "7d", 720, "partial")]
    [InlineData("1h", "7d", 720, "partial")]
    [InlineData("1d", "0", 720, "partial")]
    [InlineData("1d", "0", 24, "ok")]
    [InlineData("{$HISTORY}", "{$TRENDS}", 720, "ok")]
    public async Task Statistics_that_cannot_reach_the_start_of_the_window_are_partial(string history, string trends, int hours, string expected)
    {
        var zabbix = Zabbix(Item("1", history: history, trends: trends))
            .On("trend.get", $"[{Trend("1", ThisHour - 7200, 60, "1", "2", "3")}]")
            .On("history.get", $"[{Value("1", End - 60, "2")}]");

        var result = await Read(zabbix, hours);

        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == "partial", result.Error?.Contains("firstSampleAt", StringComparison.Ordinal) ?? false);
    }

    [Fact]
    public async Task An_hourly_average_is_never_reported_as_the_last_value()
    {
        // Stopped 30 hours ago. An hour with values from 0 to 100 averages 50, which nobody measured.
        var stopped = Item("1").Replace($"\"lastclock\":\"{End - 30}\"", "\"lastclock\":\"0\"", StringComparison.Ordinal);
        var zabbix = Zabbix(stopped).On("trend.get", $"[{Trend("1", ThisHour - 30 * 3600, 60, "0", "50", "100")}]");

        var series = Assert.Single((await Read(zabbix, hours: 48)).Series);

        Assert.Equal(50, series.Avg);
        Assert.Null(series.Last);
        Assert.Null(series.LastValueAt);

        // A raw value from before Zabbix's display period was measured.
        zabbix = Zabbix(stopped.Replace("365d", "0", StringComparison.Ordinal)).On("history.get", $"[{Value("1", End - 30 * 3600, "7")}]");
        series = Assert.Single((await Read(zabbix, hours: 48)).Series);
        Assert.Equal((7d, DateTimeOffset.FromUnixTimeSeconds(End - 30 * 3600)), (series.Last, series.LastValueAt));
    }

    [Fact]
    public async Task Values_too_large_to_average_do_not_break_the_answer()
    {
        var zabbix = Zabbix(Item("1"), Item("2")).On("history.get",
            $"[{Value("1", End - 60, "1e308")},{Value("1", End - 90, "1e308")},{Value("2", End - 60, "3")}]");

        var result = await Read(zabbix, hours: 1);

        // Infinity cannot be written as JSON, so one such item would cost the caller all the others.
        JsonSerializer.Serialize(result);
        Assert.Equal((null, 1e308), (result.Series[0].Avg, result.Series[0].Max));
        Assert.Equal(3, result.Series[1].Avg);
    }

    [Fact]
    public async Task Too_many_raw_values_fall_back_to_trends()
    {
        var full = "[" + string.Join(",", Enumerable.Repeat(Value("1", End - 60, "1000"), ZabbixMetricsTool.MaxRowsPerRequest + 1)) + "]";
        var zabbix = Zabbix(Item("1"))
            .On("history.get", p => p.GetProperty("time_from").GetInt64() == End - 6 * 3600 ? full : $"[{Value("1", End - 60, "4")}]")
            .On("trend.get", $"[{Trend("1", ThisHour - 7200, 60, "1", "2", "3")}]");

        var result = await Read(zabbix, hours: 6);

        // Nothing of the cut answer may remain in the statistics.
        var series = Assert.Single(result.Series);
        Assert.Equal(("ok", "trends", 61L, 4d), (result.Status, series.Source, series.SampleCount, series.Max!.Value));
    }

    [Fact]
    public async Task Too_many_raw_values_without_trends_are_partial()
    {
        var full = "[" + string.Join(",", Enumerable.Repeat(Value("1", End - 60, "5"), ZabbixMetricsTool.MaxRowsPerRequest + 1)) + "]";

        var result = await Read(Zabbix(Item("1", trends: "0")).On("history.get", full), hours: 6);

        Assert.Equal("partial", result.Status);
        Assert.Contains("firstSampleAt", result.Error);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(End - 60), result.Series[0].FirstSampleAt);
        Assert.Contains("firstSampleAt", JsonSerializer.Serialize(result.Series[0], JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task A_failed_read_is_reported_next_to_a_cut_one()
    {
        var full = "[" + string.Join(",", Enumerable.Repeat(Value("1", End - 60, "5"), ZabbixMetricsTool.MaxRowsPerRequest + 1)) + "]";
        var zabbix = Zabbix(Item("1", trends: "0"), Item("2")).On("history.get", full)
            .On("trend.get", _ => new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" });

        var result = await Read(zabbix, hours: 24);

        // Without the second message "last_value" would say that nothing is stored for item 2.
        Assert.Equal(("partial", "last_value"), (result.Status, result.Series[1].Source));
        Assert.Contains("firstSampleAt", result.Error);
        Assert.Contains("No response within 30 s.", result.Error);
    }

    [Fact]
    public async Task Trend_requests_are_split_so_that_their_limit_is_never_reached()
    {
        var zabbix = Zabbix(Enumerable.Range(0, 100).Select(i => Item(i.ToString(CultureInfo.InvariantCulture), history: "0")).ToArray());

        await Read(zabbix, hours: 720, maxSeries: 100);

        Assert.All(zabbix.To("trend.get"), r => Assert.True(
            r.Params.GetProperty("itemids").GetArrayLength() * 721 < r.Params.GetProperty("limit").GetInt32()));
        Assert.Equal(100, zabbix.To("trend.get").Sum(r => r.Params.GetProperty("itemids").GetArrayLength()));
    }

    [Fact]
    public async Task Text_items_return_the_cut_last_value_and_no_statistics()
    {
        var zabbix = Zabbix(
            Item("1", type: 4, last: new string('t', 5000), units: ""),
            Item("2", type: 5, last: "iVBORw0KGgo=", units: ""));

        var result = await Read(zabbix, hours: 24);

        Assert.Equal(("last_value", 0L), (result.Series[0].Source, result.Series[0].SampleCount));
        Assert.Equal(ZabbixTools.MaxValueLength, result.Series[0].LastText!.Length);
        Assert.Null(result.Series[0].Last);
        Assert.Null(result.Series[0].Min);
        Assert.Null(result.Series[1].LastText);
        Assert.Empty(zabbix.To("history.get"));
        Assert.Empty(zabbix.To("trend.get"));
    }

    [Fact]
    public async Task Samples_are_the_newest_two_hundred_oldest_first()
    {
        var values = "[" + string.Join(",", Enumerable.Range(0, 300).Select(i => Value("1", End - 10 * i, i.ToString(CultureInfo.InvariantCulture)))) + "]";

        var series = Assert.Single((await Read(Zabbix(Item("1")).On("history.get", values), hours: 1, samples: true)).Series);

        Assert.Equal(300, series.SampleCount);
        Assert.Equal(ZabbixMetricsTool.MaxSamplesPerSeries, series.Samples!.Count);
        Assert.Equal((199d, 0d), (series.Samples[0].Value, series.Samples[^1].Value));
    }

    [Theory]
    [InlineData("6.0.40", new[] { "name", "key_" })]
    [InlineData("7.0.5", new[] { "name", "key_", "name_resolved" })]
    public async Task Item_text_matches_name_or_key(string version, string[] fields)
    {
        var zabbix = new FakeZabbix(version).On("host.get", """[{"hostid":"10084","host":"lnx01","name":"lnx01"}]""");

        await Read(zabbix, hours: 1, item: " cpu ", maxSeries: 5);

        // The first request only selects. Nothing matches here, so no second one reads values.
        var sent = zabbix.To("item.get").Single().Params;
        Assert.Equal(fields, sent.GetProperty("search").EnumerateObject().Select(p => p.Name));
        Assert.All(sent.GetProperty("search").EnumerateObject(), p => Assert.Equal("cpu", p.Value.GetString()));
        Assert.True(sent.GetProperty("searchByAny").GetBoolean());
        Assert.Equal(ZabbixMetricsTool.MaxItemMatches + 1, sent.GetProperty("limit").GetInt32());
        Assert.Equal(version != "6.0.40", sent.GetProperty("output").EnumerateArray().Any(f => f.GetString() == "name_resolved"));
    }

    /// <summary>Selects like item.get: by id, or by text in any of the fields, ignoring case.</summary>
    private static Func<JsonElement, string> Search(params string[] items) => p => "[" + string.Join(",", items.Where(item =>
    {
        var row = JsonDocument.Parse(item).RootElement;
        return p.TryGetProperty("itemids", out var ids)
            ? ids.EnumerateArray().Any(id => id.GetString() == row.GetProperty("itemid").GetString())
            : p.GetProperty("search").EnumerateObject().Any(f => row.TryGetProperty(f.Name, out var value)
                && value.GetString()!.Contains(f.Value.GetString()!, StringComparison.OrdinalIgnoreCase));
    })) + "]";

    [Fact]
    public async Task Item_text_never_matches_the_hidden_part_of_a_key()
    {
        const string Key = "mysql.ping[tcp://db01,monitor,Placeholder1]";
        var zabbix = Zabbix().On("item.get", Search(
            Item("1", type: 4, name: "MySQL ping", key: Key),
            Item("2", type: 4, name: "MySQL ping 2", key: Key),
            Item("3", type: 4, name: "Number of processes", key: "proc.num[monitor]")));

        // A match, or just "truncated", would confirm a guess, and the password could be found letter by letter.
        foreach (var guess in new[] { "Placeholder1", "mysql.ping[t", "tcp://db01,monitor,P" })
        {
            var guessed = await Read(zabbix, hours: 1, maxSeries: 1, item: guess);
            Assert.Equal(("ok", false, 0), (guessed.Status, guessed.Truncated, guessed.Series.Count));
        }

        // What is shown still matches, and hidden matches take no place in the list.
        Assert.Equal(["3"], (await Read(zabbix, hours: 1, maxSeries: 1, item: "monitor")).Series.Select(s => s.ItemId));
        Assert.Equal(["1", "2"], (await Read(zabbix, hours: 1, item: "MYSQL.PING[")).Series.Select(s => s.ItemId));
        var capped = await Read(zabbix, hours: 1, maxSeries: 1, item: "ping");
        Assert.Equal((true, "1"), (capped.Truncated, Assert.Single(capped.Series).ItemId));
    }

    [Fact]
    public async Task Item_text_finds_a_turkish_name_in_capitals()
    {
        // PHP and the database turn the dotless i into "I". An ordinal comparison alone does not.
        var zabbix = Zabbix(Item("1", type: 4, name: "Ba\u011flant\u0131 say\u0131s\u0131", key: "mysql.connections[Placeholder1]"));

        Assert.Single((await Read(zabbix, hours: 1, item: "BA\u011eLANTI SAYISI")).Series);
    }

    /// <summary>With history in Elasticsearch, trend.get before 8.0 names the values the other way round and ignores "output".</summary>
    [Fact]
    public async Task Trend_rows_from_elasticsearch_are_understood()
    {
        var zabbix = Zabbix(Item("1")).On("trend.get",
            $$"""[{"itemid":"1","clock":"{{ThisHour - 7200}}","num":60,"min_value":0,"avg_value":50,"max_value":100}]""");

        var series = Assert.Single((await Read(zabbix, hours: 24)).Series);

        Assert.Equal((60L, 0d, 50d, 100d), (series.SampleCount, series.Min!.Value, series.Avg!.Value, series.Max!.Value));
    }

    [Fact]
    public async Task Item_list_is_capped_and_lower_with_samples()
    {
        var zabbix = Zabbix(Enumerable.Range(0, 11).Select(i => Item(i.ToString(CultureInfo.InvariantCulture), type: 4)).ToArray());

        var result = await ZabbixMetricsTool.GetZabbixMetrics(
            zabbix.Api, zabbix.Options, NullLoggerFactory.Instance, "lnx01", max_series: 5000, include_samples: true);

        Assert.True(result.Truncated);
        Assert.Equal(ZabbixMetricsTool.MaxSeriesCeilingWithSamples, result.Series.Count);
    }

    [Fact]
    public async Task An_ambiguous_or_unknown_host_is_refused_with_the_candidates()
    {
        var zabbix = new FakeZabbix("7.0.5").On("host.get", p => p.TryGetProperty("filter", out _)
            ? "[]" : """[{"hostid":"1","host":"lnx01a","name":"lnx01a"},{"hostid":"2","host":"lnx01b","name":"lnx01b"}]""");

        Assert.Contains("lnx01a, lnx01b", (await Assert.ThrowsAsync<McpException>(() => Read(zabbix, 1))).Message);
        Assert.Contains("No Zabbix host", (await Assert.ThrowsAsync<McpException>(() => Read(zabbix.On("host.get", "[]"), 1))).Message);
        Assert.Empty(zabbix.To("item.get"));
    }

    [Fact]
    public async Task A_failed_value_request_keeps_the_last_values_and_stops()
    {
        var zabbix = Zabbix(Item("1"), Item("2", type: 3))
            .On("trend.get", _ => new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" });

        var result = await Read(zabbix, hours: 24);

        Assert.Equal("partial", result.Status);
        Assert.Contains("No response within 30 s", result.Error);
        Assert.All(result.Series, s => Assert.Equal(("last_value", 42.5), (s.Source, s.Last)));
        Assert.Empty(zabbix.To("history.get"));
    }

    [Fact]
    public async Task Numbers_are_read_the_same_under_turkish_culture()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            // tr-TR would read "0.25" as 25 and could not match "ICMP" against "icmp".
            var zabbix = Zabbix(Item("1", last: "0.25", key: "icmpping")).On("history.get", $"[{Value("1", End - 60, "0.25")},{Value("1", End - 90, "1.5e-3")}]")
                .On("host.get", """[{"hostid":"1","host":"LINUX-ICMP","name":"LINUX-ICMP"},{"hostid":"2","host":"linux-icmp-2","name":"linux-icmp-2"}]""");

            var result = await ZabbixMetricsTool.ReadAsync(zabbix.Api, "linux-icmp", null, 1, 5, false, Now, CancellationToken.None);

            Assert.Equal("LINUX-ICMP", result.Host);
            Assert.Equal((0.25, 0.0015, 0.25), (result.Series[0].Last, result.Series[0].Min, result.Series[0].Max));
            Assert.Equal("last(/a/custom[...])>1", ZabbixJson.DisplayExpression("last(/a/custom[I])>1"));
            Assert.Equal(604800, ZabbixJson.Period("7d"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
