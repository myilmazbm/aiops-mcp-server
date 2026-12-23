using System.Text;
using AiOps.Contracts;

namespace AiOps.Mcp.Inventory;

/// <summary>
/// Renders a Linux snapshot as text for embedding. It has to describe the role of the server;
/// a single package among thousands is found by the literal half of search_inventory. Whatever
/// changes by itself (sessions, ephemeral ports, times) stays out: an unchanged server must
/// give an identical text. What tells most comes first, because callers see only the beginning.
/// </summary>
public static class LinuxSummaryBuilder
{
    /// <summary>Building blocks and additions that say nothing about what a server is for.</summary>
    private static readonly string[] DullPrefixes =
    [
        "lib", "python3-", "python-", "perl-", "gpg-pubkey", "kernel", "linux-", "glibc", "gcc-", "fonts-",
        "texlive-", "golang-", "rubygem-", "gir1.2-", "typelib-", "xorg-",
    ];

    private static readonly string[] DullSuffixes =
    [
        "-devel", "-dev", "-doc", "-docs", "-common", "-data", "-debuginfo", "-lang", "-locale", "-libs",
        "-filesystem", "-selinux",
    ];

    public static string Build(LinuxSnapshot snapshot)
    {
        var text = new StringBuilder($"server: {snapshot.Server} (Linux)\n");

        if (snapshot.Read<LinuxOs>("os") is { } os)
        {
            // Not the boot time, the pending reboot or the time zone.
            AppendList(text, "os", new[]
            {
                os.Name, Labelled("kernel", os.Kernel), os.Architecture, Labelled("virtualization", os.Virtualization), os.Hardware,
            }.OfType<string>());
        }

        if (snapshot.Read<IReadOnlyList<LinuxPort>>("ports") is { } ports)
        {
            // Without the default ephemeral range, where RPC and RMI ports change at every
            // restart, and without loopback, where ssh opens a port per forwarded X11 session.
            AppendList(text, "listening ports", ports
                .Where(p => p.Port is < 32768 or > 60999 && !IsLoopback(p.Address))
                .Select(p => (p.Port, Text: $"{p.Port}{(p.Protocol == "udp" ? "/udp" : "")}{(Owner(p) is { } owner ? $" ({owner})" : "")}"))
                .Distinct().OrderBy(p => p.Port).ThenBy(p => p.Text, StringComparer.Ordinal).Select(p => p.Text), 100);
        }

        if (snapshot.Read<IReadOnlyList<LinuxService>>("services") is { } services)
        {
            var startTypes = services.DistinctBy(s => s.Name, StringComparer.Ordinal)
                .ToDictionary(s => s.Name, s => s.StartType, StringComparer.Ordinal);
            // The start type tells services from the instances that systemd creates per session,
            // per connection or for a command; those are static, transient or without a unit file.
            // An indirect service is started by its socket and may stop when idle. An indirect
            // template is one with an enabled instance.
            AppendList(text, "running services", services
                .Where(s => s.SubState == "running" && s.StartType != "indirect"
                    && (s.StartType ?? startTypes.GetValueOrDefault(Template(s.Name))) is not (null or "static" or "transient"))
                .Select(s => WithoutSuffix(s.Name, ".service")).Order(StringComparer.Ordinal), 120);
        }

        if (snapshot.Read<IReadOnlyList<LinuxTimer>>("timers") is { } timers)
        {
            AppendList(text, "timers", timers.Select(t => WithoutSuffix(t.Name, ".timer"))
                .Where(t => !t.StartsWith("run-", StringComparison.Ordinal)).Order(StringComparer.Ordinal), 50);
        }

        if (snapshot.Read<IReadOnlyList<string>>("software") is { } software)
        {
            // Without versions: a patch day must not move the vectors of all servers.
            var names = software.Select(s => s.Split(' ', 2)[0]).ToHashSet(StringComparer.Ordinal);
            AppendList(text, "software", [$"{software.Count} packages"]);
            AppendList(text, "packages", names.Where(n => !IsDull(n, names)).Order(StringComparer.Ordinal));
        }

        return text.ToString();
    }

    private static bool IsDull(string name, HashSet<string> installed)
    {
        if (DullPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))
            || DullSuffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal)))
            return true;

        // php-fpm next to php
        for (var i = name.IndexOf('-'); i > 0; i = name.IndexOf('-', i + 1))
        {
            if (installed.Contains(name[..i]))
                return true;
        }

        return false;
    }

    /// <summary>"[::1]", "127.0.0.53%lo"; ss writes brackets and the interface around an address.</summary>
    private static bool IsLoopback(string address)
    {
        var bare = address.Split('%')[0].Trim('[', ']');
        return bare is "::1" || bare.StartsWith("127.", StringComparison.Ordinal)
            || bare.StartsWith("::ffff:127.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The unit, or the user where the unit is a scope: that name contains the id of a session or container.</summary>
    private static string? Owner(LinuxPort port) => port.Unit switch
    {
        { } unit when unit.EndsWith(".service", StringComparison.Ordinal) => WithoutSuffix(unit, ".service"),
        { } unit when unit.EndsWith(".socket", StringComparison.Ordinal) => WithoutSuffix(unit, ".socket"),
        _ => port.User,
    };

    /// <summary>postgresql@.service for postgresql@16-main.service; the name itself when it is not an instance.</summary>
    private static string Template(string unit)
        => unit.IndexOf('@') is > 0 and var at ? unit[..(at + 1)] + ".service" : unit;

    private static string? Labelled(string label, string? value) => value is null ? null : $"{label} {value}";

    private static string WithoutSuffix(string name, string suffix)
        => name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;

    /// <summary>One line, cut at a whole entry when the summary is full.</summary>
    private static void AppendList(StringBuilder text, string label, IEnumerable<string> entries, int cap = int.MaxValue)
    {
        var start = text.Length;
        foreach (var entry in entries.Take(cap))
        {
            var lead = text.Length == start ? $"{label}: " : "; ";
            if (text.Length + lead.Length + entry.Length + 1 > InventorySummaryBuilder.MaxLength)
                break;
            text.Append(lead).Append(entry);
        }

        if (text.Length > start)
            text.Append('\n');
    }
}
