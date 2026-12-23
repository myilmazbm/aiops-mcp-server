namespace AiOps.Contracts;

public sealed record GetZabbixMetricsResult
{
    /// <summary>ok | partial | unreachable | error. "partial" means some statistics are missing or cover less than the window; see Error.</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>True when more items matched than were returned.</summary>
    public bool Truncated { get; init; }

    /// <summary>Visible name of the host the metrics belong to.</summary>
    public string? Host { get; init; }

    public DateTimeOffset? WindowStart { get; init; }
    public DateTimeOffset? WindowEnd { get; init; }

    public IReadOnlyList<ZabbixMetricSeriesDto> Series { get; init; } = [];
}

public sealed record ZabbixMetricSeriesDto
{
    public required string ItemId { get; init; }
    public required string Name { get; init; }
    public required string Key { get; init; }
    public string? Units { get; init; }

    /// <summary>
    /// Where the statistics come from. history: every collected value. trends: Zabbix's own hourly
    /// min/avg/max, plus the raw values of the last one to two hours (none if the item keeps no
    /// raw values). last_value: no statistics, because the item is not numeric or nothing is
    /// stored for the window.
    ///
    /// Zabbix rounds the hourly average of integer items down, so for a 0/1 item (ping, service
    /// up) a trends average is unreliable; its min and max are exact.
    /// </summary>
    public required string Source { get; init; }

    public long SampleCount { get; init; }
    public double? Min { get; init; }
    /// <summary>Null although Min and Max are set when the values are too large to add up.</summary>
    public double? Avg { get; init; }
    public double? Max { get; init; }

    /// <summary>Oldest value the statistics include. Clearly later than WindowStart means the window is not fully covered.</summary>
    public DateTimeOffset? FirstSampleAt { get; init; }

    /// <summary>Null when Zabbix has no current value and only hourly averages are left of the older ones.</summary>
    public double? Last { get; init; }

    /// <summary>Last value of a text or log item, cut to 300 characters.</summary>
    public string? LastText { get; init; }

    public DateTimeOffset? LastValueAt { get; init; }

    /// <summary>Why the item currently fails to collect; null when it works.</summary>
    public string? Error { get; init; }

    /// <summary>Only when requested: the newest 200 values, oldest first. With source "trends" the older ones are hourly averages.</summary>
    public IReadOnlyList<CounterSampleDto>? Samples { get; init; }
}
