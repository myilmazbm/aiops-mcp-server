namespace AiOps.Contracts;

public sealed record GetZabbixHostsResult
{
    /// <summary>ok | partial | unreachable | error. "partial" means the unsupported-item counts are missing.</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    public bool Truncated { get; init; }

    /// <summary>What an incomplete answer may be hiding: Zabbix leaves out what the account may not read.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public IReadOnlyList<ZabbixHostDto> Hosts { get; init; } = [];
}

public sealed record ZabbixHostDto
{
    /// <summary>Technical name, the one used in trigger expressions.</summary>
    public required string Host { get; init; }

    /// <summary>Visible name, the one problems are reported under.</summary>
    public required string Name { get; init; }

    /// <summary>False when monitoring is switched off; availability and values are then stale.</summary>
    public required bool Enabled { get; init; }

    public bool InMaintenance { get; init; }
    public DateTimeOffset? MaintenanceSince { get; init; }

    /// <summary>True when the maintenance also stops data collection, so gaps in the metrics are expected.</summary>
    public bool MaintenanceStopsCollection { get; init; }

    /// <summary>available | unavailable | unknown: the agent that reports on its own (active checks). Null before Zabbix 6.2.</summary>
    public string? ActiveAgent { get; init; }

    /// <summary>The addresses Zabbix polls. Empty for hosts that only push data.</summary>
    public IReadOnlyList<ZabbixInterfaceDto> Interfaces { get; init; } = [];

    /// <summary>The first 10 only, like Templates.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>Only those in groups the account may read. An empty list does not mean that none is linked.</summary>
    public IReadOnlyList<string> Templates { get; init; } = [];

    /// <summary>Enabled items that currently fail to collect. Null when it could not be counted; never read null as zero.</summary>
    public int? UnsupportedItems { get; init; }
}

public sealed record ZabbixInterfaceDto
{
    /// <summary>agent | snmp | ipmi | jmx</summary>
    public required string Type { get; init; }

    public required string Address { get; init; }

    /// <summary>available | unavailable | unknown</summary>
    public required string Availability { get; init; }

    public string? Error { get; init; }
    public DateTimeOffset? UnavailableSince { get; init; }
}
