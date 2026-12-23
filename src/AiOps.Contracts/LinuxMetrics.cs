namespace AiOps.Contracts;

public sealed record GetLinuxMetricsResult
{
    public required IReadOnlyList<LinuxServerMetrics> Results { get; init; }
}

/// <summary>Live state of one server. A value that could not be read is null, never 0.</summary>
public sealed record LinuxServerMetrics
{
    public required string Server { get; init; }

    /// <summary>ok | partial | unreachable | error</summary>
    public required string Status { get; init; }

    /// <summary>With partial: the parts that could not be read, and why.</summary>
    public string? Error { get; init; }

    public double? UptimeHours { get; init; }
    public int? CpuCount { get; init; }

    /// <summary>Runnable and disk-waiting tasks averaged over 1, 5 and 15 minutes. Compare with CpuCount.</summary>
    public double? Load1 { get; init; }
    public double? Load5 { get; init; }
    public double? Load15 { get; init; }

    /// <summary>Percent of all processors, measured over about one second. Excludes iowait.</summary>
    public double? CpuUsedPercent { get; init; }
    public double? CpuIowaitPercent { get; init; }

    public LinuxMemory? Memory { get; init; }
    public IReadOnlyList<LinuxFilesystem>? Filesystems { get; init; }
    public IReadOnlyList<LinuxProcess>? TopCpu { get; init; }
    public IReadOnlyList<LinuxProcess>? TopMemory { get; init; }

    /// <summary>systemd units in the state failed.</summary>
    public IReadOnlyList<LinuxFailedUnit>? FailedUnits { get; init; }
}

public sealed record LinuxMemory
{
    public required long TotalMb { get; init; }

    /// <summary>What programs can still get without swapping (MemAvailable), not merely free memory.</summary>
    public required long AvailableMb { get; init; }
    public required double UsedPercent { get; init; }
    public required long SwapTotalMb { get; init; }
    public required long SwapUsedMb { get; init; }
}

public sealed record LinuxFilesystem
{
    public required string MountPoint { get; init; }
    public required string Device { get; init; }
    public required string Type { get; init; }
    public required double SizeGb { get; init; }
    public required double AvailableGb { get; init; }

    /// <summary>As df shows it: relative to the space ordinary users can fill.</summary>
    public required double UsedPercent { get; init; }

    /// <summary>Null when the filesystem has no fixed number of inodes (btrfs, vfat).</summary>
    public double? InodesUsedPercent { get; init; }
}

public sealed record LinuxProcess
{
    public required string Name { get; init; }
    public required int Pid { get; init; }
    public string? User { get; init; }

    /// <summary>100 = one processor fully used, so a process with several threads can exceed 100.</summary>
    public double? CpuPercent { get; init; }

    /// <summary>Resident memory in percent of the installed memory.</summary>
    public double? MemoryPercent { get; init; }
    public required long MemoryMb { get; init; }
}

public sealed record LinuxFailedUnit
{
    public required string Unit { get; init; }

    /// <summary>Null for units of systemd-run: their description is a command line and may hold a password.</summary>
    public string? Description { get; init; }
}
