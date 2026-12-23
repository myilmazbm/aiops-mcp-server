using System.Globalization;
using System.Text.RegularExpressions;
using AiOps.Contracts;

namespace AiOps.Mcp.Tools.Linux;

internal static partial class LinuxMetricsParser
{
    private const int TopProcesses = 10;
    private const int MaxRows = 100;

    /// <summary>Clock ticks per second in /proc; 100 on every architecture the supported distributions run on.</summary>
    private const double TicksPerSecond = 100;

    public static LinuxServerMetrics Parse(string server, LinuxAnswer answer)
    {
        var problems = new List<string>();
        LinuxSection Section(string name)
        {
            var section = answer[name];
            if (section.Problem is not null)
                problems.Add($"{name}: {section.Problem}");
            else if (section.Truncated)
                problems.Add($"{name}: incomplete");
            return section;
        }

        var host = Section("host").Rows.Select(Split).ToLookup(c => c[0], StringComparer.Ordinal);
        var uptime = host["uptime"].FirstOrDefault();
        var load = host["loadavg"].FirstOrDefault();

        var memorySection = Section("memory");
        var memory = ParseMemory(memorySection.Rows, out var totalKb);
        if (memory is null && memorySection.Problem is null)
            problems.Add("memory: no data");

        var filesystemSection = Section("filesystems");
        var filesystems = filesystemSection.Rows.Select(ParseFilesystem).OfType<LinuxFilesystem>()
            .OrderByDescending(f => f.UsedPercent).ToList();
        if (filesystems.Count == 0 && filesystemSection.Problem is null)
            problems.Add("filesystems: no data");
        if (filesystems.Count > MaxRows)
            problems.Add($"filesystems: only the {MaxRows} fullest of {filesystems.Count} are listed");

        var unitSection = Section("failed_units");
        var units = unitSection.Rows.Select(LinuxInventoryParser.ParseUnit).OfType<LinuxInventoryParser.UnitRow>()
            .Select(u => new LinuxFailedUnit { Unit = u.Name, Description = u.Description }).ToList();
        if (units.Count > MaxRows)
            problems.Add($"failed_units: only {MaxRows} of {units.Count} are listed");

        var activity = ParseActivity(Section("activity").Rows, totalKb);

        return new LinuxServerMetrics
        {
            Server = server,
            Status = problems.Count == 0 ? "ok" : "partial",
            Error = problems.Count == 0 ? null : TextUtil.Truncate(string.Join("; ", problems), 1000),
            UptimeHours = Number(uptime, 1) is { } seconds ? Math.Round(seconds / 3600, 1) : null,
            CpuCount = (int?)Number(host["cpus"].FirstOrDefault(), 1),
            Load1 = Number(load, 1),
            Load5 = Number(load, 2),
            Load15 = Number(load, 3),
            CpuUsedPercent = activity.Used,
            CpuIowaitPercent = activity.Iowait,
            Memory = memory,
            Filesystems = filesystems.Count > 0 ? filesystems.Take(MaxRows).ToList() : null,
            TopCpu = activity.TopCpu,
            TopMemory = activity.TopMemory,
            // An empty list means "none failed", so it must not stand for "could not be read".
            FailedUnits = unitSection.Problem is null || units.Count > 0 ? units.Take(MaxRows).ToList() : null,
        };
    }

    private static string[] Split(string row) => row.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } c ? c : [""];

    private static double? Number(string[]? columns, int index)
        => columns is not null && index < columns.Length ? Number(columns[index]) : null;

    /// <summary>
    /// JSON has no NaN and no infinity: one such value from one server would cost the results of
    /// all. Limiting size and precision here keeps every quotient below finite as well.
    /// </summary>
    private static double? Number(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && Math.Abs(number) < 1e18
            ? Math.Round(number, 3) : null;

    private static LinuxMemory? ParseMemory(IReadOnlyList<string> rows, out double totalKb)
    {
        var values = rows.Select(Split).Where(c => Number(c, 1) is not null)
            .GroupBy(c => c[0].TrimEnd(':'), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Number(g.First(), 1)!.Value, StringComparer.Ordinal);
        if (!values.TryGetValue("MemTotal", out totalKb) || totalKb <= 0)
            return null;

        // MemAvailable is missing before kernel 3.14; this is the estimate that was used then.
        if (!values.TryGetValue("MemAvailable", out var available))
            available = values.GetValueOrDefault("MemFree") + values.GetValueOrDefault("Buffers") + values.GetValueOrDefault("Cached");
        var swap = values.GetValueOrDefault("SwapTotal");
        return new LinuxMemory
        {
            TotalMb = (long)(totalKb / 1024),
            AvailableMb = (long)(available / 1024),
            UsedPercent = Percent(totalKb - available, totalKb),
            SwapTotalMb = (long)(swap / 1024),
            SwapUsedMb = (long)((swap - values.GetValueOrDefault("SwapFree")) / 1024),
        };
    }

    private static LinuxFilesystem? ParseFilesystem(string row)
    {
        var match = FilesystemRow().Match(row);
        if (!match.Success)
            return null;

        double Value(string group) => double.Parse(match.Groups[group].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var used = Value("used");
        // df prints a negative number once root has eaten into the reserved blocks.
        var available = Math.Max(0, Value("avail"));
        var hasInodes = match.Groups["inodes"].Value is not ("-" or "0") && match.Groups["iused"].Value != "-";
        return new LinuxFilesystem
        {
            Device = match.Groups["device"].Value,
            Type = match.Groups["type"].Value,
            SizeGb = Math.Round(Value("size") / 1024 / 1024, 1),
            AvailableGb = Math.Round(available / 1024 / 1024, 1),
            UsedPercent = Percent(used, used + available),
            InodesUsedPercent = hasInodes ? Percent(Value("iused"), Value("inodes")) : null,
            MountPoint = match.Groups["mount"].Value,
        };
    }

    private sealed record Activity(double? Used, double? Iowait, IReadOnlyList<LinuxProcess>? TopCpu, IReadOnlyList<LinuxProcess>? TopMemory);

    private static Activity ParseActivity(IReadOnlyList<string> rows, double totalKb)
    {
        var pageKb = 4.0;
        var uptimes = new List<double>();
        var samples = new List<double[]>();
        var users = new Dictionary<string, string>(StringComparer.Ordinal);
        var processes = new List<(double Ticks, double Pages, int Pid, string Uid, string Name)>();
        foreach (var row in rows)
        {
            // The name comes last because it may contain spaces.
            var columns = row.Split(' ', 6);
            switch (columns[0])
            {
                case "pagesize" when Number(columns, 1) is > 0 and var size:
                    pageKb = size / 1024;
                    break;
                case "uptime" when Number(columns, 1) is { } uptime:
                    uptimes.Add(uptime);
                    break;
                case "cpu":
                    // user nice system idle iowait irq softirq steal; guest time is part of user.
                    samples.Add(Split(row).Skip(1).Take(8).Select(v => Number(v) ?? 0).ToArray());
                    break;
                case "user" when columns.Length >= 3:
                    users[columns[1]] = string.Join(' ', columns[2..]);
                    break;
                case "process" when columns.Length == 6 && Number(columns, 1) is { } ticks && Number(columns, 2) is { } pages
                    && int.TryParse(columns[3], NumberStyles.None, CultureInfo.InvariantCulture, out var pid):
                    processes.Add((ticks, pages, pid, columns[4], columns[5]));
                    break;
            }
        }

        double? used = null, iowait = null;
        if (samples is [{ Length: >= 5 } first, { Length: >= 5 } second] && first.Length == second.Length)
        {
            // iowait can run backwards by a tick or two, hence the lower bound.
            var delta = second.Zip(first, (b, a) => Math.Max(0, b - a)).ToArray();
            var total = delta.Sum();
            if (total > 0)
            {
                used = Percent(total - delta[3] - delta[4], total);
                iowait = Percent(delta[4], total);
            }
        }

        var seconds = uptimes is [var start, var end] && end > start ? end - start : 0;
        LinuxProcess Process((double Ticks, double Pages, int Pid, string Uid, string Name) p) => new()
        {
            Name = p.Name,
            Pid = p.Pid,
            User = users.GetValueOrDefault(p.Uid) ?? (p.Uid == "-" ? null : p.Uid),
            CpuPercent = seconds > 0 ? Math.Round(Math.Max(0, p.Ticks) / TicksPerSecond / seconds * 100, 1) : null,
            MemoryPercent = totalKb > 0 ? Percent(p.Pages * pageKb, totalKb) : null,
            MemoryMb = (long)(p.Pages * pageKb / 1024),
        };

        return processes.Count == 0
            ? new Activity(used, iowait, null, null)
            : new Activity(used, iowait,
                processes.Where(p => p.Ticks > 0).OrderByDescending(p => p.Ticks).ThenBy(p => p.Pid).Take(TopProcesses).Select(Process).ToList(),
                processes.Where(p => p.Pages > 0).OrderByDescending(p => p.Pages).ThenBy(p => p.Pid).Take(TopProcesses).Select(Process).ToList());
    }

    private static double Percent(double part, double whole) => whole > 0 ? Math.Round(part / whole * 100, 1) : 0;

    // NonBacktracking: see LinuxInventoryParser. The number of digits is limited as in Number.
    [GeneratedRegex(@"^(?<device>\S.*?)\s+(?<type>\S+)\s+(?<size>\d{1,18})\s+(?<used>\d{1,18})\s+(?<avail>-?\d{1,18})\s+(?<inodes>-|\d{1,18})\s+(?<iused>-|\d{1,18})\s+(?<mount>/.*)$", RegexOptions.NonBacktracking)]
    private static partial Regex FilesystemRow();
}
