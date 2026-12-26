using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools.Zabbix;

/// <summary>
/// Collected values of one host, summarized per item.
///
/// Zabbix stores numeric values twice: "history" is every value, "trends" one min/avg/max/count
/// row per hour. Which one is read is decided per item by <see cref="ChooseSource"/>:
///   1. history is kept for less than the window: whichever of the two reaches further back
///   2. the window is at most <see cref="RawWindowHours"/> hours, or trends are kept for less than
///      the window: history
///   3. otherwise: trends, which give the same min, max and count for a fraction of the rows
/// Zabbix writes an hour's trend row up to two hours late, so the current and the previous hour
/// are read from history; without that a spike happening now would be missing. Items that keep
/// history for only an hour or so get just the current hour from there.
///
/// Every request has a row limit. If a history request hits it, items that also have trends are
/// read from those instead; the rest keep statistics over the newest rows. Whenever statistics
/// cannot reach the start of the window the status is "partial".
/// </summary>
[McpServerToolType]
public static class ZabbixMetricsTool
{
    public const int DefaultHours = 24;
    /// <summary>30 days, as for get_scom_performance.</summary>
    public const int MaxHours = 720;
    public const int RawWindowHours = 6;
    public const int DefaultMaxSeries = 50;
    public const int MaxSeriesCeiling = 100;
    /// <summary>Raw samples are for a closer look at a few items, not for a sweep.</summary>
    public const int MaxSeriesCeilingWithSamples = 10;
    public const int MaxSamplesPerSeries = 200;
    /// <summary>More items than nearly any host has. Only names and keys are read for them.</summary>
    public const int MaxItemMatches = 2000;
    /// <summary>About 4 MB of JSON; keeps the frontend's PHP memory limit out of reach as well.</summary>
    public const int MaxRowsPerRequest = 50_000;

    private const long Hour = 3600;

    internal enum MetricSource { None, History, Trends }

    [McpServerTool(Name = "get_zabbix_metrics", ReadOnly = true)]
    [Description("Values Zabbix collected for one host, one line per item: min, avg, max, last and sample count over the time window, with unit. Works for numeric items; text and log items return their last value only. Use item to select, e.g. 'cpu', 'memory', 'vfs.fs', 'Space utilization'; without it you get the first items by name. Values are as stored: a unit of B is bytes, not megabytes.")]
    public static async Task<GetZabbixMetricsResult> GetZabbixMetrics(
        ZabbixApi api,
        IOptions<ZabbixOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Host name, DNS name or IP address, or a part of the name that matches only one host")] string host,
        [Description("Text contained in the item name or item key, e.g. 'cpu' (optional)")] string? item = null,
        [Description("How many hours back to look (default 24, max 720)")] int hours = DefaultHours,
        [Description("Maximum items to return (default 50, hard cap 100, or 10 with include_samples)")] int max_series = DefaultMaxSeries,
        [Description("Also return the newest 200 values per item; for windows over 6 hours the older ones are hourly averages")] bool include_samples = false,
        CancellationToken cancellationToken = default)
    {
        ZabbixTools.RequireConfigured(options);
        host = ZabbixTools.Argument(host, nameof(host)) ?? throw new McpException("host is required.");
        item = ZabbixTools.Argument(item, nameof(item));

        var window = Math.Clamp(hours, 1, MaxHours);
        var maxSeries = Math.Clamp(max_series, 1, include_samples ? MaxSeriesCeilingWithSamples : MaxSeriesCeiling);

        var stopwatch = Stopwatch.StartNew();
        var result = await ReadAsync(api, host, item, window, maxSeries, include_samples, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_zabbix_metrics").LogInformation(
            "get_zabbix_metrics host={Host} item={Item} hours={Hours} status={Status} series={Count} took {ElapsedMs} ms",
            host, item, window, result.Status, result.Series.Count, stopwatch.ElapsedMilliseconds);
        return result;
    }

    internal static async Task<GetZabbixMetricsResult> ReadAsync(
        ZabbixApi api, string host, string? item, int hours, int maxSeries, bool includeSamples, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (hosts, failure) = await ZabbixTools.FindHostsAsync(api, host, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return new() { Status = failure.Status.ToWire(), Error = failure.Error };
        if (hosts.Count > 1)
        {
            throw new McpException(
                $"'{host.Trim()}' matches several Zabbix hosts; use one of these names: {string.Join(", ", hosts.Take(10).Select(h => h.Text("name")))}{(hosts.Count > 10 ? ", ..." : "")}");
        }

        // Zabbix also searches the key parameters that are not shown. Returning such a match, or
        // only counting it, would let a caller guess a password in there letter by letter, so the
        // text is compared again with what is shown before anything about a match gets out.
        string?[]? selected = null;
        var searchCut = false;
        if (!string.IsNullOrWhiteSpace(item))
        {
            var candidates = await ItemsAsync(version => ["itemid", "name", "key_", .. ZabbixTools.ResolvedName(version)], MaxItemMatches + 1).ConfigureAwait(false);
            if (!candidates.Ok)
                return new() { Status = candidates.Status.ToWire(), Error = candidates.Error };
            selected = candidates.Rows.Where(row => ShowsText(row, item.Trim())).Select(row => row.Text("itemid")).Take(maxSeries + 1).ToArray();
            searchCut = candidates.Rows.Count() > MaxItemMatches;
        }

        var matched = new List<JsonElement>();
        if (selected is not { Length: 0 })
        {
            var items = await ItemsAsync(ZabbixTools.ItemFields, maxSeries + 1).ConfigureAwait(false);
            if (!items.Ok)
                return new() { Status = items.Status.ToWire(), Error = items.Error };
            matched = items.Rows.ToList();
        }

        Task<ZabbixResponse> ItemsAsync(Func<Version, string[]> fields, int limit) => api.CallAsync(ZabbixMethod.ItemGet, version => new()
        {
            ["output"] = fields(version),
            ["hostids"] = new[] { hosts[0].Text("hostid") },
            ["itemids"] = selected,
            ["filter"] = new Dictionary<string, int> { ["status"] = 0 },
            ["search"] = selected is not null || string.IsNullOrWhiteSpace(item) ? null
                : new[] { "name", "key_" }.Concat(ZabbixTools.ResolvedName(version)).ToDictionary(field => field, _ => item.Trim()),
            ["searchByAny"] = true,
            ["webitems"] = true,
            ["sortfield"] = "name",
            ["limit"] = limit,
        }, cancellationToken);

        var end = now.ToUnixTimeSeconds();
        var start = end - hours * Hour;
        var series = matched.Take(maxSeries).Select(row => new Series(row, hours, includeSamples)).ToList();
        var reader = new Reader(api, cancellationToken);

        var raw = series.Where(s => s.Source == MetricSource.History).ToList();
        foreach (var cut in await reader.HistoryAsync(raw, start, end).ConfigureAwait(false))
        {
            if (cut.TrendsKept != 0)
                cut.RestartWithTrends();
            else
                reader.Report($"More than {MaxRowsPerRequest} values in the window; for some items only the newest were used (see firstSampleAt). Ask for fewer hours or name an item.");
        }

        // Zabbix keeps history for an hour at least, unless it keeps none, so the current hour is
        // always complete there.
        var thisHour = end - end % Hour;
        foreach (var group in series.Where(s => s.Source == MetricSource.Trends)
            .GroupBy(s => s.HistoryKept switch { 0 => end + 1, < 2 * Hour => thisHour, _ => thisHour - Hour }))
        {
            // From the start of an hour: a trend row carries the time its hour began, so a later
            // start would drop the first hour.
            await reader.TrendsAsync([.. group], start - start % Hour, group.Key - 1).ConfigureAwait(false);
            if (group.Key <= end && (await reader.HistoryAsync([.. group], group.Key, end).ConfigureAwait(false)).Count > 0)
                reader.Report($"More than {MaxRowsPerRequest} values in the last two hours; not all of them were used. Name an item.");
        }

        if (series.Any(s => s.KeptForLessThan(hours * Hour)))
            reader.Report("Zabbix keeps the values of some items for less than this window; their statistics start at firstSampleAt.");

        return new GetZabbixMetricsResult
        {
            Status = reader.Problem is null ? "ok" : "partial",
            Error = reader.Problem,
            Truncated = matched.Count > maxSeries || searchCut,
            Host = hosts[0].Text("name"),
            WindowStart = DateTimeOffset.FromUnixTimeSeconds(start),
            WindowEnd = DateTimeOffset.FromUnixTimeSeconds(end),
            Series = series.Select(s => s.ToDto()).ToList(),
        };
    }

    /// <summary>The rule documented on the class. A null period is a user macro the API does not resolve; it is taken as long enough.</summary>
    internal static MetricSource ChooseSource(int hours, long? historyKept, long? trendsKept)
    {
        var history = historyKept ?? long.MaxValue;
        var trends = trendsKept ?? long.MaxValue;
        if (history == 0 && trends == 0)
            return MetricSource.None;
        if (history < hours * Hour)
            return trends < history ? MetricSource.History : MetricSource.Trends;
        return hours <= RawWindowHours || trends < hours * Hour ? MetricSource.History : MetricSource.Trends;
    }

    /// <summary>Whether the text is in the item's name or in the part of its key that is shown. Compares like Zabbix, which makes "I" of a dotless i.</summary>
    private static bool ShowsText(JsonElement item, string text)
    {
        return new[] { item.Text("name", int.MaxValue), item.Text("name_resolved", int.MaxValue), ZabbixJson.DisplayKey(item.Text("key_", int.MaxValue)) }
            .Any(shown => shown is not null && Upper(shown).Contains(Upper(text), StringComparison.Ordinal));

        static string Upper(string value) => value.ToUpperInvariant().Replace('\u0131', 'I');
    }

    /// <summary>Reads values into the series. After a failure it reads nothing more: each further call could cost a full timeout.</summary>
    private sealed class Reader(ZabbixApi api, CancellationToken cancellationToken)
    {
        private readonly List<string> _problems = [];
        private bool _failed;

        public string? Problem => _problems.Count == 0 ? null : string.Join(" ", _problems);

        public void Report(string problem)
        {
            if (!_problems.Contains(problem))
                _problems.Add(problem);
        }

        /// <summary>Returns the series whose rows were cut off at the limit; the newest rows are the ones kept.</summary>
        public async Task<List<Series>> HistoryAsync(List<Series> series, long from, long till)
        {
            var cut = new List<Series>();
            // Integer and float values live in different tables, and one request reads one table.
            foreach (var table in series.GroupBy(s => s.ValueType))
            {
                var rows = await RowsAsync(ZabbixMethod.HistoryGet, new()
                {
                    ["output"] = new[] { "itemid", "clock", "value" },
                    ["history"] = table.Key,
                    ["itemids"] = table.Select(s => s.ItemId).ToArray(),
                    ["time_from"] = from,
                    ["time_till"] = till,
                    ["sortfield"] = "clock",
                    ["sortorder"] = "DESC",
                    ["limit"] = MaxRowsPerRequest + 1,
                }).ConfigureAwait(false);
                if (rows.Count > MaxRowsPerRequest)
                    cut.AddRange(table);

                var byId = table.ToDictionary(s => s.ItemId, StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    if (row.Number("value") is { } value && byId.TryGetValue(row.Text("itemid") ?? "", out var target))
                        target.AddRaw(row.Long("clock"), value);
                }
            }

            return cut;
        }

        public async Task TrendsAsync(List<Series> series, long from, long till)
        {
            // trend.get cannot sort, so a limit that takes effect would drop arbitrary hours.
            // The item count per request is chosen so that it never does.
            var hours = (int)((till - from) / Hour) + 2;
            foreach (var batch in series.Chunk(Math.Max(1, MaxRowsPerRequest / Math.Max(1, hours))))
            {
                var rows = await RowsAsync(ZabbixMethod.TrendGet, new()
                {
                    ["output"] = new[] { "itemid", "clock", "num", "value_min", "value_avg", "value_max" },
                    ["itemids"] = batch.Select(s => s.ItemId).ToArray(),
                    ["time_from"] = from,
                    ["time_till"] = till,
                    ["limit"] = MaxRowsPerRequest,
                }).ConfigureAwait(false);

                var byId = batch.ToDictionary(s => s.ItemId, StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    // The second names are those of Zabbix before 8.0 with its history in Elasticsearch.
                    if ((row.Number("value_min") ?? row.Number("min_value")) is { } min
                        && (row.Number("value_avg") ?? row.Number("avg_value")) is { } avg
                        && (row.Number("value_max") ?? row.Number("max_value")) is { } max
                        && byId.TryGetValue(row.Text("itemid") ?? "", out var target))
                        target.Add(row.Long("clock"), min, avg, max, row.Long("num"));
                }
            }
        }

        private async Task<List<JsonElement>> RowsAsync(ZabbixMethod method, Dictionary<string, object?> parameters)
        {
            if (_failed)
                return [];
            var response = await api.CallAsync(method, _ => parameters, cancellationToken).ConfigureAwait(false);
            if (!response.Ok)
            {
                _failed = true;
                Report($"Statistics are incomplete: {response.Error?.TrimEnd('.')}.");
            }

            return response.Rows.ToList();
        }
    }

    private sealed class Series
    {
        private readonly JsonElement _item;
        private readonly List<(long Clock, double Value)>? _samples;
        private double _min = double.PositiveInfinity;
        private double _max = double.NegativeInfinity;
        private double _sum;
        private long _count;
        private long _first = long.MaxValue;
        private (long Clock, double Value) _newest;

        public Series(JsonElement item, int hours, bool keepSamples)
        {
            _item = item;
            _samples = keepSamples ? [] : null;
            ItemId = item.Text("itemid") ?? "";
            ValueType = (int)item.Long("value_type");
            HistoryKept = ZabbixJson.Period(item.Text("history"));
            TrendsKept = ZabbixJson.Period(item.Text("trends"));
            Source = Numeric ? ChooseSource(hours, HistoryKept, TrendsKept) : MetricSource.None;
        }

        public string ItemId { get; }
        /// <summary>0 = float, 3 = unsigned; the others are text, log, binary and JSON.</summary>
        public int ValueType { get; }
        public long? HistoryKept { get; }
        public long? TrendsKept { get; }
        public MetricSource Source { get; private set; }
        private bool Numeric => ValueType is 0 or 3;

        public bool KeptForLessThan(long seconds) => _count > 0 && (Source == MetricSource.History ? HistoryKept : TrendsKept) < seconds;

        /// <summary>Only a raw value can be the last one; an hourly average may never have been measured.</summary>
        public void AddRaw(long clock, double value)
        {
            Add(clock, value, value, value, 1);
            if (clock > _newest.Clock)
                _newest = (clock, value);
        }

        public void Add(long clock, double min, double avg, double max, long count)
        {
            if (count <= 0)
                return;
            _min = Math.Min(_min, min);
            _max = Math.Max(_max, max);
            _sum += avg * count;
            _count += count;
            _first = Math.Min(_first, clock);
            _samples?.Add((clock, avg));
        }

        public void RestartWithTrends()
        {
            (_min, _max, _sum, _count, _first, _newest) = (double.PositiveInfinity, double.NegativeInfinity, 0, 0, long.MaxValue, default);
            _samples?.Clear();
            Source = MetricSource.Trends;
        }

        public ZabbixMetricSeriesDto ToDto()
        {
            var measured = _count > 0;
            var average = _sum / _count;
            var last = ZabbixTools.LastValue(_item);
            return new ZabbixMetricSeriesDto
            {
                ItemId = ItemId,
                Name = ZabbixTools.ItemName(_item),
                Key = ZabbixJson.DisplayKey(_item.Text("key_", int.MaxValue)),
                Units = _item.Text("units"),
                Source = !measured ? "last_value" : Source == MetricSource.History ? "history" : "trends",
                SampleCount = _count,
                Min = measured ? _min : null,
                // The sum of a few huge values is infinite, which JSON cannot express.
                Avg = measured && double.IsFinite(average) ? average : null,
                Max = measured ? _max : null,
                FirstSampleAt = measured ? ZabbixJson.FromUnix(_first) : null,
                Last = !Numeric ? null : last is not null ? _item.Number("lastvalue") : _newest.Clock > 0 ? _newest.Value : null,
                LastText = Numeric ? null : last,
                LastValueAt = last is not null ? _item.Time("lastclock") : ZabbixJson.FromUnix(_newest.Clock),
                Error = _item.TextWithKeys("error"),
                Samples = _samples is null || !measured ? null : _samples
                    .OrderBy(s => s.Clock)
                    .TakeLast(MaxSamplesPerSeries)
                    .Select(s => new CounterSampleDto { Timestamp = DateTimeOffset.FromUnixTimeSeconds(s.Clock), Value = s.Value })
                    .ToList(),
            };
        }
    }
}
