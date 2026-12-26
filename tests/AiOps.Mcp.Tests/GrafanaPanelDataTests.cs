using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Secrets;
using AiOps.Mcp.Tools.Grafana;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using NSubstitute;

namespace AiOps.Mcp.Tests;

public class GrafanaPanelDataTests
{
    private static readonly DateTimeOffset From = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddHours(1);

    private const string Prom = """{"type":"prometheus","uid":"prom1"}""";
    private const string Sql = """{"type":"mssql","uid":"sql1"}""";
    private const string Mixed = """{"type":"datasource","uid":"-- Mixed --"}""";

    private const string EmptyResult = """{"results":{"A":{"status":200,"frames":[]}}}""";

    /// <summary>A dashboard with one panel (id 2).</summary>
    private static FakeGrafana Api(string targets, string datasource = Prom, string variables = "", string panel = "", string type = "timeseries")
        => new FakeGrafana()
            .On("api/dashboards/uid/dash1", $$"""
                {"meta":{"folderTitle":"Windows"},"dashboard":{"uid":"dash1","title":"Hosts","templating":{"list":[{{variables}}]},
                 "panels":[{"id":2,"type":"{{type}}","title":"P","datasource":{{datasource}},"targets":[{{targets}}]{{panel}} }] } }
                """)
            .On("api/datasources", GrafanaDashboardToolsTests.DataSources)
            .On("api/ds/query", EmptyResult);

    private static string Target(string field, string text, string more = "")
        => $$"""{"refId":"A",{{JsonSerializer.Serialize(field)}}:{{JsonSerializer.Serialize(text)}}{{more}}}""";

    private static Task<GetGrafanaPanelDataResult> Call(
        FakeGrafana api, object? variables = null, int maxSeries = 50, bool samples = false, int panel = 2)
        => GrafanaDashboardTools.GetGrafanaPanelData(api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", panel,
            start: From, end: To, max_series: maxSeries, include_samples: samples,
            variables: variables is null ? null : JsonSerializer.SerializeToElement(variables).Deserialize<Dictionary<string, JsonElement>>());

    /// <summary>The value of one field of the first query that was sent.</summary>
    private static async Task<string?> Sent(FakeGrafana api, string field, object? variables = null)
    {
        await Call(api, variables);
        return Assert.Single(api.Posts).GetProperty("queries")[0].GetProperty(field).GetString();
    }

    private static async Task<string> Rejected(FakeGrafana api, object variables)
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Call(api, variables));
        Assert.Empty(api.Posts);
        return error.Message;
    }

    private const string Instance = """{"name":"instance","type":"query","options":[],"current":{"text":"srv01:9182","value":"srv01:9182"}}""";
    private const string Hosts = """{"name":"host","type":"query","multi":true,"includeAll":true,"options":[{"text":"All","value":"$__all"},{"text":"Server 1","value":"srv.01"},{"text":"Server 2","value":"srv'02"}],"current":{"text":["Server 1"],"value":["srv.01"]}}""";
    private const string Db = """{"name":"db","type":"query","options":[{"text":"Sales","value":"sales"},{"text":"O'Hara","value":"o'hara"}],"current":{"text":"Sales","value":"sales"}}""";

    // ---- what is sent ----

    [Fact]
    public async Task Sends_the_stored_query_to_the_resolved_source_with_a_bounded_window()
    {
        var api = Api(Target("expr", "rate(x[$__rate_interval])", ""","exemplar":true,"datasourceId":3,"timeRange":{"from":"now-5y","to":"now"},"datasource":{"type":"mssql","uid":"sql1"}"""));

        await Call(api);

        var post = Assert.Single(api.Posts);
        Assert.Equal(From.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), post.GetProperty("from").GetString());
        Assert.Equal(To.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), post.GetProperty("to").GetString());
        var query = post.GetProperty("queries")[0];
        Assert.Equal("""{"type":"prometheus","uid":"prom1"}""", query.GetProperty("datasource").GetRawText()); // the panel's, not the stale copy
        Assert.Equal("rate(x[$__rate_interval])", query.GetProperty("expr").GetString()); // expanded by the backend
        Assert.Equal(15000, query.GetProperty("intervalMs").GetInt64());
        Assert.Equal(GrafanaDashboardTools.MaxDataPoints, query.GetProperty("maxDataPoints").GetInt32());
        Assert.False(query.GetProperty("exemplar").GetBoolean());
        Assert.False(query.TryGetProperty("datasourceId", out _));
        Assert.False(query.TryGetProperty("timeRange", out _));
    }

    /// <summary>What the common editors store: arrays of objects and numbers next to the query text.</summary>
    [Theory]
    [InlineData(Sql, """{"refId":"A","format":"table","rawQuery":true,"rawSql":"SELECT '$db'","sql":{"columns":[{"parameters":[],"type":"function"}],"groupBy":[{"property":{"type":"string"},"type":"groupBy"}],"limit":50}}""")]
    [InlineData("""{"type":"elasticsearch","uid":"es1"}""", """{"refId":"A","query":"h:$db","metrics":[{"id":"1","type":"count"}],"bucketAggs":[{"id":"2","type":"terms","settings":{"size":"10"}}],"n":[1,[true,null]]}""")]
    [InlineData(Prom, """{"refId":"A","expr":"up{d=\"$db\"}"},{"refId":"C","datasource":{"type":"__expr__","uid":"__expr__"},"type":"threshold","expression":"A","conditions":[{"evaluator":{"params":[80,0],"type":"gt"},"query":{"params":["$db"]}}]}""")]
    public async Task Nested_arrays_of_a_stored_query_survive(string datasource, string targets)
    {
        var api = Api(targets, datasource, Db);

        await Call(api);

        var sent = Assert.Single(api.Posts).GetProperty("queries").EnumerateArray().ToList();
        var stored = JsonDocument.Parse($"[{targets.Replace("$db", "sales", StringComparison.Ordinal)}]").RootElement.EnumerateArray().ToList();
        Assert.Equal(stored.Count, sent.Count);
        foreach (var (before, after) in stored.Zip(sent))
        {
            foreach (var property in before.EnumerateObject().Where(p => p.Name != "datasource"))
                Assert.True(JsonElement.DeepEquals(property.Value, after.GetProperty(property.Name)), property.Name);
        }
    }

    [Fact]
    public async Task Looks_back_the_given_number_of_hours()
    {
        var api = Api(Target("expr", "up"));

        var usual = await GrafanaDashboardTools.GetGrafanaPanelData(api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 2);
        var given = await GrafanaDashboardTools.GetGrafanaPanelData(api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 2, hours: 6, end: To);

        Assert.Equal(TimeSpan.FromHours(1), usual.WindowEnd - usual.WindowStart);
        Assert.InRange(DateTimeOffset.UtcNow - usual.WindowEnd, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        Assert.Equal((To.AddHours(-6), To), (given.WindowStart, given.WindowEnd));
        Assert.Equal(To.AddHours(-6).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), api.Posts[1].GetProperty("from").GetString());
        await Assert.ThrowsAsync<McpException>(() => GrafanaDashboardTools.GetGrafanaPanelData(
            api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 2, end: DateTimeOffset.MinValue));
    }

    [Fact]
    public async Task Samples_lower_the_number_of_points_asked_for()
    {
        var api = Api(Target("expr", "up"));

        await Call(api, samples: true);

        var query = api.Posts[0].GetProperty("queries")[0];
        Assert.Equal(GrafanaFrames.MaxSamplesPerSeries, query.GetProperty("maxDataPoints").GetInt32());
        Assert.Equal(60_000, query.GetProperty("intervalMs").GetInt64());
    }

    /// <summary>Counts per bucket depend on it, so the bucket has to be the one the panel uses.</summary>
    [Theory]
    [InlineData("sql1", null, null, 60)] // the SQL default
    [InlineData("sql2", null, null, 300)] // "Min time interval" of the data source
    [InlineData("sql2", "30s", null, 30)] // the panel wins
    [InlineData("sql2", "120", null, 120)] // no unit: seconds
    [InlineData("sql1", "$step", null, 3600)]
    [InlineData("sql1", ">$step", "1m", 60)]
    [InlineData("prom1", null, null, 15)]
    public async Task The_minimum_interval_comes_from_the_panel_or_the_source(string uid, string? panel, string? step, int seconds)
    {
        const string variable = """{"name":"step","type":"interval","query":"1m,1h","options":[],"current":{"text":"1h","value":"1h"}}""";
        var api = Api(Target("rawSql", "$__interval_ms"), $$"""{"uid":"{{uid}}"}""", variable, panel is null ? "" : $$""","interval":"{{panel}}" """)
            .On("api/datasources", """
                [{"uid":"sql1","name":"SQL","type":"mssql","jsonData":{}},{"uid":"sql2","name":"SQL 2","type":"mssql","jsonData":{"timeInterval":"5m"}},
                 {"uid":"prom1","name":"P","type":"prometheus","isDefault":true}]
                """);

        var result = await Call(api, step is null ? null : new { step });

        Assert.Equal(seconds * 1000, api.Posts[0].GetProperty("queries")[0].GetProperty("intervalMs").GetInt64());
        Assert.Equal(seconds, result.StepSeconds);
        Assert.DoesNotContain(result.Notes, n => n.Contains("minimum interval", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_minimum_interval_that_cannot_be_resolved_is_noted_and_takes_no_free_value()
    {
        var result = await Call(Api(Target("expr", "up"), panel: ""","interval":"$nope" """));
        Assert.Contains(result.Notes, n => n.Contains("minimum interval '$nope'", StringComparison.Ordinal));

        Assert.Contains("minimum interval", await Rejected(
            Api(Target("expr", "up"), variables: Instance, panel: ""","interval":"$instance" """), new { instance = "7h" }));

        var several = await Call(Api(Target("expr", "up"), panel: ""","interval":">$step" """,
            variables: """{"name":"step","type":"custom","query":"5m,1h","multi":true,"current":{"text":["5m","1h"],"value":["5m","1h"]}}"""));
        Assert.Equal((300, "5m"), (several.StepSeconds, several.Variables["step"]));
        Assert.Contains("only '5m' was used for the minimum interval", Assert.Single(several.Notes));
    }

    [Fact]
    public async Task Limits_the_time_range_and_honours_the_panel_interval()
    {
        var api = Api(Target("rawSql", "SELECT $__timeGroup(t, $__interval), $__interval_ms WHERE $__timeFilter(t) AND ms > ${__from} AND s < ${__to:date:seconds} AND d > '${__from:date:iso}'"),
            Sql, panel: ""","interval":"2h","maxDataPoints":100000""");

        var result = await GrafanaDashboardTools.GetGrafanaPanelData(api, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 2,
            start: To.AddDays(-400), end: To);

        Assert.Equal(To.AddDays(-30), result.WindowStart);
        Assert.Contains(result.Notes, n => n.Contains("shortened", StringComparison.Ordinal));
        var query = api.Posts[0].GetProperty("queries")[0];
        Assert.Equal(GrafanaDashboardTools.MaxDataPoints, query.GetProperty("maxDataPoints").GetInt32());
        var from = To.AddDays(-30);
        Assert.Equal(
            $"SELECT $__timeGroup(t, 3h), 10800000 WHERE $__timeFilter(t) AND ms > {from.ToUnixTimeMilliseconds()} AND s < {To.ToUnixTimeSeconds()} AND d > '2025-12-03T01:00:00.000Z'",
            query.GetProperty("rawSql").GetString());
    }

    // ---- variable syntax and formatting ----

    [Theory]
    [InlineData("up{i=\"$instance\"}", "up{i=\"srv01:9182\"}")]
    [InlineData("up{i=\"${instance}x\"}", "up{i=\"srv01:9182x\"}")]
    [InlineData("up{i=\"[[instance]]x\"}", "up{i=\"srv01:9182x\"}")]
    [InlineData("up{i=\"[[instance:raw]]\"}", "up{i=\"srv01:9182\"}")]
    [InlineData("up{i=~\"$host\"}", "up{i=~\"(srv\\\\.01|srv\\\\'02)\"}")]
    [InlineData("up{i=~\"${host:regex}\"}", "up{i=~\"(srv\\.01|srv'02)\"}")]
    [InlineData("${host:csv} ${host:pipe} ${host:glob}", "srv.01,srv'02 srv.01|srv'02 {srv.01,srv'02}")]
    [InlineData("${host:json} ${host:text}", "[\"srv.01\",\"srv'02\"] Server 1 + Server 2")]
    [InlineData("${host:singlequote} ${host:doublequote} ${host:sqlstring}", "'srv.01','srv\\'02' \"srv.01\",\"srv'02\" 'srv.01','srv''02'")]
    [InlineData("${host:percentencode} ${host:distributed} ${host:lucene}", "%7Bsrv.01%2Csrv%2702%7D srv.01,host=srv'02 (\"srv.01\" OR \"srv'02\")")]
    [InlineData("label_replace(up, \"a\", \"$1\", \"b\", \"(.*)$\")", "label_replace(up, \"a\", \"$1\", \"b\", \"(.*)$\")")]
    [InlineData("x[${__interval:raw}] [[__range]]", "x[${__interval}] ${__range}")]
    public async Task Replaces_every_notation(string stored, string expected)
        => Assert.Equal(expected, await Sent(Api(Target("expr", stored), variables: $"{Instance},{Hosts}"), "expr",
            new { host = new[] { "srv.01", "Server 2" } })); // the second one by its display text

    [Theory]
    [InlineData("SELECT * FROM t WHERE db = '$db'", "SELECT * FROM t WHERE db = 'o''hara'")]
    [InlineData("SELECT * FROM t WHERE h IN ($host)", "SELECT * FROM t WHERE h IN ('srv.01','srv''02')")]
    public async Task Sql_values_are_quoted_as_grafana_does(string stored, string expected)
        => Assert.Equal(expected, await Sent(Api(Target("rawSql", stored), Sql, $"{Db},{Hosts}"), "rawSql",
            new { db = "o'hara", host = new[] { "srv.01", "srv'02" } }));

    [Fact]
    public async Task Other_sources_get_their_own_default_format()
    {
        var variables = new { host = new[] { "srv.01", "srv'02" } };

        Assert.Equal("h:(\"srv.01\" OR \"srv'02\")", await Sent(Api(Target("query", "h:$host"), """{"type":"elasticsearch","uid":"es1"}""", Hosts), "query", variables));
        Assert.Equal("{h=~\"srv\\\\.01|srv\\\\'02\"}", await Sent(Api(Target("expr", "{h=~\"$host\"}"), """{"type":"loki","uid":"loki1"}""", Hosts), "expr", variables));
        Assert.Equal("app.{srv.01,srv'02}.cpu", await Sent(Api(Target("target", "app.$host.cpu"), """{"type":"graphite","uid":"gone"}""", Hosts), "target", variables));
    }

    /// <summary>A guessed list format matches nothing and looks like "no data": the Zabbix plugin wants a regex, others something else.</summary>
    [Fact]
    public async Task Several_values_are_not_sent_to_a_source_whose_list_format_is_unknown()
    {
        const string source = """{"type":"alexanderzobnin-zabbix-datasource","uid":"zbx"}""";
        const string target = """{"refId":"A","queryType":"0","host":{"filter":"$host"},"item":{"filter":"CPU utilization"}}""";

        foreach (var value in new object[] { "All", new[] { "srv.01", "srv'02" } })
        {
            var api = Api(target, source, Hosts);
            var result = await Call(api, new { host = value });
            Assert.Empty(api.Posts);
            Assert.Equal("skipped", result.Queries[0].Status);
            Assert.Contains("single value", result.Queries[0].Error);
        }

        var single = Api(target, source, Hosts);
        await Call(single, new { host = "srv.01" });
        Assert.Equal("srv.01", single.Posts[0].GetProperty("queries")[0].GetProperty("host").GetProperty("filter").GetString());
    }

    [Fact]
    public async Task All_uses_the_custom_value_or_the_saved_options_or_any_value()
    {
        const string custom = """{"name":"host","type":"query","multi":true,"includeAll":true,"allValue":"srv.*","options":[],"current":{"text":"All","value":"$__all"}}""";
        const string unsaved = """{"name":"host","type":"query","multi":true,"includeAll":true,"allValue":null,"options":[],"current":{"text":["All"],"value":["$__all"]}}""";

        Assert.Equal("up{h=~\"srv.*\"}", await Sent(Api(Target("expr", "up{h=~\"$host\"}"), variables: custom), "expr"));
        Assert.Equal("up{h=\"srv.*\"}", await Sent(Api(Target("expr", "up{h=\"$host\"}"), variables: Hosts.Replace("\"options\"", "\"allValue\":\"srv.*\",\"options\"", StringComparison.Ordinal)), "expr", new { host = "All" }));
        Assert.Equal("up{h=~\"(srv\\\\.01|srv\\\\'02)\"}", await Sent(Api(Target("expr", "up{h=~\"$host\"}"), variables: Hosts), "expr", new { host = "All" }));
        Assert.Equal("IN ('srv.01','srv''02')", await Sent(Api(Target("rawSql", "IN ($host)"), Sql, Hosts), "rawSql", new { host = "$__all" }));

        var api = Api(Target("expr", "up{h=~\"$host\"}"), variables: unsaved);
        var result = await Call(api);
        Assert.Equal("up{h=~\".+\"}", api.Posts[0].GetProperty("queries")[0].GetProperty("expr").GetString());
        Assert.Contains(result.Notes, n => n.Contains("any value", StringComparison.Ordinal));
        Assert.Equal("All", result.Variables["host"]);

        // Not a regex position, and not a language with one: nothing sensible to send.
        foreach (var other in new[] { Api(Target("expr", "topk($host, up)"), variables: unsaved), Api(Target("rawSql", "IN ($host)"), Sql, unsaved) })
        {
            var skipped = await Call(other);
            Assert.Empty(other.Posts);
            Assert.Equal(("error", "skipped"), (skipped.Status, skipped.Queries[0].Status));
            Assert.Contains("options are not saved", skipped.Queries[0].Error);
        }
    }

    [Fact]
    public async Task Interval_variables_resolve_auto_and_accept_only_their_options()
    {
        const string interval = """{"name":"step","type":"interval","query":"1m,10m","auto":true,"auto_count":30,"auto_min":"10s","options":[],"current":{"text":"auto","value":"$__auto_interval_step"}}""";

        Assert.Equal("rate(x[2m])", await Sent(Api(Target("expr", "rate(x[$step])"), variables: interval), "expr"));
        Assert.Equal("rate(x[10m])", await Sent(Api(Target("expr", "rate(x[$step])"), variables: interval), "expr", new { step = "10m" }));
        Assert.Contains("Saved values: 1m, 10m", await Rejected(Api(Target("expr", "rate(x[$step])"), variables: interval), new { step = "5y" }));
    }

    [Fact]
    public async Task A_variable_without_a_saved_selection_uses_its_first_option()
    {
        Assert.Equal("up{e=\"prod\"}", await Sent(
            Api(Target("expr", "up{e=\"$env\"}"), variables: """{"name":"env","type":"custom","query":"prod,test","current":{}}"""), "expr"));
    }

    /// <summary>
    /// "=" compares with one value. A list is written as the regex (a|b), which matches nothing
    /// there and would come back as "no data", or as everything behind "!=".
    /// </summary>
    [Theory]
    [InlineData("prom1", "up{host=\"$host\"}")]
    [InlineData("prom1", "up{host != \"${host}:9100\", job=~\"x\"}")]
    [InlineData("loki1", "{host=\"$host\"}")]
    [InlineData("loki1", "{app=\"iis\"} |= `$host`")]
    public async Task Several_values_are_not_compared_with_an_equals_sign(string uid, string stored)
    {
        const string saved = """{"name":"host","type":"query","multi":true,"includeAll":true,"options":[{"text":"srv01","value":"srv01"},{"text":"srv02","value":"srv02"}],"current":{"text":["srv01","srv02"],"value":["srv01","srv02"]}}""";
        foreach (var requested in new object?[] { null, new { host = new[] { "srv05", "srv06" } }, new { host = "All" } })
        {
            var api = Api(Target("expr", stored), $$"""{"uid":"{{uid}}"}""", saved, ""","repeat":"host" """);
            var result = await Call(api, requested);
            Assert.Empty(api.Posts);
            Assert.Equal(("error", "skipped"), (result.Status, result.Queries[0].Status));
            Assert.Contains("a single value", result.Queries[0].Error);
        }

        Assert.Equal(stored.Replace("${host}", "srv05", StringComparison.Ordinal).Replace("$host", "srv05", StringComparison.Ordinal),
            await Sent(Api(Target("expr", stored), $$"""{"uid":"{{uid}}"}""", saved), "expr", new { host = "srv05" }));
    }

    [Theory]
    [InlineData("up{job=\"node\",host=~\"$host\"}", "up{job=\"node\",host=~\"(srv\\\\.01|srv\\\\'02)\"}")]
    [InlineData("up{host=\"${host:pipe}\"}", "up{host=\"srv.01|srv'02\"}")] // the author's own choice
    [InlineData("label_replace(up, \"all\", \"$host\", \"\", \"\")", "label_replace(up, \"all\", \"(srv\\\\.01|srv\\\\'02)\", \"\", \"\")")]
    public async Task A_list_is_still_sent_where_it_can_match(string stored, string expected)
        => Assert.Equal(expected, await Sent(Api(Target("expr", stored), variables: Hosts), "expr", new { host = new[] { "srv.01", "srv'02" } }));

    private const string Influx = """{"type":"influxdb","uid":"influx1"}""";
    private const string InfluxSources = """
        [{"uid":"influx1","name":"Telegraf","type":"influxdb","jsonData":{"version":"InfluxQL"}},{"uid":"flux1","name":"Telegraf 2","type":"influxdb","jsonData":{"version":"Flux"}}]
        """;

    /// <summary>
    /// The InfluxDB plugin escapes the value of a single-value variable when "$name" stands between
    /// two slashes, but neither a number nor the notation "${name}".
    /// </summary>
    [Theory]
    [InlineData("Intel[R] 82574L", "WHERE nic =~ /^$nic$/ AND $timeFilter", @"WHERE nic =~ /^Intel\[R\] 82574L$/ AND $timeFilter")]
    [InlineData("/", "WHERE path =~ /^$nic$/", @"WHERE path =~ /^\/$/")]
    [InlineData("Intel[R] 82574L", "WHERE nic = '$nic' AND host =~ /srv/", "WHERE nic = 'Intel[R] 82574L' AND host =~ /srv/")]
    [InlineData("(?i)intel", "WHERE nic =~ /^${nic}$/", "WHERE nic =~ /^(?i)intel$/")]
    [InlineData("0|1", "WHERE nic =~ /^$nic$/", "WHERE nic =~ /^0|1$/")]
    public async Task An_influxql_regex_gets_an_escaped_value(string value, string stored, string expected)
    {
        var option = $$"""{"text":{{JsonSerializer.Serialize(value)}},"value":{{JsonSerializer.Serialize(value)}}}""";
        var api = Api(Target("query", stored), Influx, $$"""{"name":"nic","type":"query","options":[{{option}}],"current":{{option}}}""").On("api/datasources", InfluxSources);

        Assert.Equal(expected, await Sent(api, "query"));
    }

    /// <summary>The query builder keeps the regex of a tag in a field of its own.</summary>
    [Fact]
    public async Task An_influxql_regex_of_the_query_builder_gets_an_escaped_value()
    {
        var api = Api("""{"refId":"A","measurement":"win_net","tags":[{"key":"nic","operator":"=~","value":"/^$nic$/"},{"key":"nic","operator":"=","value":"$nic"}]}""",
            Influx, """{"name":"nic","type":"custom","query":"Intel[R]","current":{}}""").On("api/datasources", InfluxSources);

        await Call(api);

        Assert.Equal([@"/^Intel\[R\]$/", "Intel[R]"],
            api.Posts[0].GetProperty("queries")[0].GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("value").GetString()));
    }

    /// <summary>"All" without multi-value is a list; what it looks like is known only for a regex.</summary>
    [Fact]
    public async Task All_values_in_an_influxql_regex_are_a_group()
    {
        const string nic = """{"name":"nic","type":"custom","query":"Intel[R],lo","includeAll":true,"current":{"text":"All","value":"$__all"}}""";

        Assert.Equal(@"nic =~ /^(Intel\[R\]|lo)$/", await Sent(Api(Target("query", "nic =~ /^$nic$/"), Influx, nic).On("api/datasources", InfluxSources), "query"));

        var outside = Api(Target("query", "nic = '$nic'"), Influx, nic).On("api/datasources", InfluxSources);
        Assert.Contains("single value", (await Call(outside)).Queries[0].Error);
        Assert.Empty(outside.Posts);
    }

    /// <summary>One data source type, two languages: in Flux "(srv.01)" is a text like any other.</summary>
    [Fact]
    public async Task Flux_gets_the_plain_value_and_influxql_a_group()
    {
        const string flux = """filter(fn: (r) => r.host == "$host")""";

        Assert.Equal("""filter(fn: (r) => r.host == "srv.01")""", await Sent(
            Api(Target("query", flux), """{"type":"influxdb","uid":"flux1"}""", Hosts).On("api/datasources", InfluxSources), "query"));
        Assert.Equal(@"host =~ /^(srv\.01)$/", await Sent(
            Api(Target("query", "host =~ /^$host$/"), Influx, Hosts).On("api/datasources", InfluxSources), "query"));

        var several = Api(Target("query", flux), """{"type":"influxdb","uid":"flux1"}""", Hosts).On("api/datasources", InfluxSources);
        Assert.Contains("single value", (await Call(several, new { host = "All" })).Queries[0].Error);
        Assert.Empty(several.Posts);
    }

    /// <summary>With a backslash in it the name of a field is another name, and no document has it.</summary>
    [Fact]
    public async Task Elasticsearch_field_names_are_not_escaped()
    {
        const string target = """
            {"refId":"A","query":"host:$field","metrics":[{"id":"1","type":"avg","field":"$field"}],"bucketAggs":[{"id":"2","type":"terms","field":"$field"},
             {"id":"3","type":"filters","settings":{"filters":[{"query":"disk:$field","label":""}]}}]}
            """;
        var api = Api(target, """{"type":"elasticsearch","uid":"es1"}""", """{"name":"field","type":"custom","query":"app/load-1","current":{}}""");

        await Call(api);

        var sent = api.Posts[0].GetProperty("queries")[0];
        Assert.Equal(@"host:app\/load\-1", sent.GetProperty("query").GetString());
        Assert.Equal("app/load-1", sent.GetProperty("metrics")[0].GetProperty("field").GetString());
        Assert.Equal("app/load-1", sent.GetProperty("bucketAggs")[0].GetProperty("field").GetString());
        Assert.Equal(@"disk:app\/load\-1", sent.GetProperty("bucketAggs")[1].GetProperty("settings").GetProperty("filters")[0].GetProperty("query").GetString());

        var several = Api(target, """{"type":"elasticsearch","uid":"es1"}""", """{"name":"field","type":"custom","multi":true,"query":"a,b","current":{"text":["a","b"],"value":["a","b"]}}""");
        Assert.Contains("single value", (await Call(several)).Queries[0].Error);
        Assert.Empty(several.Posts);
    }

    [Fact]
    public async Task Both_sides_of_a_kql_join_are_not_variables()
    {
        const string join = "Perf | join kind=inner (Heartbeat) on $left.Computer == $right.Computer";

        foreach (var type in new[] { "grafana-azure-monitor-datasource", "grafana-azure-data-explorer-datasource" })
            Assert.Equal(join, await Sent(Api(Target("query", join), $$"""{"type":"{{type}}","uid":"az"}"""), "query"));

        var sql = Api(Target("rawSql", "SELECT '$left'"), Sql);
        Assert.Contains("$left (not defined", (await Call(sql)).Queries[0].Error);
        Assert.Empty(sql.Posts);
    }

    // ---- injection ----

    [Theory]
    [InlineData("sales'; DROP TABLE hosts; --")]
    [InlineData("sales' OR '1'='1")]
    [InlineData("SALES")]
    [InlineData("sales ")]
    [InlineData("salesx")] // harmless looking, but not a saved value: the query may use it unquoted
    [InlineData("1 UNION SELECT name FROM sys.sql_logins")]
    [InlineData("${__from}")]
    [InlineData("")]
    public async Task Sql_accepts_nothing_but_saved_values(string value)
    {
        var message = await Rejected(Api(Target("rawSql", "SELECT * FROM t WHERE db = '$db'"), Sql, Db), new { db = value });

        Assert.Contains("only values saved in the dashboard", message);
        Assert.Contains("sales, o'hara", message);
    }

    [Fact]
    public async Task One_unsaved_value_in_a_list_rejects_the_call()
        => await Rejected(Api(Target("rawSql", "IN ($host)"), Sql, Hosts), new { host = new[] { "srv.01", "x') OR 1=1 --" } });

    [Theory]
    [InlineData("a\"} or secret{x=\"")]
    [InlineData("a\\")]
    [InlineData(".*")]
    [InlineData("a|b")]
    [InlineData("srv01\n")]
    [InlineData("srv01`")]
    [InlineData("$db")]
    [InlineData("a{b}")]
    [InlineData("şube")]
    [InlineData("")]
    public async Task Prometheus_rejects_values_that_could_leave_the_string(string value)
        => Assert.Contains("not allowed", await Rejected(Api(Target("expr", "up{instance=\"$instance\"}"), variables: Instance), new { instance = value }));

    [Fact]
    public async Task Prometheus_accepts_new_plain_values_inside_quotes()
    {
        Assert.Equal("up{instance=\"srv-02.contoso.local:9182\"}", await Sent(
            Api(Target("expr", "up{instance=\"$instance\"}"), variables: Instance), "expr", new { instance = "srv-02.contoso.local:9182" }));
        Assert.Equal("up{h=~\"(srv\\\\.03|srv\\\\.04)\"}", await Sent(
            Api(Target("expr", "up{h=~\"$host\"}"), variables: Hosts), "expr", new { host = new[] { "srv.03", "srv.04" } }));
    }

    [Theory]
    [InlineData("node_load1", true)]
    [InlineData("5", true)]
    [InlineData("up-secret", false)]
    [InlineData("up or secret", false)]
    [InlineData("up/secret", false)]
    [InlineData("10y", false)]
    public async Task Outside_quotes_only_a_plain_name_or_number_is_accepted(string value, bool accepted)
    {
        var api = Api(Target("expr", "# it's a comment\nsum($instance{job=\"it's\"})"), variables: Instance);

        if (accepted)
            Assert.Equal($"# it's a comment\nsum({value}{{job=\"it's\"}})", await Sent(api, "expr", new { instance = value }));
        else
            Assert.Contains("outside quotes", await Rejected(api, new { instance = value }));
    }

    /// <summary>A number there is a duration, in seconds or with a stored unit, and would undo the limit on the time range.</summary>
    [Theory]
    [InlineData("rate(x[$window])", "315360000")]
    [InlineData("rate(x[${window}d])", "99999")]
    [InlineData("rate(x[5$window])", "y")]
    [InlineData("max_over_time(rate(x[5m])[30d:$window])", "0.001")]
    [InlineData("sum(x{a=\"]\"}) + rate(x[ $window ])", "7")]
    [InlineData("x offset $window", "315360000")]
    [InlineData("x OFFSET -${window}w", "9999")]
    [InlineData("x @ $window", "1")]
    public async Task A_time_range_takes_only_saved_values(string stored, string value)
    {
        const string window = """{"name":"window","type":"custom","query":"1m,5m,1h","current":{"text":"5m","value":"5m"}}""";

        foreach (var source in new[] { Prom, """{"type":"loki","uid":"loki1"}""" })
        {
            var message = await Rejected(Api(Target("expr", stored), source, window), new { window = value });
            Assert.Contains("time range", message);
            Assert.Contains("Saved values: 1m, 5m, 1h", message);
        }

        await Sent(Api(Target("expr", stored), variables: window), "expr", new { window = "1h" });
    }

    [Theory]
    [InlineData("rate(x{a=\"[\"}[5m]) > $limit", "rate(x{a=\"[\"}[5m]) > 80")]
    [InlineData("x offset 5m > $limit", "x offset 5m > 80")]
    [InlineData("x_offset > $limit", "x_offset > 80")]
    public async Task A_number_after_a_closed_range_is_still_accepted(string stored, string expected)
        => Assert.Equal(expected, await Sent(
            Api(Target("expr", stored), variables: """{"name":"limit","type":"textbox","query":"90","current":{"text":"90","value":"90"}}"""), "expr", new { limit = 80 }));

    [Theory]
    [InlineData("a", false)]
    [InlineData("a{x=\"", true)]
    [InlineData("a{x=\"\\\"", true)]
    [InlineData("a{x=\"\\\\\"", false)]
    [InlineData("a{x=`\\`", false)]
    [InlineData("a{x='\"", true)]
    [InlineData("# \"\n", false)]
    [InlineData("# \"", false)]
    public void Knows_where_a_string_literal_is_open(string query, bool open)
        => Assert.Equal(open, GrafanaInterpolator.PositionAfter(query) == GrafanaInterpolator.Position.StringLiteral);

    [Fact]
    public async Task A_dashboard_cannot_relax_the_rule_by_mislabelling_a_source()
    {
        // Grafana routes by uid: this query would reach the SQL Server.
        var api = Api(Target("expr", "SELECT '$instance'"), """{"type":"prometheus","uid":"sql1"}""", Instance);

        Assert.Contains("mssql", await Rejected(api, new { instance = "srv02" }));
    }

    [Fact]
    public async Task Without_a_verified_type_every_source_is_strict()
    {
        var api = Api(Target("expr", "up{instance=\"$instance\"}"), variables: Instance)
            .On("api/datasources", HttpStatusCode.Forbidden, """{"message":"Access denied"}""");

        Assert.Contains("type not verified", await Rejected(api, new { instance = "srv02" }));

        var result = await Call(api); // saved values still work
        Assert.Single(api.Posts);
        Assert.Contains(result.Notes, n => n.Contains("could not be verified", StringComparison.Ordinal));
    }

    [Fact]
    public async Task In_a_mixed_panel_the_strictest_query_decides()
    {
        var targets = $$"""{"refId":"A","datasource":{{Prom}},"expr":"up{i=\"$instance\"}"},{"refId":"B","datasource":{{Sql}},"rawSql":"SELECT '$instance'"}""";

        Assert.Contains("query B (mssql)", await Rejected(Api(targets, Mixed, Instance), new { instance = "srv02" }));
    }

    [Fact]
    public async Task Undefined_fixed_and_malformed_variables_are_rejected()
    {
        const string constant = """{"name":"db","type":"constant","query":"sales","hide":2}""";
        var target = Target("expr", "up{i=\"$instance\",db=\"$db\"}");

        Assert.Contains("It defines: instance", await Rejected(Api(target, variables: Instance), new { other = "x" }));
        Assert.Contains("defines none", await Rejected(Api(target), new { __interval = "x" }));
        Assert.Contains("Saved values: sales", await Rejected(Api(target, variables: $"{Instance},{constant}"), new { db = "hr" }));
        Assert.Contains("single value", await Rejected(Api(target, variables: Instance), new { instance = new[] { "a", "b" } }));
        Assert.Contains("no 'All' option", await Rejected(Api(target, variables: Instance), new { instance = "All" }));
        Assert.Contains("must be a string", await Rejected(Api(target, variables: Instance), new { instance = new { a = 1 } }));
        Assert.Contains("must be a string", await Rejected(Api(target, variables: Instance), new { instance = Array.Empty<string>() }));
        Assert.Contains("must be a string", await Rejected(Api(target, variables: Instance), new { instance = Enumerable.Range(0, 101) }));
    }

    // ---- data source selection ----

    [Fact]
    public async Task Datasource_variables_offer_only_matching_sources()
    {
        const string variable = """{"name":"ds","type":"datasource","query":"prometheus","regex":"/prometheus/i","current":{"text":"default","value":"default"},"options":[]}""";
        const string reference = """{"type":"prometheus","uid":"${ds}"}""";

        Assert.Equal("prom1", await SentSource(null));
        Assert.Equal("prom2", await SentSource(new { ds = "Prometheus DR" }));
        Assert.Equal("prom2", await SentSource(new { ds = "prom2" }));
        Assert.Contains("only values saved", await Rejected(Api(Target("expr", "up"), reference, variable), new { ds = "sql1" }));

        async Task<string?> SentSource(object? variables)
        {
            var api = Api(Target("expr", "up"), reference, variable);
            await Call(api, variables);
            return api.Posts[0].GetProperty("queries")[0].GetProperty("datasource").GetProperty("uid").GetString();
        }
    }

    [Theory]
    [InlineData("{}", "pa")] // nothing saved: the first by name, not the default source
    [InlineData("""{"text":"Elsewhere","value":"PBFA97CFB590B2093"}""", "pa")] // imported from another server
    [InlineData("""{"text":"Zeta Prom","value":"PBFA97CFB590B2093"}""", "pz")] // the same, but a source of that name exists
    [InlineData("""{"text":"Zeta Prom","value":"Zeta Prom"}""", "pz")] // Grafana 10 saved the name
    [InlineData("""{"text":"Zeta Prom","value":"pz"}""", "pz")]
    [InlineData("""{"text":"default","value":"default"}""", "pz")]
    public async Task A_datasource_variable_falls_back_like_grafana_and_says_so(string current, string uid)
    {
        var api = Api(Target("expr", "up"), """{"type":"prometheus","uid":"${ds}"}""",
                $$"""{"name":"ds","type":"datasource","query":"prometheus","current":{{current}},"options":[]}""")
            .On("api/datasources", """[{"uid":"pz","name":"Zeta Prom","type":"prometheus","isDefault":true},{"uid":"pa","name":"alpha Prom","type":"prometheus"}]""");

        var result = await Call(api);

        Assert.Equal(uid, api.Posts[0].GetProperty("queries")[0].GetProperty("datasource").GetProperty("uid").GetString());
        Assert.Equal(uid == "pa", result.Notes.Any(n => n.Contains("'alpha Prom' was used", StringComparison.Ordinal)));
    }

    /// <summary>Grafana queries the first of several selected sources too. The others must not pass for healthy or empty.</summary>
    [Theory]
    [InlineData("""{"text":["Prometheus","Prometheus DR"],"value":["prom1","prom2"]}""", false)]
    [InlineData("""{"text":["All"],"value":["$__all"]}""", false)]
    [InlineData("""{"text":"Prometheus DR","value":"prom2"}""", true)]
    public async Task Of_several_data_sources_one_is_queried_and_the_others_are_named(string current, bool pass)
    {
        var api = Api(Target("expr", "up == 0"), """{"type":"prometheus","uid":"${ds}"}""", SeveralSources(current), ""","repeat":"ds" """);

        var result = await Call(api, pass ? new { ds = new[] { "prom1", "Prometheus DR" } } : null);

        Assert.Equal("prom1", Assert.Single(Assert.Single(api.Posts).GetProperty("queries").EnumerateArray()).GetProperty("datasource").GetProperty("uid").GetString());
        Assert.Equal("prom1", result.Variables["ds"]);
        Assert.EndsWith("only 'Prometheus' was used for the data source selection. For the others call again with each of: Prometheus DR.", Assert.Single(result.Notes));
    }

    /// <summary>The dashboard was made elsewhere, or saved the same source by name.</summary>
    [Fact]
    public async Task All_with_one_existing_data_source_is_that_source()
    {
        var api = Api(Target("expr", "up"), "\"$ds\"", SeveralSources("""{"text":"All","value":"$__all"}""", "/^Prometheus$/"));

        var result = await Call(api);

        Assert.Equal("prom1", api.Posts[0].GetProperty("queries")[0].GetProperty("datasource").GetProperty("uid").GetString());
        Assert.Empty(result.Notes);
    }

    private static string SeveralSources(string current, string filter = "") => $$"""
        {"name":"ds","type":"datasource","query":"prometheus","regex":"{{filter}}","multi":true,"includeAll":true,"current":{{current}},
         "options":[{"text":"Prometheus","value":"Prometheus"},{"text":"Elsewhere","value":"PBFA97CFB590B2093"}]}
        """;

    [Fact]
    public async Task A_free_text_variable_cannot_choose_the_data_source()
        => Assert.Contains("only values saved", await Rejected(Api(Target("expr", "up"), "\"$instance\"", Instance), new { instance = "Prometheus" }));

    [Theory]
    [InlineData("null", "prom1")]
    [InlineData("\"Prometheus DR\"", "prom2")]
    [InlineData("\"default\"", "prom1")]
    [InlineData("""{"uid":"grafana","type":"datasource"}""", "grafana")]
    public async Task Resolves_old_and_new_references(string reference, string uid)
    {
        var api = Api(Target("expr", "up"), reference);
        await Call(api);
        Assert.Equal(uid, api.Posts[0].GetProperty("queries")[0].GetProperty("datasource").GetProperty("uid").GetString());
    }

    [Fact]
    public async Task Expressions_keep_query_references_and_bring_their_hidden_inputs()
    {
        const string expression = """{"refId":"C","datasource":{"type":"__expr__","uid":"-100"},"type":"math","expression":"$A + ${B} * $factor"}""";
        var targets = $$"""{"refId":"A","expr":"a"},{"refId":"B","expr":"b","hide":true},{{expression}}""";
        var api = Api(targets, variables: """{"name":"factor","type":"custom","query":"2,3","current":{"text":"2","value":"2"}}""")
            .On("api/ds/query", """{"results":{"A":{"status":200,"frames":[]},"B":{"status":200,"frames":[]},"C":{"status":200,"frames":[]}}}""");

        var result = await Call(api);

        var queries = api.Posts[0].GetProperty("queries");
        Assert.Equal(3, queries.GetArrayLength());
        Assert.Equal("$A + ${B} * 2", queries[2].GetProperty("expression").GetString());
        Assert.Equal("__expr__", queries[2].GetProperty("datasource").GetProperty("uid").GetString());
        Assert.Equal(["A", "C"], result.Queries.Select(q => q.RefId));

        // An expression can be SQL, so it is not a place for free values either.
        await Rejected(Api(targets, variables: """{"name":"factor","type":"custom","query":"2,3","current":{"text":"2","value":"2"}}"""), new { factor = "4" });
    }

    [Fact]
    public async Task Hidden_queries_are_not_run_without_an_expression()
    {
        var api = Api("""{"refId":"A","expr":"a"},{"refId":"B","expr":"$undefined","hide":true}""");

        var result = await Call(api);

        Assert.Equal(1, api.Posts[0].GetProperty("queries").GetArrayLength());
        Assert.Equal("ok", result.Status);
        Assert.Contains(result.Notes, n => n.Contains("hidden", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Panels_without_server_side_data_are_explained()
    {
        var shared = await Call(Api("""{"refId":"A","panelId":7}""", """{"type":"datasource","uid":"-- Dashboard --"}"""));
        Assert.Contains("panel 7", shared.Error);
        Assert.Contains("without queries", (await Call(Api(""))).Error);
        Assert.Contains("no panel 99", (await Call(Api(Target("expr", "up")), panel: 99)).Error);
    }

    [Fact]
    public async Task Library_panels_run_the_queries_of_the_library_element()
    {
        var api = new FakeGrafana()
            .On("api/dashboards/uid/dash1", """{"dashboard":{"title":"H","panels":[{"id":2,"libraryPanel":{"uid":"lib-1","name":"Mem"}}]},"meta":{}}""")
            .On("api/library-elements/lib-1", """{"result":{"uid":"lib-1","model":{"type":"stat","title":"Memory","datasource":{"type":"prometheus","uid":"prom1"},"targets":[{"refId":"A","expr":"mem"}]}}}""")
            .On("api/datasources", GrafanaDashboardToolsTests.DataSources).On("api/ds/query", EmptyResult);

        Assert.Equal("Memory", (await Call(api)).PanelTitle);
        Assert.Equal("mem", api.Posts[0].GetProperty("queries")[0].GetProperty("expr").GetString());
    }

    [Fact]
    public async Task A_shared_result_in_a_mixed_panel_costs_only_that_query()
    {
        var api = Api($$"""{"refId":"A","datasource":{{Prom}},"expr":"up"},{"refId":"B","datasource":{"type":"datasource","uid":"-- Dashboard --"},"panelId":7}""", Mixed);

        var result = await Call(api);

        Assert.Equal("partial", result.Status);
        Assert.Contains("panel 7", result.Queries[1].Error);
        Assert.Equal(1, api.Posts[0].GetProperty("queries").GetArrayLength());
    }

    [Fact]
    public async Task A_saved_value_that_refers_to_another_variable_is_not_sent()
    {
        const string nested = """{"name":"filter","type":"custom","query":"x","options":[{"text":"x","value":"i=\"$instance\""}],"current":{"text":"x","value":"i=\"$instance\""}}""";
        var api = Api(Target("expr", "up{$filter}"), variables: $"{Instance},{nested}");

        Assert.Contains("contains another variable", (await Call(api)).Queries[0].Error);
        Assert.Empty(api.Posts);
    }

    // ---- unresolved variables, failures ----

    [Theory]
    [InlineData("$nope", "not defined")]
    [InlineData("${instance.name}", "field access")]
    [InlineData("${instance:date}", "format 'date'")]
    [InlineData("$__user", "outside a browser")]
    [InlineData("${__from:date:YYYY}", "outside a browser")]
    public async Task A_query_with_an_unresolved_variable_is_reported_not_sent(string reference, string reason)
    {
        var api = Api($$"""{"refId":"A","expr":"up{a=\"{{reference}}\"}"},{"refId":"B","expr":"up","legendFormat":"$nope"}""", variables: Instance)
            .On("api/ds/query", """{"results":{"B":{"status":200,"frames":[]}}}""");

        var result = await Call(api);

        Assert.Equal("partial", result.Status);
        Assert.Equal(["skipped", "nodata"], result.Queries.Select(q => q.Status));
        Assert.Contains(reason, result.Queries[0].Error);
        Assert.Contains(reference, result.Queries[0].Error);
        Assert.Equal("B", Assert.Single(api.Posts[0].GetProperty("queries").EnumerateArray()).GetProperty("refId").GetString());
    }

    [Fact]
    public async Task One_failing_query_does_not_hide_the_others()
    {
        // Grafana answers the whole batch with 400 when one query fails.
        var api = Api("""{"refId":"A","expr":"good"},{"refId":"B","expr":"bad("}""").On("api/ds/query", body =>
            body.GetProperty("queries").EnumerateArray().Any(q => q.GetProperty("refId").GetString() == "B")
                ? FakeGrafana.Fail(HttpStatusCode.BadRequest, """{"results":{"B":{"error":"bad_data: parse error: unclosed \"(\"","errorSource":"downstream","status":400}}}""")
                : FakeGrafana.Ok(Wide));

        var result = await Call(api);

        Assert.Equal(3, api.Posts.Count);
        Assert.Equal("partial", result.Status);
        Assert.Equal(["ok", "error"], result.Queries.Select(q => q.Status));
        Assert.Equal("HTTP 400: bad_data: parse error: unclosed \"(\"", result.Queries[1].Error);
        Assert.Equal(2, result.Series.Count);
    }

    private const string CutBatchAnswer = """{"results":{"A":{"status":200,"frames":[{"schema":{"refId":"A","fields":[{"name":"Time","type":"time" """;

    /// <summary>A batch with a failing query fails as a whole, although Grafana did compute the expression.</summary>
    [Fact]
    public async Task An_expression_is_lost_only_when_its_own_input_fails()
    {
        const string expr = """ "datasource":{"type":"__expr__","uid":"__expr__"},"type":"reduce","reducer":"mean" """;
        var api = Api($$"""
            {"refId":"A","expr":"good","hide":true},{"refId":"B","expr":"bad("},{"refId":"U","expr":"$undefined"},
            {"refId":"C",{{expr}},"expression":"A"},{"refId":"D",{{expr}},"expression":"B"},{"refId":"E",{{expr}},"expression":"$D"},{"refId":"F",{{expr}},"expression":"U"}
            """).On("api/ds/query", body =>
        {
            var ids = body.GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("refId").GetString()!).ToList();
            if (ids.Contains("B"))
                return FakeGrafana.Fail(HttpStatusCode.BadRequest, ids.Count > 1 ? CutBatchAnswer : """{"results":{"B":{"error":"parse error","status":400}}}""");
            var results = ids.Select(id => $$$"""{{{"\"" + id + "\""}}}:{"status":200,"frames":[{"schema":{"fields":[{"name":"n","type":"number"}]},"data":{"values":[[2]]}}]}""");
            return FakeGrafana.Ok($$"""{"results":{{{string.Join(",", results)}}} }""");
        });

        var result = await Call(api);

        Assert.Equal(["A,B,C,D,E", "A", "B", "A,C"], api.Posts.Select(p =>
            string.Join(",", p.GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("refId").GetString()))));
        Assert.Equal("partial", result.Status);
        Assert.Equal(["B:error", "U:skipped", "C:ok", "D:error", "E:error", "F:skipped"], result.Queries.Select(q => $"{q.RefId}:{q.Status}"));
        Assert.Equal(("C", 2.0), (Assert.Single(result.Series).RefId, result.Series[0].Last));
        Assert.Contains("parse error", result.Queries[3].Error); // the reason of the input, not a piece of another result
        Assert.Contains("parse error", result.Queries[4].Error);
        Assert.Contains("query U", result.Queries[5].Error);
    }

    [Theory]
    [InlineData("""SELECT * FROM\nU""")]
    [InlineData("""SELECT * FROM `U`""")]
    [InlineData("""SELECT * FROM \"U\" LIMIT 5""")]
    public async Task An_expression_is_not_sent_without_its_input_however_it_names_it(string sql)
    {
        var api = Api($$"""
            {"refId":"A","expr":"good"},{"refId":"U","expr":"$undefined"},
            {"refId":"S","datasource":{"type":"__expr__","uid":"__expr__"},"type":"sql","expression":"{{sql}}"}
            """).On("api/ds/query", Wide);

        var result = await Call(api);

        Assert.Equal(1, Assert.Single(api.Posts).GetProperty("queries").GetArrayLength());
        Assert.Equal(["ok", "skipped", "skipped"], result.Queries.Select(q => q.Status));
    }

    [Fact]
    public async Task A_piece_of_another_result_is_not_passed_off_as_a_reason()
    {
        var api = Api("""{"refId":"A","expr":"good"},{"refId":"C","datasource":{"type":"__expr__","uid":"__expr__"},"type":"math","expression":"$A +"}""").On("api/ds/query", body =>
            body.GetProperty("queries").GetArrayLength() > 1 ? FakeGrafana.Fail(HttpStatusCode.BadRequest, CutBatchAnswer) : FakeGrafana.Ok(Wide));

        var result = await Call(api);

        Assert.Equal(["ok", "error"], result.Queries.Select(q => q.Status));
        Assert.DoesNotContain("frames", result.Queries[1].Error);
        Assert.Equal(2, api.Posts.Count); // only the expression can be at fault: the same batch would fail again
    }

    [Fact]
    public async Task Per_query_errors_inside_a_200_answer_are_partial()
    {
        var api = Api("""{"refId":"A","expr":"a"},{"refId":"B","expr":"b"}""").On("api/ds/query",
            """{"results":{"A":{"status":200,"frames":[]},"B":{"error":"context deadline exceeded","status":504,"frames":[]}}}""");

        var result = await Call(api);

        Assert.Equal("partial", result.Status);
        Assert.Contains("Query B: context deadline exceeded", result.Error);
        Assert.Single(api.Posts);
    }

    [Fact]
    public async Task Transport_and_permission_failures_map_to_their_status()
    {
        var denied = await Call(Api(Target("expr", "up")).On("api/ds/query", HttpStatusCode.Forbidden, """{"message":"Access denied to data source"}"""));
        Assert.Equal("error", denied.Status);
        Assert.Contains("not permitted", denied.Error);

        var down = Api("""{"refId":"A","expr":"a"},{"refId":"B","expr":"b"}""")
            .On("api/ds/query", _ => new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" });
        Assert.Equal("unreachable", (await Call(down)).Status);
        Assert.Single(down.Posts); // a source that timed out is not asked again
    }

    [Fact]
    public async Task The_number_of_queries_is_bounded()
    {
        var api = Api(string.Join(",", Enumerable.Range(0, 14).Select(i => $$"""{"refId":"Q{{i}}","expr":"up"}""")));

        var result = await Call(api);

        Assert.Equal(GrafanaDashboardTools.MaxQueries, api.Posts[0].GetProperty("queries").GetArrayLength());
        Assert.True(result.Truncated);
        Assert.Equal(4, result.Queries.Count(q => q.Status == "skipped"));
    }

    [Fact]
    public async Task Differences_from_the_browser_are_noted()
    {
        var result = await Call(Api(Target("expr", "up"),
                variables: $$"""{{Instance}},{"name":"filters","type":"adhoc","filters":[{"key":"job","operator":"=","value":"x"}]}""",
                panel: ""","transformations":[{"id":"joinByField"},{"id":"organize","disabled":true}],"timeFrom":"24h","repeat":"instance","fieldConfig":{"defaults":{"unit":"percent"}}"""),
            new { instance = "srv01:9182" });

        Assert.Equal("percent", result.Unit);
        Assert.Contains(result.Notes, n => n.Contains("(joinByField)", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.Contains("timeFrom=24h", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.Contains("once per value of 'instance'", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.Contains("ad hoc filters", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.Contains("do not use: instance", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_overloaded_gateway_is_not_asked_again()
    {
        var api = Api("""{"refId":"A","expr":"a"},{"refId":"B","expr":"b"}""").On("api/ds/query", HttpStatusCode.GatewayTimeout, "<html>504</html>");

        Assert.Equal("error", (await Call(api)).Status);
        Assert.Single(api.Posts);
    }

    /// <summary>With the real client and a server that sends back what it received.</summary>
    [Fact]
    public async Task The_token_never_reaches_a_result()
    {
        const string token = "test-token-value";
        var sent = 0;
        var secrets = Substitute.For<ISecretReader>();
        secrets.Read("token-file").Returns(token);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Echo(request =>
        {
            sent++;
            Assert.Equal($"Bearer {token}", request.Headers.Authorization?.ToString());
            return request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/dashboards/", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, """{"dashboard":{"title":"H","panels":[{"id":2,"type":"stat","targets":[{"refId":"A","datasource":{"type":"prometheus","uid":"prom1"},"expr":"up"}]}]},"meta":{} }""")
                : (HttpStatusCode.BadRequest, $$"""{"message":"invalid header {{request.Headers.Authorization}}"}""");
        })));
        var client = new JsonApiClient(http, secrets, NullLogger<JsonApiClient>.Instance);

        object[] results =
        [
            await GrafanaDashboardTools.GetGrafanaPanelData(client, FakeGrafana.Options, NullLoggerFactory.Instance, "dash1", 2),
            await GrafanaDashboardTools.SearchGrafanaDashboards(client, FakeGrafana.Options, NullLoggerFactory.Instance),
            await GrafanaAlertsTool.GetGrafanaAlerts(client, FakeGrafana.Options, NullLoggerFactory.Instance),
        ];

        Assert.Equal(5, sent);
        Assert.All(results, r =>
        {
            var json = JsonSerializer.Serialize(r, r.GetType());
            Assert.Contains("invalid header", json);
            Assert.DoesNotContain(token, json);
        });
    }

    /// <summary>The client removes the token as it was sent; an escaped or cut one gets past it.</summary>
    [Theory]
    [InlineData("glsa_abcdefghijklmnopqrstuvwxyz-12345_deadbeef", 260, "abcdef")]
    [InlineData("eyJrIjoi+legacy/key==", 5, "legacy")]
    [InlineData("eyJrIjoi+legacy/key==", 250, "legacy")]
    public async Task A_token_echoed_with_escapes_or_cut_in_half_is_removed(string token, int padding, string secret)
    {
        var secrets = Substitute.For<ISecretReader>();
        secrets.Read("token-file").Returns(token);
        var escaped = JsonSerializer.Serialize(token).Trim('"').Replace("/", "\\/", StringComparison.Ordinal);
        foreach (var body in new[] // with and without a reason to extract, with and without the scheme in front
        {
            $$"""{"message":"{{new string('p', padding)}} Bearer {{escaped}} rest"}""",
            $$"""{"detail":"{{new string('p', padding)}} {{escaped}} rest"}""",
        })
        {
            var http = Substitute.For<IHttpClientFactory>();
            http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Echo(_ => (HttpStatusCode.BadRequest, body))));

            var result = await GrafanaDashboardTools.SearchGrafanaDashboards(
                new JsonApiClient(http, secrets, NullLogger<JsonApiClient>.Instance), FakeGrafana.Options, NullLoggerFactory.Instance);

            Assert.Contains("***", result.Error);
            Assert.DoesNotContain(secret, result.Error);
        }
    }

    private sealed class Echo(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    // ---- frames ----

    private const string Wide = """
        {"results":{"A":{"status":200,"frames":[{"schema":{"name":"cpu","refId":"A","meta":{"type":"timeseries-wide","typeVersion":[0,1]},"fields":[
          {"name":"Time","type":"time","typeInfo":{"frame":"time.Time"},"config":{"interval":15000}},
          {"name":"Value","type":"number","typeInfo":{"frame":"float64","nullable":true},"labels":{"instance":"srv01","__name__":"cpu"},"config":{"displayNameFromDS":"srv01 cpu"}},
          {"name":"Value","type":"number","typeInfo":{"frame":"float64","nullable":true},"labels":{"instance":"srv02"},"config":{}}]},
          "data":{"values":[[1767312000000,1767312015000,1767312030000,1767312045000],[1.5,null,4.5,3],[null,null,null,null]],"entities":[null,{"NaN":[1]},{"Inf":[0]}]}}]}}}
        """;

    [Fact]
    public async Task Wide_frames_become_series_with_statistics_that_skip_missing_points()
    {
        var result = await Call(Api(Target("expr", "cpu")).On("api/ds/query", Wide), samples: true);

        Assert.Equal(("ok", 2), (result.Status, result.SeriesTotal));
        var first = result.Series[0];
        Assert.Equal("srv01 cpu", first.Name);
        Assert.Equal(new Dictionary<string, string> { ["instance"] = "srv01" }, first.Labels);
        Assert.Equal((1.5, 3.0, 4.5, 3.0), (first.Min, first.Avg, first.Max, first.Last));
        Assert.Equal((3, 1), (first.Count, first.Missing));
        Assert.Equal(From.AddSeconds(45), first.LastAt);
        Assert.Equal([1.5, 4.5, 3.0], first.Samples!.Select(s => s.Value));

        var second = result.Series[1];
        Assert.Equal("cpu", second.Name);
        Assert.Equal((0, 4), (second.Count, second.Missing));
        Assert.Null(second.Avg);
        JsonSerializer.Serialize(result); // NaN or infinity would throw here
    }

    private static string Frames(string refId, long? interval) => $$$"""
        "{{{refId}}}":{"status":200,"frames":[{"schema":{"fields":[{"name":"Time","type":"time","config":{{{{(interval is null ? "" : $"\"interval\":{interval}")}}}}},{"name":"Value","type":"number"}]},"data":{"values":[[1767312000000],[60]]}}]}
        """;

    /// <summary>
    /// The "Min step" of a query is applied by the source, to $__interval as well. A count per
    /// bucket read against the interval asked for would be too high or too low by a multiple.
    /// </summary>
    [Fact]
    public async Task The_step_is_the_one_the_source_reports()
    {
        var target = Target("expr", "increase(errors_total[$__interval])", ""","interval":"1h" """);

        var result = await Call(Api(target).On("api/ds/query", $$"""{"results":{ {{Frames("A", 3_600_000)}} } }"""));

        Assert.Equal(3600, result.StepSeconds);
        Assert.Empty(result.Notes);
    }

    [Fact]
    public async Task Queries_with_different_steps_have_a_step_each()
    {
        const string expression = """{"refId":"C","datasource":{"type":"__expr__","uid":"__expr__"},"type":"math","expression":"$A * 2"}""";
        var api = Api($$"""{"refId":"A","expr":"a","interval":"1h"},{"refId":"B","expr":"b"},{"refId":"D","expr":"d"},{{expression}}""");

        var different = await Call(api.On("api/ds/query", $$"""{"results":{ {{Frames("A", 3_600_000)}},{{Frames("B", 15_000)}},{{Frames("C", null)}},{{Frames("D", null)}} } }"""));
        Assert.Null(different.StepSeconds);
        Assert.Equal("One point does not cover the same time in every query: A 3600 s, B 15 s, D 15 s.", Assert.Single(different.Notes));

        // Without data there is nothing to misread, and an expression has the step of its input.
        var same = await Call(api.On("api/ds/query", $$"""{"results":{ {{Frames("A", 3_600_000)}},"B":{"frames":[]},{{Frames("C", null)}},"D":{"frames":[]} } }"""));
        Assert.Equal(3600, same.StepSeconds);
        Assert.Empty(same.Notes);
    }

    /// <summary>Elasticsearch does not report its step, but a fixed one is part of the query.</summary>
    [Theory]
    [InlineData("1h", 3600)]
    [InlineData("auto", 15)]
    [InlineData("$__interval", 15)]
    [InlineData("$bucket", 60)]
    public async Task A_date_histogram_with_a_fixed_interval_has_that_step(string interval, int seconds)
    {
        var target = $$$"""{"refId":"A","query":"*","metrics":[{"id":"1","type":"count"}],"bucketAggs":[{"id":"3","type":"terms","settings":{"size":"10"}},{"id":"2","type":"date_histogram","settings":{"interval":"{{{interval}}}"}}]}""";
        var api = Api(target, """{"type":"elasticsearch","uid":"es1"}""", """{"name":"bucket","type":"custom","query":"1m,1h","current":{}}""");

        Assert.Equal(seconds, (await Call(api.On("api/ds/query", $$"""{"results":{ {{Frames("A", null)}} } }"""))).StepSeconds);
    }

    [Fact]
    public async Task Long_frames_are_split_by_their_text_columns()
    {
        var result = await Call(Api(Target("rawSql", "x"), Sql).On("api/ds/query", """
            {"results":{"A":{"frames":[{"schema":{"meta":{"type":"timeseries-long"},"fields":[
              {"name":"time","type":"time"},{"name":"host","type":"string"},{"name":"cpu","type":"number"},{"name":"mem","type":"number"}]},
              "data":{"values":[[3000,1000,1000,2000],["a","a","b","b"],[30,10,5,7],[1,2,3,4]]}}]}}}
            """));

        Assert.Equal(4, result.Series.Count);
        var cpu = result.Series.Single(s => s.Name == "cpu" && s.Labels["host"] == "a");
        Assert.Equal((10.0, 30.0, 30.0, 2), (cpu.Min, cpu.Max, cpu.Last, cpu.Count)); // last by time, not by row
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(3), cpu.LastAt);
    }

    /// <summary>"Slowest sessions" has one time column and only numbers beside it, like a time series; the average of ids helps nobody.</summary>
    [Theory]
    [InlineData("table", "table", true)]
    [InlineData("table", "time_series", false)]
    [InlineData("timeseries", "table", false)] // "table" is the default format of a new SQL query, whatever the panel draws
    public async Task A_table_panel_keeps_its_rows(string panelType, string format, bool table)
    {
        var api = Api(Target("rawSql", "x", $$""","format":"{{format}}" """), Sql, type: panelType).On("api/ds/query", """
            {"results":{"A":{"status":200,"frames":[{"schema":{"refId":"A","fields":[{"name":"start_time","type":"time"},{"name":"session_id","type":"number"},{"name":"duration_ms","type":"number"}]},
              "data":{"values":[[1767312000000,1767312060000],[51,77],[90000,45000]]}}]}}}
            """);

        var result = await Call(api);

        Assert.Equal(table ? (0, 1) : (2, 0), (result.Series.Count, result.Tables.Count));
        if (table)
            Assert.Equal(["2026-01-02T00:01:00.000Z", "77", "45000"], result.Tables[0].Rows[1]);
    }

    [Fact]
    public async Task A_table_panel_with_real_time_series_still_gets_statistics()
    {
        var result = await Call(Api(Target("expr", "cpu"), type: "table").On("api/ds/query", Wide));

        Assert.Equal((2, 0), (result.Series.Count, result.Tables.Count));
    }

    /// <summary>With "| json" every key of a log line becomes a label name, so whoever writes the log chooses its length.</summary>
    [Fact]
    public async Task Oversized_and_numerous_labels_are_cut_and_reported()
    {
        static FakeGrafana Labelled(string labels) => Api(Target("expr", "x")).On("api/ds/query", $$"""
            {"results":{"A":{"frames":[{"schema":{"fields":[{"name":"Time","type":"time"},{"name":"Value","type":"number","labels":{ {{labels}} } }] },"data":{"values":[[1767312000000],[1]]} }] } } }
            """);
        var many = string.Join(",", Enumerable.Range(0, 40).Select(i => $"\"l{i}\":\"v\""));

        foreach (var labels in new[] { $"\"{new string('k', 100_000)}\":\"v\"", many })
        {
            var result = await Call(Labelled(labels));
            Assert.True(result.Truncated);
            Assert.InRange(JsonSerializer.Serialize(result).Length, 1, 2_000);
        }

        Assert.False((await Call(Labelled("\"a\":\"b\""))).Truncated);
    }

    [Fact]
    public async Task Tables_and_logs_are_capped_and_formatted_invariantly()
    {
        var rows = GrafanaFrames.MaxTableRows + 5;
        var frame = new JsonObject
        {
            ["schema"] = JsonNode.Parse("""{"name":"logs","fields":[{"name":"labels","type":"other"},{"name":"Time","type":"time"},{"name":"Line","type":"string"},{"name":"n","type":"number"}]}"""),
            ["data"] = new JsonObject
            {
                ["values"] = new JsonArray(
                    Column(_ => JsonNode.Parse("""{"app":"iis"}""")), Column(i => i == 1 ? null : 1767312000000 + i), Column(_ => new string('x', 5000)), Column(_ => 1.5)),
            },
        };
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            var result = await Call(Api(Target("expr", "{app=\"iis\"}"), """{"type":"loki","uid":"loki1"}""")
                .On("api/ds/query", $$$"""{"results":{"A":{"status":200,"frames":[{{{frame.ToJsonString()}}}] } } }"""));

            var table = Assert.Single(result.Tables);
            Assert.Empty(result.Series);
            Assert.True(result.Truncated);
            Assert.Equal((rows, GrafanaFrames.MaxTableRows), (table.RowsTotal, table.Rows.Count));
            Assert.Equal(["labels", "Time", "Line", "n"], table.Columns);
            Assert.Equal("""{"app":"iis"}""", table.Rows[0][0]);
            Assert.Equal("2026-01-02T00:00:00.000Z", table.Rows[0][1]);
            Assert.Null(table.Rows[1][1]);
            Assert.Equal(GrafanaFrames.MaxCellLength, table.Rows[0][2]!.Length);
            Assert.Equal("1.5", table.Rows[0][3]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        JsonArray Column(Func<int, JsonNode?> cell) => new(Enumerable.Range(0, rows).Select(cell).ToArray());
    }

    [Fact]
    public async Task A_single_number_is_a_series_and_the_series_cap_is_reported()
    {
        static string Frame(int i) => $$$"""{"schema":{"meta":{"type":"numeric-multi"},"fields":[{"name":"C","type":"number","labels":{"i":"{{{i}}}"}}]},"data":{"values":[[{{{i}}}]]}}""";
        var api = Api(Target("expr", "x")).On("api/ds/query", $$$"""{"results":{"A":{"frames":[{{{string.Join(",", Enumerable.Range(0, 5).Select(Frame))}}}] } } }""");

        var result = await Call(api, maxSeries: 3);

        Assert.Equal((3, 5, true), (result.Series.Count, result.SeriesTotal, result.Truncated));
        Assert.Equal((2.0, 1), (result.Series[2].Last, result.Series[2].Count));
        Assert.Null(result.Series[2].LastAt);
        Assert.Null(result.Series[2].Samples);
    }

    [Fact]
    public async Task A_successful_answer_without_an_entry_means_no_data()
    {
        // Recorded from Grafana 13.4.1 (TestData, scenario no_data_points).
        var result = await Call(Api(Target("expr", "x")).On("api/ds/query", """{"results":{}}"""));

        Assert.Equal(("ok", "nodata", null), (result.Status, result.Queries[0].Status, result.Error));
        Assert.Contains(result.Notes, n => n.Contains("No data", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Notices_of_the_data_source_are_passed_on()
    {
        var result = await Call(Api(Target("rawSql", "x"), Sql).On("api/ds/query",
            """{"results":{"A":{"frames":[{"schema":{"fields":[],"meta":{"notices":[{"severity":"warning","text":"Results have been limited to 1000000"}]}},"data":{"values":[]}}]}}}"""));

        Assert.Equal("nodata", result.Queries[0].Status);
        Assert.Contains("Query A: Results have been limited to 1000000", result.Notes);
    }
}
