using System.Globalization;
using System.Text.Json;
using AiOps.Contracts;

namespace AiOps.Mcp.Tools.Grafana;

/// <summary>
/// Reduces Grafana data frames to per-series statistics or capped tables. A frame is columnar:
/// schema.fields describes the columns, data.values holds one array per column. Times are epoch
/// milliseconds; NaN and infinity arrive as null (their positions are listed in data.entities).
/// </summary>
internal sealed class GrafanaFrames(int maxSeries, bool includeSamples)
{
    public const int MaxSamplesPerSeries = 100;
    public const int MaxTables = 5;
    public const int MaxTableRows = 50;
    public const int MaxTableColumns = 20;
    public const int MaxCellLength = 300;
    private const int MaxNameLength = GrafanaApi.MaxNameLength;

    public List<GrafanaSeriesDto> Series { get; } = [];
    public List<GrafanaTableDto> Tables { get; } = [];
    public int SeriesTotal { get; private set; }

    /// <summary>Milliseconds per point by query, from the sources that report it.</summary>
    public Dictionary<string, double> StepMs { get; } = new(StringComparer.Ordinal);

    public bool Truncated => _truncated;
    private bool _truncated;

    private sealed record Field(string Name, string Type, JsonElement Json, JsonElement[] Values);

    /// <summary>Returns false when the frame holds no rows.</summary>
    /// <param name="rowsMatter">
    /// The panel shows a table. "Slowest sessions" has one time column and only numbers beside it, just
    /// like a time series, but the average of its ids means nothing.
    /// </param>
    public bool Add(string refId, JsonElement frame, bool rowsMatter)
    {
        var schema = frame.Prop("schema") ?? default;
        var columns = (frame.Prop("data")?.Items("values") ?? []).Where(c => c.ValueKind == JsonValueKind.Array).ToList();
        var fields = schema.Items("fields").Zip(columns, (f, values) =>
            new Field(f.Str("name") ?? "", f.Str("type") ?? "other", f, values.EnumerateArray().ToArray())).ToList();
        var rows = fields.Count == 0 ? 0 : fields.Max(f => f.Values.Length);
        if (rows == 0)
            return false;

        var frameName = schema.Str("name");
        var times = fields.Where(f => f.Type == "time").ToList();
        if (times.Count > 0 && times[0].Json.Prop("config")?.Prop("interval") is { ValueKind: JsonValueKind.Number } step && step.TryGetDouble(out var ms) && ms > 0)
            StepMs[refId] = ms;
        var numbers = fields.Where(f => f.Type == "number").ToList();
        var others = fields.Count - times.Count - numbers.Count;
        // Sources that know they return series declare a frame type or attach labels.
        var type = schema.Prop("meta")?.Str("type");
        var table = rowsMatter && type is null && times.Count > 0 && !numbers.Exists(n => n.Json.Prop("labels")?.EnumerateObject().Any() == true);

        if (numbers.Count > 0 && others == 0 && !table && (times.Count == 1 || (times.Count == 0 && rows == 1)))
        {
            // One time column and one number column per series ("wide" and "multi"), or a single number.
            foreach (var number in numbers)
                AddSeries(refId, frameName, number, number.Json.Labels("labels", ref _truncated), times.FirstOrDefault(), Enumerable.Range(0, rows));
        }
        else if (type == "timeseries-long" && times.Count == 1 && numbers.Count > 0)
        {
            // Rows of all series mixed in one table; the text columns tell them apart.
            var dimensions = fields.Where(f => f.Type is not ("time" or "number")).ToList();
            foreach (var group in Enumerable.Range(0, rows).GroupBy(r => string.Join('\u001f', dimensions.Select(d => At(d, r).Text())), StringComparer.Ordinal))
            {
                var labels = GrafanaApi.Labels(dimensions.Select(d => (d.Name, At(d, group.First()))), ref _truncated);
                foreach (var number in numbers)
                    AddSeries(refId, frameName, number, labels, times[0], group);
            }
        }
        else
        {
            AddTable(refId, frameName, fields, rows);
        }

        return true;
    }

    private static JsonElement At(Field field, int row) => row < field.Values.Length ? field.Values[row] : default;

    private void AddSeries(
        string refId, string? frameName, Field number, IReadOnlyDictionary<string, string> labels, Field? time, IEnumerable<int> rows)
    {
        SeriesTotal++;
        if (Series.Count >= maxSeries)
        {
            _truncated = true;
            return;
        }

        var missing = 0;
        var points = new List<(DateTimeOffset? At, double Value)>();
        foreach (var row in rows)
        {
            // An out-of-range literal parses as infinity, which cannot be written back as JSON.
            if (At(number, row) is { ValueKind: JsonValueKind.Number } cell && cell.TryGetDouble(out var value) && double.IsFinite(value))
                points.Add((time is null ? null : Time(At(time, row)), value));
            else
                missing++;
        }

        List<CounterSampleDto>? samples = null;
        if (includeSamples)
        {
            samples = points.Where(p => p.At is not null).OrderBy(p => p.At)
                .Select(p => new CounterSampleDto { Timestamp = p.At!.Value, Value = p.Value }).ToList();
            _truncated |= samples.Count > MaxSamplesPerSeries;
            samples = samples.TakeLast(MaxSamplesPerSeries).ToList();
        }

        // Not every source returns rows in time order.
        (DateTimeOffset? At, double Value)? last = points.Count == 0 ? null : points.MaxBy(p => p.At ?? DateTimeOffset.MinValue);
        var average = points.Count == 0 ? (double?)null : points.Average(p => p.Value);
        var config = number.Json.Prop("config") ?? default;
        var name = config.Str("displayNameFromDS") ?? config.Str("displayName")
            ?? (number.Name is "" or "Value" or "value" && !string.IsNullOrEmpty(frameName) ? frameName : number.Name);
        Series.Add(new GrafanaSeriesDto
        {
            RefId = refId,
            Name = string.IsNullOrEmpty(name) ? null : TextUtil.Truncate(name, MaxNameLength),
            Labels = labels,
            Min = points.Count == 0 ? null : points.Min(p => p.Value),
            Max = points.Count == 0 ? null : points.Max(p => p.Value),
            Avg = average is { } a && double.IsFinite(a) ? a : null,
            Last = last?.Value,
            LastAt = last?.At,
            Count = points.Count,
            Missing = missing,
            Samples = samples,
        });
    }

    private void AddTable(string refId, string? frameName, List<Field> fields, int rows)
    {
        if (Tables.Count >= MaxTables)
        {
            _truncated = true;
            return;
        }

        _truncated |= rows > MaxTableRows || fields.Count > MaxTableColumns;
        var shown = fields.Take(MaxTableColumns).ToList();
        Tables.Add(new GrafanaTableDto
        {
            RefId = refId,
            Name = string.IsNullOrEmpty(frameName) ? null : TextUtil.Truncate(frameName, MaxNameLength),
            Columns = shown.Select(f => TextUtil.Truncate(f.Name, MaxNameLength)).ToList(),
            Rows = Enumerable.Range(0, Math.Min(rows, MaxTableRows))
                .Select(r => (IReadOnlyList<string?>)shown.Select(f => Cell(f, At(f, r))).ToList()).ToList(),
            RowsTotal = rows,
        });
    }

    private static string? Cell(Field field, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        var text = field.Type == "time" && Time(value) is { } time
            ? time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
            : value.Text() ?? value.GetRawText();
        return TextUtil.Truncate(text, MaxCellLength);
    }

    private static DateTimeOffset? Time(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var ms) && ms is > -62135596800000 and < 253402300800000
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms)
            : null;
}
