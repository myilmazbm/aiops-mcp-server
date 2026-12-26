namespace AiOps.Contracts;

public sealed record GetGrafanaPanelDataResult
{
    /// <summary>ok | partial | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }
    public string? DashboardTitle { get; init; }
    public string? PanelTitle { get; init; }
    public string? PanelType { get; init; }

    /// <summary>Grafana unit id configured on the panel, e.g. "percent", "bytes", "s".</summary>
    public string? Unit { get; init; }

    /// <summary>The time window actually queried (UTC).</summary>
    public DateTimeOffset WindowStart { get; init; }
    public DateTimeOffset WindowEnd { get; init; }

    /// <summary>
    /// Seconds between two points ($__interval); a count per bucket in the results covers this much time.
    /// Null when nothing was queried or the queries differ; Notes then has the step of each.
    /// </summary>
    public double? StepSeconds { get; init; }

    /// <summary>Dashboard variables the panel uses, with the value used in this call.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<GrafanaQueryOutcomeDto> Queries { get; init; } = [];
    public IReadOnlyList<GrafanaSeriesDto> Series { get; init; } = [];

    /// <summary>Series returned by Grafana before the cap.</summary>
    public int SeriesTotal { get; init; }

    public IReadOnlyList<GrafanaTableDto> Tables { get; init; } = [];

    /// <summary>True when series, samples, labels, tables, rows or columns were left out because of the caps.</summary>
    public bool Truncated { get; init; }

    /// <summary>Ways in which these numbers differ from what the panel shows in a browser.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>Outcome of one of the panel's stored queries.</summary>
public sealed record GrafanaQueryOutcomeDto
{
    public required string RefId { get; init; }
    public string? DatasourceType { get; init; }

    /// <summary>ok | nodata | error | unreachable | skipped (skipped = never sent, see Error)</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>The query after variable replacement, truncated.</summary>
    public string? Text { get; init; }
}

public sealed record GrafanaSeriesDto
{
    public required string RefId { get; init; }
    public string? Name { get; init; }
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>Statistics are null when the series has no numeric value at all.</summary>
    public double? Min { get; init; }
    public double? Avg { get; init; }
    public double? Max { get; init; }
    public double? Last { get; init; }

    /// <summary>Numeric points the statistics are based on.</summary>
    public required int Count { get; init; }

    /// <summary>Points that were null, NaN or infinite.</summary>
    public int Missing { get; init; }

    public DateTimeOffset? LastAt { get; init; }

    /// <summary>Raw samples, newest last; only populated when explicitly requested.</summary>
    public IReadOnlyList<CounterSampleDto>? Samples { get; init; }
}

/// <summary>A result that is not a time series: a SQL table, log lines, a list.</summary>
public sealed record GrafanaTableDto
{
    public required string RefId { get; init; }
    public string? Name { get; init; }
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>Cells as text: times are ISO-8601 UTC, numbers use a decimal point, long text is truncated.</summary>
    public required IReadOnlyList<IReadOnlyList<string?>> Rows { get; init; }

    /// <summary>Rows returned by Grafana before the cap.</summary>
    public required int RowsTotal { get; init; }
}
