namespace AiOps.Contracts;

/// <summary>Only the requested sections are populated.</summary>
public sealed record GetLinuxInventoryResult
{
    public required string Server { get; init; }

    /// <summary>ok | partial | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>Why a section is missing or incomplete, by section name.</summary>
    public IReadOnlyDictionary<string, string>? SectionErrors { get; init; }

    /// <summary>Sections with more rows than returned.</summary>
    public IReadOnlyList<string>? TruncatedSections { get; init; }

    public LinuxOs? Os { get; init; }
    public IReadOnlyList<LinuxService>? Services { get; init; }
    public IReadOnlyList<LinuxPackage>? Software { get; init; }
    public IReadOnlyList<LinuxPort>? Ports { get; init; }
    public IReadOnlyList<LinuxDisk>? Disks { get; init; }
    public LinuxNetwork? Network { get; init; }
    public IReadOnlyList<LinuxTimer>? Timers { get; init; }
}

public sealed record LinuxOs
{
    public string? Hostname { get; init; }
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? Kernel { get; init; }
    public string? Architecture { get; init; }

    /// <summary>Hypervisor or container type, "none" on physical hardware.</summary>
    public string? Virtualization { get; init; }
    public string? Hardware { get; init; }
    public string? Cpu { get; init; }
    public string? Timezone { get; init; }
    public DateTimeOffset? BootTime { get; init; }

    /// <summary>enforcing | permissive; null without SELinux.</summary>
    public string? Selinux { get; init; }

    /// <summary>Null when no package on the server keeps track of it; known on Ubuntu and some Debian servers only.</summary>
    public bool? RebootRequired { get; init; }
}

public sealed record LinuxService
{
    public required string Name { get; init; }

    /// <summary>Null for units of systemd-run: their description is a command line and may hold a password.</summary>
    public string? Description { get; init; }

    /// <summary>active | inactive | failed | activating | deactivating; null when systemd has not loaded the unit.</summary>
    public string? State { get; init; }

    /// <summary>running | exited | dead | ...</summary>
    public string? SubState { get; init; }

    /// <summary>enabled | disabled | static | masked | ...; null when the unit has no unit file.</summary>
    public string? StartType { get; init; }
}

public sealed record LinuxPackage
{
    public required string Name { get; init; }
    public string? Version { get; init; }
    public string? Architecture { get; init; }
    public string? Vendor { get; init; }

    /// <summary>Install or last update; null on Debian and Ubuntu, which do not record it.</summary>
    public DateTimeOffset? InstalledAt { get; init; }
}

public sealed record LinuxPort
{
    /// <summary>tcp | udp</summary>
    public required string Protocol { get; init; }
    public required int Port { get; init; }
    public required string Address { get; init; }

    /// <summary>User that owns the socket. The process is not given: only root can see it.</summary>
    public string? User { get; init; }

    /// <summary>systemd unit that owns the socket; null where the installed ss cannot tell.</summary>
    public string? Unit { get; init; }
}

public sealed record LinuxDisk
{
    public required string Name { get; init; }

    /// <summary>disk | part | lvm | crypt | raid1 | rom | ...</summary>
    public string? Type { get; init; }

    /// <summary>Name of the device this one lies on.</summary>
    public string? Parent { get; init; }
    public double? SizeGb { get; init; }
    public string? Filesystem { get; init; }
    public string? MountPoint { get; init; }
    public string? Model { get; init; }
}

public sealed record LinuxNetwork
{
    public required IReadOnlyList<LinuxInterface> Interfaces { get; init; }
    public required IReadOnlyList<string> DefaultGateways { get; init; }
    public required IReadOnlyList<string> DnsServers { get; init; }
    public required IReadOnlyList<string> SearchDomains { get; init; }
}

public sealed record LinuxInterface
{
    public required string Name { get; init; }

    /// <summary>UP | DOWN | UNKNOWN (normal for the loopback interface)</summary>
    public string? State { get; init; }
    public int? Mtu { get; init; }
    public string? Mac { get; init; }

    /// <summary>With prefix length, e.g. 192.0.2.10/24.</summary>
    public required IReadOnlyList<string> Addresses { get; init; }
}

public sealed record LinuxTimer
{
    public required string Name { get; init; }

    /// <summary>Unit the timer starts.</summary>
    public string? Activates { get; init; }
    public DateTimeOffset? NextRun { get; init; }
    public DateTimeOffset? LastRun { get; init; }
}
