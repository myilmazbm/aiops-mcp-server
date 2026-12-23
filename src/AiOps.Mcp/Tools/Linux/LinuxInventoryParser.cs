using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AiOps.Contracts;

namespace AiOps.Mcp.Tools.Linux;

internal static partial class LinuxInventoryParser
{
    public static readonly string[] Sections = ["os", "services", "software", "ports", "disks", "network", "timers"];

    /// <summary>Hard cap per section of the tool, as in get_inventory. The nightly sweep passes its own.</summary>
    public const int MaxRows = 500;

    public static GetLinuxInventoryResult Parse(string server, LinuxAnswer answer, IReadOnlyList<string> sections, int maxRows = MaxRows)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var truncated = new List<string>();
        var empty = 0;

        // Reads the parts of one section and notes their problems under the section's name.
        IReadOnlyList<string>[] Rows(string section, params string[] parts)
        {
            var read = parts.Select(p => answer[p]).ToArray();
            var problems = read.Select(r => r.Problem).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            if (problems.Count > 0)
                errors[section] = string.Join("; ", problems);
            if (read.Any(r => r.Truncated))
                truncated.Add(section);
            if (read.All(r => r.Rows.Count == 0) && problems.Count > 0)
                empty++;
            return read.Select(r => r.Rows).ToArray();
        }

        IReadOnlyList<T>? Capped<T>(string section, IEnumerable<T> items)
        {
            var list = items.ToList();
            // An unreadable section is null; an empty list says that there is nothing.
            if (list.Count == 0 && errors.ContainsKey(section))
                return null;
            if (list.Count <= maxRows)
                return list;
            if (!truncated.Contains(section))
                truncated.Add(section);
            return list.Take(maxRows).ToList();
        }

        bool Wanted(string section) => sections.Contains(section, StringComparer.Ordinal);

        var result = new GetLinuxInventoryResult
        {
            Server = server,
            Status = "ok",
            Os = Wanted("os") ? ParseOs(Rows("os", "os")[0]) : null,
            Services = Wanted("services") && Rows("services", "services.units", "services.files") is [var units, var files]
                ? Capped("services", ParseServices(units, files)) : null,
            Software = Wanted("software") ? Capped("software", Rows("software", "software")[0].Select(ParsePackage).OfType<LinuxPackage>()) : null,
            Ports = Wanted("ports") ? Capped("ports", ParsePorts(Rows("ports", "ports")[0])) : null,
            Disks = Wanted("disks") ? Capped("disks", ParseDisks(Rows("disks", "disks")[0])) : null,
            Network = Wanted("network") && Rows("network", "network.links", "network.addresses", "network.routes", "network.dns") is [var links, var addresses, var routes, var dns]
                ? ParseNetwork(links, addresses, routes, dns, l => Capped("network", l) ?? []) : null,
            Timers = Wanted("timers") ? Capped("timers", Rows("timers", "timers")[0].Select(ParseTimer).OfType<LinuxTimer>()) : null,
        };

        return result with
        {
            Status = errors.Count == 0 ? "ok" : empty == sections.Count ? "error" : "partial",
            SectionErrors = errors.Count > 0 ? errors : null,
            TruncatedSections = truncated.Count > 0 ? truncated : null,
        };
    }

    private static LinuxOs? ParseOs(IReadOnlyList<string> rows)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var separator = row.IndexOf('=');
            if (separator > 0 && row[(separator + 1)..].Trim().Trim('"', '\'') is { Length: > 0 } value)
                values.TryAdd(row[..separator], value);
        }

        if (values.Count == 0)
            return null;

        string? Get(string key) => values.GetValueOrDefault(key);
        var zone = Get("timezone");
        var hardware = string.Join(' ', new[] { Get("sys_vendor"), Get("product_name") }.OfType<string>());
        return new LinuxOs
        {
            Hostname = Get("hostname"),
            Name = Get("PRETTY_NAME") ?? Get("NAME"),
            Version = Get("VERSION_ID"),
            Kernel = Get("kernel"),
            Architecture = Get("architecture"),
            Virtualization = Get("virtualization"),
            Hardware = hardware.Length > 0 ? hardware : null,
            Cpu = Get("cpu"),
            // The target of the link /etc/localtime.
            Timezone = zone?.Split("zoneinfo/", 2)[^1],
            BootTime = UnixTime(Get("boot")),
            Selinux = Get("selinux") switch { "1" => "enforcing", "0" => "permissive", _ => null },
            RebootRequired = Get("reboot_required") switch { "1" => true, "0" => false, _ => null },
        };
    }

    internal sealed record UnitRow(string Name, string Load, string State, string SubState, string? Description);

    /// <summary>A row of "systemctl list-units". Older versions put a marker in front of failed units.</summary>
    internal static UnitRow? ParseUnit(string row)
    {
        var match = UnitLine().Match(row);
        return match.Success
            ? new UnitRow(match.Groups["name"].Value, match.Groups["load"].Value, match.Groups["state"].Value,
                match.Groups["sub"].Value, match.Groups["description"].Value.Trim() is { Length: > 0 } d ? d : null)
            : null;
    }

    private static IEnumerable<LinuxService> ParseServices(IReadOnlyList<string> unitRows, IReadOnlyList<string> fileRows)
    {
        // "not-found" units are only mentioned by others, for example in After=.
        var services = unitRows.Select(ParseUnit).OfType<UnitRow>().Where(u => u.Load != "not-found")
            .DistinctBy(u => u.Name, StringComparer.Ordinal)
            .ToDictionary(u => u.Name, u => new LinuxService
            {
                Name = u.Name,
                Description = u.Description,
                State = u.State,
                SubState = u.SubState,
            }, StringComparer.Ordinal);
        foreach (var columns in fileRows.Select(r => r.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(c => c.Length >= 2))
        {
            services[columns[0]] = (services.GetValueOrDefault(columns[0]) ?? new LinuxService { Name = columns[0] })
                with { StartType = columns[1] };
        }

        return services.Values.OrderBy(s => s.Name, StringComparer.Ordinal);
    }

    private static LinuxPackage? ParsePackage(string row)
    {
        var columns = row.Split('\t');
        string? Get(int index) => index < columns.Length && columns[index] is not ("" or "(none)") ? columns[index] : null;
        return columns.Length < 2 ? null : new LinuxPackage
        {
            Name = columns[0],
            Version = Get(1),
            Architecture = Get(2),
            Vendor = Get(3),
            InstalledAt = UnixTime(Get(4)),
        };
    }

    private static IEnumerable<LinuxPort> ParsePorts(IReadOnlyList<string> rows)
    {
        var users = rows.Select(r => r.Split(' ', 3)).Where(c => c is ["user", _, _])
            .DistinctBy(c => c[1], StringComparer.Ordinal).ToDictionary(c => c[1], c => c[2], StringComparer.Ordinal);

        // Several sockets on one port (SO_REUSEPORT) are one listener to the reader.
        return rows.Select(Parse).OfType<LinuxPort>().Distinct()
            .OrderBy(p => p.Port).ThenBy(p => p.Protocol, StringComparer.Ordinal).ThenBy(p => p.Address, StringComparer.Ordinal);

        LinuxPort? Parse(string row)
        {
            var match = SocketLine().Match(row);
            if (!match.Success || !int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                return null;

            // ss leaves out the user id of root; the inode shows that details were printed at all.
            var rest = match.Groups["rest"].Value;
            var uid = SocketUser().Match(rest) is { Success: true } u ? u.Groups[1].Value : rest.Contains("ino:", StringComparison.Ordinal) ? "0" : null;
            return new LinuxPort
            {
                Protocol = match.Groups["protocol"].Value,
                Address = match.Groups["address"].Value,
                Port = port,
                User = uid is null ? null : users.GetValueOrDefault(uid) ?? uid,
                Unit = SocketGroup().Match(rest) is { Success: true } g ? g.Groups[1].Value : null,
            };
        }
    }

    private static IEnumerable<LinuxDisk> ParseDisks(IReadOnlyList<string> rows)
    {
        var disks = rows.Select(row => Pair().Matches(row).DistinctBy(m => m.Groups[1].Value, StringComparer.Ordinal)
            .ToDictionary(m => m.Groups[1].Value, m => Unescape(m.Groups[2].Value).Trim(), StringComparer.Ordinal))
            .Where(d => Get(d, "NAME") is not null).ToList();
        // PKNAME is the name in the kernel, such as dm-0. A device-mapper device is listed as, say, mpatha.
        var names = disks.Where(d => Get(d, "KNAME") is not null).DistinctBy(d => d["KNAME"], StringComparer.Ordinal)
            .ToDictionary(d => d["KNAME"], d => d["NAME"], StringComparer.Ordinal);

        return disks.Select(d => new LinuxDisk
        {
            Name = d["NAME"],
            Type = Get(d, "TYPE"),
            Parent = Get(d, "PKNAME") is { } parent ? names.GetValueOrDefault(parent, parent) : null,
            SizeGb = long.TryParse(Get(d, "SIZE"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                ? Math.Round(bytes / 1024.0 / 1024 / 1024, 1) : null,
            Filesystem = Get(d, "FSTYPE"),
            MountPoint = Get(d, "MOUNTPOINT"),
            Model = Get(d, "MODEL"),
        }).Distinct();

        static string? Get(Dictionary<string, string> values, string key)
            => values.GetValueOrDefault(key) is { Length: > 0 } value ? value : null;

        // lsblk writes every byte that is not plain ASCII as \xNN.
        static string Unescape(string text) => EscapedBytes().Replace(text,
            m => Encoding.UTF8.GetString(Convert.FromHexString(m.Value.Replace(@"\x", string.Empty, StringComparison.Ordinal))));
    }

    private static LinuxNetwork ParseNetwork(
        IReadOnlyList<string> links, IReadOnlyList<string> addresses, IReadOnlyList<string> routes, IReadOnlyList<string> dns,
        Func<IEnumerable<LinuxInterface>, IReadOnlyList<LinuxInterface>> cap)
    {
        // Link-local addresses exist on every interface and say nothing.
        var byInterface = addresses.Select(a => AddressLine().Match(a)).Where(m => m.Success)
            .Where(m => !m.Groups[2].Value.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase))
            .ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);
        var interfaces = links.Select(l => LinkLine().Match(l)).Where(m => m.Success).Select(m => new LinuxInterface
        {
            Name = m.Groups["name"].Value,
            State = LinkState().Match(m.Value) is { Success: true } s ? s.Groups[1].Value : null,
            Mtu = LinkMtu().Match(m.Value) is { Success: true } mtu ? int.Parse(mtu.Groups[1].Value, CultureInfo.InvariantCulture) : null,
            Mac = LinkMac().Match(m.Value) is { Success: true } mac ? mac.Groups[1].Value : null,
            Addresses = byInterface[m.Groups["name"].Value].ToList(),
        });
        var resolver = dns.Select(r => r.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)).Where(c => c.Length >= 2).ToList();
        return new LinuxNetwork
        {
            Interfaces = cap(interfaces),
            DefaultGateways = routes.Where(r => r.StartsWith("default ", StringComparison.Ordinal))
                .SelectMany(r => Gateway().Matches(r)).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList(),
            DnsServers = resolver.Where(c => c[0] == "nameserver").Select(c => c[1]).ToList(),
            SearchDomains = resolver.Where(c => c[0] is "search" or "domain").SelectMany(c => c[1..]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    private static LinuxTimer? ParseTimer(string row)
    {
        var match = TimerLine().Match(row);
        return !match.Success ? null : new LinuxTimer
        {
            Name = match.Groups["name"].Value,
            Activates = match.Groups["activates"].Value.Trim() is { Length: > 1 } activates ? activates : null,
            NextRun = Time(match.Groups["next"]),
            LastRun = Time(match.Groups["last"]),
        };

        static DateTimeOffset? Time(Group group)
            => DateTimeOffset.TryParseExact(group.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
    }

    private static DateTimeOffset? UnixTime(string? seconds)
        => long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(value) : null;

    // NonBacktracking where the other engine takes quadratic time or worse: a compromised server
    // chooses these rows, and up to 4 MB of them would keep a processor busy for hours.

    [GeneratedRegex(@"^\s*(?:[^\sA-Za-z0-9]\s+)?(?<name>\S+\.[a-z]+)\s+(?<load>\S+)\s+(?<state>\S+)\s+(?<sub>\S+)(?<description>.*)$")]
    private static partial Regex UnitLine();

    [GeneratedRegex(@"^(?<protocol>tcp|udp)\s+\S+\s+\d+\s+\d+\s+(?<address>\S+):(?<port>\d+)\s+\S+(?<rest>.*)$")]
    private static partial Regex SocketLine();

    [GeneratedRegex(@"\buid:(\d+)")]
    private static partial Regex SocketUser();

    /// <summary>The innermost systemd unit in the path of the control group.</summary>
    [GeneratedRegex(@"\bcgroup:/(?:\S*/)?([^/\s]+\.(?:service|socket|scope))(?:[/\s]|$)", RegexOptions.NonBacktracking)]
    private static partial Regex SocketGroup();

    [GeneratedRegex(@"([A-Z:_-]+)=""([^""]*)""", RegexOptions.NonBacktracking)]
    private static partial Regex Pair();

    [GeneratedRegex(@"(?:\\x[0-9a-fA-F]{2})+")]
    private static partial Regex EscapedBytes();

    [GeneratedRegex(@"^\d+:\s+(?<name>[^:@\s]+)(?:@[^:\s]+)?:\s.*$")]
    private static partial Regex LinkLine();

    [GeneratedRegex(@"\sstate\s+(\S+)")]
    private static partial Regex LinkState();

    [GeneratedRegex(@"\smtu\s+(\d{1,9})\b")]
    private static partial Regex LinkMtu();

    [GeneratedRegex(@"\slink/ether\s+([0-9a-f:]{17})\b")]
    private static partial Regex LinkMac();

    [GeneratedRegex(@"^\d+:\s+(\S+)\s+inet6?\s+(\S+)")]
    private static partial Regex AddressLine();

    /// <summary>A multipath route has one for each of its next hops.</summary>
    [GeneratedRegex(@"\bvia\s+(?:inet6?\s+)?(\S+)")]
    private static partial Regex Gateway();

    /// <summary>
    /// The columns of "systemctl list-timers" have no fixed width and the relative times
    /// between them contain spaces, so the dates and the unit name are the anchors.
    /// </summary>
    [GeneratedRegex(@"^\s*(?:[A-Z][a-z]{2} (?<next>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) UTC|n/a|-)\s.*?(?:[A-Z][a-z]{2} (?<last>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) UTC\s.*?)?(?<name>\S+\.timer)(?<activates>.*)$", RegexOptions.NonBacktracking)]
    private static partial Regex TimerLine();
}
