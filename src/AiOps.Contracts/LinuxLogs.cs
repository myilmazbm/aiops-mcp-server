namespace AiOps.Contracts;

public sealed record GetLinuxLogsResult
{
    public required IReadOnlyList<LinuxServerLogs> Results { get; init; }
}

public sealed record LinuxServerLogs
{
    public required string Server { get; init; }

    /// <summary>ok | partial | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>True when older entries matched but were cut off by the row or size limit.</summary>
    public bool Truncated { get; init; }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<LinuxLogEntry> Entries { get; init; } = [];
}

public sealed record LinuxLogEntry
{
    public required DateTimeOffset Time { get; init; }

    /// <summary>emerg | alert | crit | err | warning | notice | info | debug</summary>
    public string? Priority { get; init; }

    /// <summary>systemd unit, e.g. sshd.service.</summary>
    public string? Unit { get; init; }

    /// <summary>Syslog tag, or the process name when the entry has no tag.</summary>
    public string? Source { get; init; }

    public int? Pid { get; init; }

    /// <summary>Cut to 500 characters.</summary>
    public string? Message { get; init; }
}
