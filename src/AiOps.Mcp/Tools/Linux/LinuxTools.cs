using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using AiOps.Contracts;
using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools.Linux;

/// <summary>
/// Live diagnostics of Linux servers. The counterpart of the JEA endpoint is the aiops-reader
/// role on each target (deploy/linux): it alone decides what a request may do, and it runs
/// under an account without privileges.
/// </summary>
[McpServerToolType]
public static class LinuxTools
{
    public const int DefaultMaxLines = 200;
    /// <summary>Hard ceiling; requests above it are clamped, never honored.</summary>
    public const int MaxLinesCeiling = 1000;
    public const int MaxMessageLength = 500;
    /// <summary>What the role decodes at most for one value.</summary>
    private const int MaxValueBytes = 255;

    [McpServerTool(Name = "get_linux_servers", ReadOnly = true)]
    [Description("Lists the Linux servers that the other get_linux_* tools can reach. Call it first: those tools accept only names from this list. It reads the configuration and does not contact the servers.")]
    public static GetLinuxServersResult GetLinuxServers(
        IOptions<LinuxOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Part of the name, or a pattern with * and ?, e.g. 'web' or 'db*' (optional)")] string? filter = null)
    {
        var linux = RequireConfigured(options);
        var pattern = string.IsNullOrWhiteSpace(filter) ? "*"
            : filter.AsSpan().ContainsAny('*', '?') ? filter.Trim() : $"*{filter.Trim()}*";
        var servers = linux.Servers
            .Where(s => FileSystemName.MatchesSimpleExpression(pattern, s, ignoreCase: true))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_linux_servers").LogInformation(
            "get_linux_servers filter={Filter} results={Count}", filter, servers.Count);

        return new GetLinuxServersResult { Servers = servers, Configured = linux.Servers.Length };
    }

    [McpServerTool(Name = "get_linux_logs", ReadOnly = true)]
    [Description("Reads the systemd journal (system, service and kernel messages) of one or more Linux servers, newest entry first. Filtering runs on the target. Narrow the query with unit, priority or text before raising max_lines. truncated=true means that older matching entries were cut off: shorten the time window or add a filter. Entries older than the server's journal, which often starts at the last boot, are missing without notice: an empty result does not prove that nothing was logged. Messages are cut to 500 characters. Log files that programs write themselves, such as /var/log/nginx/access.log, are not covered.")]
    public static async Task<GetLinuxLogsResult> GetLinuxLogs(
        ILinuxExecutor executor,
        IOptions<LinuxOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Server names from get_linux_servers")] string[] servers,
        [Description("Start of the time window (ISO-8601)")] DateTimeOffset start,
        [Description("End of the time window (ISO-8601)")] DateTimeOffset end,
        [Description("systemd unit, exact name, e.g. 'nginx' or 'systemd-logind.service'. An alias finds nothing: the SSH server is 'sshd' on RHEL, Oracle Linux and SLES, but 'ssh' on Debian and Ubuntu (optional)")] string? unit = null,
        [Description("Lowest severity to return: emerg | alert | crit | err | warning | notice | info | debug. 'err' returns err and everything worse (optional)")] string? priority = null,
        [Description("Only entries whose message contains this text; upper and lower case of A-Z are equal, no wildcards (optional)")] string? text = null,
        [Description("Maximum entries per server (default 200, hard cap 1000)")] int max_lines = DefaultMaxLines,
        CancellationToken cancellationToken = default)
    {
        var linux = RequireConfigured(options);
        var targets = Resolve(linux, servers);
        if (end <= start)
            throw new McpException("end must be after start.");

        var maxLines = Math.Clamp(max_lines, 1, MaxLinesCeiling);
        var values = new List<(string, string)>
        {
            ("since", UnixSeconds(start.ToUnixTimeSeconds())),
            // Rounded up, so that entries within the last second are not lost.
            ("until", UnixSeconds((end.ToUnixTimeMilliseconds() + 999) / 1000)),
            // One more than asked for, to notice truncation.
            ("max", (maxLines + 1).ToString(CultureInfo.InvariantCulture)),
        };
        if (!string.IsNullOrWhiteSpace(unit))
            values.Add(("unit", Limited(unit.Trim(), nameof(unit))));
        if (!string.IsNullOrWhiteSpace(priority))
            values.Add(("priority", PriorityNumber(priority.Trim())));
        if (!string.IsNullOrEmpty(text))
            values.Add(("text", Limited(text, nameof(text))));
        var request = new LinuxRequest("logs", [.. values]);

        var stopwatch = Stopwatch.StartNew();
        var results = await QueryAsync(executor, linux, targets, request,
            (call, answer) =>
            {
                var section = answer["entries"];
                var entries = section.Rows.Select(r => LinuxLogParser.Parse(r, MaxMessageLength)).OfType<LinuxLogEntry>().ToList();
                return new LinuxServerLogs
                {
                    Server = call.Server,
                    // A problem with entries is, for example, a search that ran out of time.
                    Status = section.Problem is null ? "ok" : entries.Count > 0 ? "partial" : "error",
                    Error = section.Problem,
                    Truncated = section.Truncated || entries.Count > maxLines,
                    Entries = entries.OrderByDescending(e => e.Time).Take(maxLines).ToList(),
                };
            },
            (server, status, error) => new LinuxServerLogs { Server = server, Status = status, Error = error },
            cancellationToken).ConfigureAwait(false);

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_linux_logs").LogInformation(
            "get_linux_logs servers={ServerCount} start={Start:o} end={End:o} unit={Unit} priority={Priority} text={Text} maxLines={MaxLines} took {ElapsedMs} ms, {EntryCount} entries",
            targets.Count, start, end, unit, priority, text, maxLines, stopwatch.ElapsedMilliseconds, results.Sum(r => r.Entries.Count));

        return new GetLinuxLogsResult { Results = results };
    }

    [McpServerTool(Name = "get_linux_metrics", ReadOnly = true)]
    [Description("Current state of one or more Linux servers: uptime, load, processor use and iowait (measured over about one second), memory, swap, local filesystems with space and inodes (fullest first), the 10 processes that use most processor time and most memory, and failed systemd units. The first call to make when a server is slow or has a problem. Command lines of processes are never returned, and network filesystems are not listed. A null value could not be read; status is then 'partial' and error says why. error also names filesystems that are missing from the list because only root can reach them.")]
    public static async Task<GetLinuxMetricsResult> GetLinuxMetrics(
        ILinuxExecutor executor,
        IOptions<LinuxOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Server names from get_linux_servers")] string[] servers,
        CancellationToken cancellationToken = default)
    {
        var linux = RequireConfigured(options);
        var targets = Resolve(linux, servers);

        var stopwatch = Stopwatch.StartNew();
        var results = await QueryAsync(executor, linux, targets, new LinuxRequest("metrics"),
            (call, answer) => LinuxMetricsParser.Parse(call.Server, answer),
            (server, status, error) => new LinuxServerMetrics { Server = server, Status = status, Error = error },
            cancellationToken).ConfigureAwait(false);

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_linux_metrics").LogInformation(
            "get_linux_metrics servers={ServerCount} ok={OkCount} took {ElapsedMs} ms",
            targets.Count, results.Count(r => r.Status == "ok"), stopwatch.ElapsedMilliseconds);

        return new GetLinuxMetricsResult { Results = results };
    }

    [McpServerTool(Name = "get_linux_inventory", ReadOnly = true)]
    [Description("Reads inventory sections of one Linux server. os: distribution, kernel, hardware, boot time. services: systemd services with state and start type. software: installed rpm or deb packages. ports: listening TCP and UDP ports with the user and, on newer systems, the systemd unit that owns them; the owning process is not returned because only root can see it. disks: block devices (for free space use get_linux_metrics). network: interfaces, addresses, gateways, DNS. timers: systemd timers (cron jobs are not read). Each section is capped at 500 rows; use name_contains to find a service or package beyond that.")]
    public static async Task<GetLinuxInventoryResult> GetLinuxInventory(
        ILinuxExecutor executor,
        IOptions<LinuxOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Server name from get_linux_servers")] string server,
        [Description("Sections to read: os|services|software|ports|disks|network|timers")] string[] sections,
        [Description("Return only services and packages whose name contains this text, e.g. 'openssl' (optional; other sections ignore it)")] string? name_contains = null,
        CancellationToken cancellationToken = default)
    {
        var linux = RequireConfigured(options);
        var target = Resolve(linux, [server])[0];
        if (sections is not { Length: > 0 })
            throw new McpException("sections must contain at least one section name.");

        var wanted = sections.Select(s => (s ?? string.Empty).Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        var unknown = wanted.Except(LinuxInventoryParser.Sections, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            throw new McpException($"Unknown section(s): {string.Join(", ", unknown)}. Valid: {string.Join("|", LinuxInventoryParser.Sections)}");

        var values = new List<(string, string)> { ("sections", string.Join(',', wanted)) };
        if (!string.IsNullOrWhiteSpace(name_contains))
            values.Add(("name", Limited(name_contains.Trim(), nameof(name_contains))));

        var stopwatch = Stopwatch.StartNew();
        var result = (await QueryAsync(executor, linux, [target], new LinuxRequest("inventory", [.. values]),
            (call, answer) => LinuxInventoryParser.Parse(call.Server, answer, wanted),
            (name, status, error) => new GetLinuxInventoryResult { Server = name, Status = status, Error = error },
            cancellationToken).ConfigureAwait(false))[0];

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_linux_inventory").LogInformation(
            "get_linux_inventory server={Server} sections={Sections} name={Name} status={Status} took {ElapsedMs} ms",
            target, string.Join(",", wanted), name_contains, result.Status, stopwatch.ElapsedMilliseconds);

        return result;
    }

    /// <summary>Asks every server; whatever goes wrong with one of them stays in its own result.</summary>
    private static Task<IReadOnlyList<T>> QueryAsync<T>(
        ILinuxExecutor executor, LinuxOptions options, IReadOnlyList<string> servers, LinuxRequest request,
        Func<LinuxCallResult, LinuxAnswer, T> map, Func<string, string, string?, T> fail, CancellationToken cancellationToken)
        => FanOut.RunAsync(servers, options.MaxConcurrency, async server =>
        {
            try
            {
                var call = await executor.InvokeAsync(server, request, cancellationToken).ConfigureAwait(false);
                return call is { Status: ServerCallStatus.Ok, Answer: { } answer } ? map(call, answer) : fail(server, call.Status.ToWire(), call.Error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return fail(server, "error", ex.Message);
            }
        }, cancellationToken);

    private static LinuxOptions RequireConfigured(IOptions<LinuxOptions> options)
        => options.Value.Problem() is { } problem
            ? throw new McpException($"The Linux tools are not configured correctly. {problem}")
            : options.Value;

    /// <summary>Replaces each requested name by its configured spelling. Nothing else ever reaches ssh.</summary>
    private static IReadOnlyList<string> Resolve(LinuxOptions options, string[] servers)
    {
        if (servers is not { Length: > 0 })
            throw new McpException("servers must contain at least one server name.");

        var resolved = servers.Select(name => (Name: name, Configured: options.Servers.FirstOrDefault(
            s => string.Equals(s, name?.Trim(), StringComparison.OrdinalIgnoreCase)))).ToList();
        var unknown = resolved.Where(r => r.Configured is null).Select(r => TextUtil.Truncate(r.Name ?? "(null)", 100)).Take(10).ToList();
        return unknown.Count > 0
            ? throw new McpException($"Not a configured Linux server: {string.Join(", ", unknown)}. Use the exact names that get_linux_servers returns.")
            : resolved.Select(r => r.Configured!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Limited(string value, string parameter)
        => Encoding.UTF8.GetByteCount(value) <= MaxValueBytes ? value
            : throw new McpException($"{parameter} is limited to {MaxValueBytes} bytes.");

    private static string UnixSeconds(long seconds)
        => Math.Clamp(seconds, 1, 99_999_999_999).ToString(CultureInfo.InvariantCulture);

    private static string PriorityNumber(string priority)
    {
        var name = priority.ToLowerInvariant() switch
        {
            "emergency" or "panic" => "emerg",
            "critical" => "crit",
            "error" => "err",
            "warn" => "warning",
            "information" or "informational" => "info",
            var other => other,
        };
        var index = Array.IndexOf(LinuxLogParser.Priorities, name);
        if (index < 0 && name is [>= '0' and <= '7'])
            index = name[0] - '0';
        return index >= 0 ? index.ToString(CultureInfo.InvariantCulture)
            : throw new McpException($"priority must be one of {string.Join(", ", LinuxLogParser.Priorities)}.");
    }
}
