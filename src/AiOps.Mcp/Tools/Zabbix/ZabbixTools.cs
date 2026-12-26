using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools.Zabbix;

/// <summary>
/// Reads what Zabbix already knows about its hosts. Every request names the fields it wants:
/// "extend" output would also return IPMI and SNMP credentials, item passwords, scripts and
/// macros, and none of those may reach a client.
/// </summary>
[McpServerToolType]
public static class ZabbixTools
{
    public const int DefaultMaxProblems = 100;
    /// <summary>Hard cap; requests above it are clamped, never honored.</summary>
    public const int MaxProblemsCeiling = 200;
    public const int DefaultMaxHosts = 100;
    public const int MaxHostsCeiling = 200;
    /// <summary>One year; long-forgotten problems stay listed until they recover.</summary>
    public const int MaxProblemHours = 8760;
    public const int MaxCommentLength = 1500;
    public const int MaxExpressionLength = 1000;
    public const int MaxValueLength = 300;
    public const int MaxDetailRows = 20;
    /// <summary>A host or group filter that matches more is a typo or belongs in a narrower question.</summary>
    public const int MaxFilterMatches = 200;
    /// <summary>
    /// Requests for one problem list. The first asks for max_problems; the others look past
    /// problems of disabled hosts and ask for as many as the Zabbix web page does by default.
    /// </summary>
    public const int MaxProblemPages = 5;
    private const int FurtherProblems = 1000;
    /// <summary>The longest host group or item name Zabbix stores.</summary>
    public const int MaxArgumentLength = 255;
    private const int MaxNamesPerHost = 10;
    private const int MaxUnsupportedRows = 10_000;
    /// <summary>Zabbix leaves them out without a word, so an account without the right looks like a host without templates.</summary>
    private const string HiddenTemplates =
        "A host listed without templates may still have some: Zabbix leaves out templates that the API account may not read. It needs Read on their groups, not only on the host groups.";

    private static readonly Version HostGroups = new(6, 2);
    private static readonly Version ActiveAvailability = new(6, 2);
    private static readonly Version CauseAndSymptom = new(6, 4);
    private static readonly Version ResolvedItemNames = new(7, 0);
    private static readonly Version RenamedAcknowledges = new(7, 0);

    private static readonly (int Bit, string Name)[] UpdateActions =
    [
        (1, "closed"), (2, "acknowledged"), (4, "commented"), (8, "severity changed"), (16, "unacknowledged"),
        (32, "suppressed"), (64, "unsuppressed"), (128, "ranked as cause"), (256, "ranked as symptom"),
        // Written by the server itself since 8.0, without a user.
        (512, "suppressed by maintenance"), (1024, "unsuppressed by maintenance"), (2048, "changed by event processing"),
    ];

    [McpServerTool(Name = "get_zabbix_problems", ReadOnly = true)]
    [Description("Lists the problems that are open in Zabbix right now, newest first: severity, host, current value, acknowledged, suppressed, tags. Start here for hosts monitored by Zabbix (often Linux servers, network devices and appliances). Problems in a maintenance window are left out unless include_suppressed is true, so check that before saying a host has no problems. Use get_zabbix_problem_detail with an event id for the cause.")]
    public static async Task<GetZabbixProblemsResult> GetZabbixProblems(
        ZabbixApi api,
        IOptions<ZabbixOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Host name, DNS name or IP address, or part of a name. An exact name or address selects only that host (optional)")] string? host = null,
        [Description("Host group name, or part of it. An exact name includes its subgroups (optional)")] string? host_group = null,
        [Description("Lowest severity to return: 0 = not classified (all), 1 = information, 2 = warning, 3 = average, 4 = high, 5 = disaster")] int min_severity = 0,
        [Description("Also return problems somebody has acknowledged (default true)")] bool include_acknowledged = true,
        [Description("Also return problems held back by maintenance or by an operator (default false)")] bool include_suppressed = false,
        [Description("Only problems that started within this many hours (optional, default any age)")] int? hours = null,
        [Description("Maximum problems to return (default 100, hard cap 200)")] int max_problems = DefaultMaxProblems,
        CancellationToken cancellationToken = default)
    {
        RequireConfigured(options);
        host = Argument(host, nameof(host));
        host_group = Argument(host_group, nameof(host_group));
        if (min_severity is < 0 or > 5)
            throw new McpException("min_severity must be between 0 (all) and 5 (disaster).");

        var maxProblems = Math.Clamp(max_problems, 1, MaxProblemsCeiling);
        long? since = hours is { } window
            ? DateTimeOffset.UtcNow.AddHours(-Math.Clamp(window, 1, MaxProblemHours)).ToUnixTimeSeconds()
            : null;
        var stopwatch = Stopwatch.StartNew();

        var result = await ReadAsync().ConfigureAwait(false);
        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_zabbix_problems").LogInformation(
            "get_zabbix_problems host={Host} group={Group} min_severity={MinSeverity} hours={Hours} status={Status} problems={Count} took {ElapsedMs} ms",
            host, host_group, min_severity, hours, result.Status, result.Problems.Count, stopwatch.ElapsedMilliseconds);
        return result;

        async Task<GetZabbixProblemsResult> ReadAsync()
        {
            var (hostIds, hostFailure) = await FindHostIdsAsync(api, host, cancellationToken).ConfigureAwait(false);
            if (hostFailure is not null)
                return Failed(hostFailure);
            var (groupIds, groupFailure) = await FindGroupIdsAsync(api, host_group, cancellationToken).ConfigureAwait(false);
            if (groupFailure is not null)
                return Failed(groupFailure);

            var found = new List<ZabbixProblemDto>();
            var hidden = 0;
            string? next = null;
            for (var page = 1; ; page++)
            {
                var limit = page == 1 ? maxProblems : FurtherProblems;
                var problems = await api.CallAsync(ZabbixMethod.ProblemGet, version => new()
                {
                    ["output"] = EventFields(version),
                    ["selectTags"] = new[] { "tag", "value" },
                    ["hostids"] = hostIds,
                    ["groupids"] = groupIds,
                    ["severities"] = min_severity > 0 ? Enumerable.Range(min_severity, 6 - min_severity).ToArray() : null,
                    ["acknowledged"] = include_acknowledged ? null : false,
                    ["suppressed"] = include_suppressed ? null : false,
                    ["time_from"] = since,
                    ["eventid_till"] = next,
                    ["sortfield"] = "eventid",
                    ["sortorder"] = "DESC",
                    ["limit"] = limit + 1,
                }, cancellationToken).ConfigureAwait(false);
                if (!problems.Ok)
                    return page == 1 ? Failed(problems) : Result(true, $"Older problems could not be read: {problems.Error}");

                var rows = problems.Rows.ToList();
                next = rows.Count > limit ? rows[limit].Text("eventid") : null;
                rows = rows.Take(limit).ToList();
                if (rows.Count == 0)
                    return Result(false);

                // problem.get names no host. One trigger.get resolves them all, and "monitored" makes
                // it skip triggers whose trigger, item or host is disabled: problem.get still returns
                // their problems, and reported as open they would send the reader after ghosts.
                var lookup = await api.CallAsync(ZabbixMethod.TriggerGet, _ => new()
                {
                    ["output"] = new[] { "triggerid" },
                    ["triggerids"] = rows.Select(r => r.Text("objectid")).Distinct().ToArray(),
                    ["selectHosts"] = new[] { "name", "maintenance_status" },
                    ["monitored"] = true,
                }, cancellationToken).ConfigureAwait(false);
                if (!lookup.Ok)
                {
                    found.AddRange(rows.Select(r => MapProblem(r, [])));
                    return Result(next is not null, $"The hosts of these problems could not be read: {lookup.Error}");
                }

                var triggers = lookup.Rows.ToDictionary(t => t.Text("triggerid") ?? "", t => t.Rows("hosts").ToList(), StringComparer.Ordinal);
                var active = rows.Where(r => triggers.ContainsKey(r.Text("objectid") ?? "")).ToList();
                hidden += rows.Count - active.Count;
                found.AddRange(active.Select(r => MapProblem(r, triggers[r.Text("objectid") ?? ""])));

                // The hidden ones must not use up the list: after a group of hosts is switched off
                // they are the newest, and an empty answer would read as "nothing is open".
                if (next is null || found.Count >= maxProblems)
                    return Result(next is not null);
                if (page == MaxProblemPages)
                    return Result(true, $"Stopped after {hidden} problems of disabled hosts or triggers; older open problems may be missing. Narrow the question with host, host_group or min_severity.");
            }

            GetZabbixProblemsResult Result(bool more, string? error = null) => new()
            {
                Status = error is null ? "ok" : "partial",
                Error = error,
                Truncated = more || found.Count > maxProblems,
                HiddenInactive = hidden,
                Problems = found.Take(maxProblems).ToList(),
            };
        }

        static GetZabbixProblemsResult Failed(ZabbixResponse response) => new() { Status = response.Status.ToWire(), Error = response.Error };
    }

    [McpServerTool(Name = "get_zabbix_problem_detail", ReadOnly = true)]
    [Description("Root-cause view of one Zabbix problem, open or already resolved: the trigger condition with its thresholds, what the author wrote about cause and remedy, the triggers it depends on and whether one of those is in problem state (then look there first), the items behind it with their last value or collection error, and what operators did about it. Call this after get_zabbix_problems with an event id.")]
    public static async Task<GetZabbixProblemDetailResult> GetZabbixProblemDetail(
        ZabbixApi api,
        IOptions<ZabbixOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Event id from get_zabbix_problems, digits only")] string event_id,
        CancellationToken cancellationToken = default)
    {
        RequireConfigured(options);
        var eventId = event_id?.Trim();
        if (!ulong.TryParse(eventId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new McpException("event_id must be the eventId returned by get_zabbix_problems, digits only.");

        var stopwatch = Stopwatch.StartNew();
        var result = await ReadAsync().ConfigureAwait(false);
        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_zabbix_problem_detail").LogInformation(
            "get_zabbix_problem_detail event={EventId} status={Status} took {ElapsedMs} ms",
            eventId, result.Status, stopwatch.ElapsedMilliseconds);
        return result;

        async Task<GetZabbixProblemDetailResult> ReadAsync()
        {
            // event.get rather than problem.get: the latter forgets a problem soon after it ends.
            var events = await api.CallAsync(ZabbixMethod.EventGet, version => new()
            {
                ["output"] = EventFields(version).Append("r_eventid").ToArray(),
                ["eventids"] = new[] { eventId },
                ["value"] = 1,
                ["selectHosts"] = new[] { "name", "maintenance_status" },
                ["selectTags"] = new[] { "tag", "value" },
                ["selectSuppressionData"] = new[] { "suppress_until" },
                [version >= RenamedAcknowledges ? "selectAcknowledges" : "select_acknowledges"] =
                    new[] { "clock", "username", "action", "message", "new_severity" },
            }, cancellationToken).ConfigureAwait(false);
            if (!events.Ok)
                return new() { Status = events.Status.ToWire(), Error = events.Error };
            var row = events.Rows.FirstOrDefault();
            var triggerId = row.Text("objectid");
            if (triggerId is null)
                return new() { Status = "notfound", Error = $"No problem with event id {eventId}: it was deleted from Zabbix, or the API account may not see its host." };

            // The event alone already answers part of the question, so a later failure makes the
            // result partial. Only the first one is kept, and nothing more is asked after it:
            // each further call could cost another full timeout.
            string? error = null;
            async Task<List<JsonElement>> NextAsync(ZabbixMethod method, Func<Version, Dictionary<string, object?>> parameters)
            {
                if (error is not null)
                    return [];
                var response = await api.CallAsync(method, parameters, cancellationToken).ConfigureAwait(false);
                error = response.Ok ? null : $"Incomplete: {response.Error}";
                return response.Rows.ToList();
            }

            var trigger = (await NextAsync(ZabbixMethod.TriggerGet, _ => new()
            {
                ["output"] = new[] { "expression", "recovery_expression", "comments", "error" },
                ["triggerids"] = new[] { triggerId },
                ["expandExpression"] = true,
                ["expandComment"] = true,
                ["selectDependencies"] = new[] { "triggerid" },
            }).ConfigureAwait(false)).FirstOrDefault();

            var items = await NextAsync(ZabbixMethod.ItemGet, version => new()
            {
                ["output"] = ItemFields(version),
                ["triggerids"] = new[] { triggerId },
                ["selectHosts"] = new[] { "name" },
                // Web scenario checks are items too, but are left out unless asked for.
                ["webitems"] = true,
                ["sortfield"] = "name",
                ["limit"] = MaxDetailRows + 1,
            }).ConfigureAwait(false);

            var upstreamIds = trigger.Rows("dependencies").Select(d => d.Text("triggerid")).ToList();
            var upstream = upstreamIds.Count == 0 ? [] : await NextAsync(ZabbixMethod.TriggerGet, _ => new()
            {
                ["output"] = new[] { "triggerid", "description", "priority", "value" },
                ["triggerids"] = upstreamIds.Take(MaxDetailRows).ToArray(),
                ["expandDescription"] = true,
                ["selectHosts"] = new[] { "name" },
                // A disabled trigger keeps the value it had, but Zabbix ignores it as a dependency.
                ["monitored"] = true,
            }).ConfigureAwait(false);

            var recoveryId = row.Id("r_eventid");
            var recovery = recoveryId is null ? [] : await NextAsync(ZabbixMethod.EventGet, _ => new()
            {
                ["output"] = new[] { "clock" },
                ["eventids"] = new[] { recoveryId },
            }).ConfigureAwait(false);

            var suppressions = row.Rows("suppression_data").Select(s => s.Time("suppress_until")).ToList();
            // Time 0 stands for "no end", which outlasts every end time.
            var indefinitely = suppressions.Contains(null);
            var updates = row.Rows("acknowledges").ToList();
            var hosts = row.Rows("hosts").ToList();
            var problem = MapProblem(row, hosts);
            return new GetZabbixProblemDetailResult
            {
                Status = error is null ? "ok" : "partial",
                Error = error,
                Truncated = items.Count > MaxDetailRows || upstreamIds.Count > MaxDetailRows || updates.Count > MaxDetailRows,
                Problem = new ZabbixProblemDetailDto
                {
                    EventId = problem.EventId,
                    Name = problem.Name,
                    Severity = problem.Severity,
                    Since = problem.Since,
                    Open = recoveryId is null,
                    ResolvedAt = recovery.FirstOrDefault().Time("clock"),
                    Hosts = problem.Hosts,
                    OperationalData = problem.OperationalData,
                    Acknowledged = problem.Acknowledged,
                    Suppressed = problem.Suppressed,
                    SuppressedUntil = indefinitely ? null : suppressions.Max(),
                    SuppressedIndefinitely = indefinitely,
                    InMaintenance = problem.InMaintenance,
                    Tags = problem.Tags,
                    CauseEventId = problem.CauseEventId,
                    TriggerId = triggerId,
                    Expression = trigger.TextWithKeys("expression", MaxExpressionLength),
                    RecoveryExpression = trigger.TextWithKeys("recovery_expression", MaxExpressionLength),
                    Description = trigger.Text("comments", MaxCommentLength),
                    TriggerError = trigger.TextWithKeys("error"),
                    DependsOn = upstream.Select(t => new ZabbixDependencyDto
                    {
                        TriggerId = t.Text("triggerid") ?? "",
                        Name = t.Text("description") ?? "",
                        Severity = t.Severity("priority"),
                        Hosts = t.Names("hosts"),
                        InProblem = t.Flag("value"),
                    }).ToList(),
                    Items = items.Take(MaxDetailRows).Select(MapItem).ToList(),
                    Updates = updates.Take(MaxDetailRows).Select(MapUpdate).ToList(),
                },
            };
        }
    }

    [McpServerTool(Name = "get_zabbix_hosts", ReadOnly = true)]
    [Description("Hosts known to Zabbix and whether Zabbix can reach them: availability and error of every polled address (agent, SNMP, IPMI, JMX), maintenance, groups, linked templates (those the API account may read) and the number of items that fail to collect. Use it to tell 'the host is healthy' from 'Zabbix gets no data', or with only_unavailable=true to list everything Zabbix cannot reach.")]
    public static async Task<GetZabbixHostsResult> GetZabbixHosts(
        ZabbixApi api,
        IOptions<ZabbixOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Part of the host name, DNS name or IP address (optional)")] string? name = null,
        [Description("Host group name, or part of it. An exact name includes its subgroups (optional)")] string? host_group = null,
        [Description("Return only monitored hosts with at least one unreachable address or agent (default false)")] bool only_unavailable = false,
        [Description("Maximum hosts to return (default 100, hard cap 200)")] int max_hosts = DefaultMaxHosts,
        CancellationToken cancellationToken = default)
    {
        RequireConfigured(options);
        name = Argument(name, nameof(name));
        host_group = Argument(host_group, nameof(host_group));
        var maxHosts = Math.Clamp(max_hosts, 1, MaxHostsCeiling);
        var stopwatch = Stopwatch.StartNew();

        var result = await ReadAsync().ConfigureAwait(false);
        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_zabbix_hosts").LogInformation(
            "get_zabbix_hosts name={Name} group={Group} only_unavailable={OnlyUnavailable} status={Status} hosts={Count} took {ElapsedMs} ms",
            name, host_group, only_unavailable, result.Status, result.Hosts.Count, stopwatch.ElapsedMilliseconds);
        return result;

        async Task<GetZabbixHostsResult> ReadAsync()
        {
            var (groupIds, groupFailure) = await FindGroupIdsAsync(api, host_group, cancellationToken).ConfigureAwait(false);
            if (groupFailure is not null)
                return new() { Status = groupFailure.Status.ToWire(), Error = groupFailure.Error };

            var hosts = await api.CallAsync(ZabbixMethod.HostGet, version => new()
            {
                ["output"] = (string[])["hostid", "host", "name", "status", "maintenance_status", "maintenance_type", "maintenance_from",
                    .. version >= ActiveAvailability ? ["active_available"] : Array.Empty<string>()],
                // Named fields keep the SNMP community and passphrases in "details" out of the answer.
                ["selectInterfaces"] = new[] { "type", "useip", "ip", "dns", "port", "available", "error", "errors_from" },
                [version >= HostGroups ? "selectHostGroups" : "selectGroups"] = new[] { "name" },
                ["selectParentTemplates"] = new[] { "name" },
                ["groupids"] = groupIds,
                ["search"] = string.IsNullOrWhiteSpace(name) ? null : AnyHostField(name),
                ["filter"] = !only_unavailable ? null
                    : version >= ActiveAvailability ? new Dictionary<string, int> { ["available"] = 2, ["active_available"] = 2 }
                    : new Dictionary<string, int> { ["available"] = 2 },
                // Makes the fields inside "search" alternatives, and those inside "filter" too; the two still both apply.
                ["searchByAny"] = true,
                // A disabled host keeps the availability it had when it was switched off.
                ["monitored_hosts"] = only_unavailable ? true : null,
                ["sortfield"] = "name",
                ["limit"] = maxHosts + 1,
            }, cancellationToken).ConfigureAwait(false);
            if (!hosts.Ok)
                return new() { Status = hosts.Status.ToWire(), Error = hosts.Error };

            var rows = hosts.Rows.ToList();
            var truncated = rows.Count > maxHosts;
            rows = rows.Take(maxHosts).ToList();

            // One call for all hosts. Beyond the row limit the counts would be too low, so none is given.
            Dictionary<string, int>? unsupported = null;
            string? error = null;
            if (rows.Count > 0)
            {
                var items = await api.CallAsync(ZabbixMethod.ItemGet, _ => new()
                {
                    ["output"] = new[] { "hostid" },
                    ["hostids"] = rows.Select(r => r.Text("hostid")).ToArray(),
                    ["filter"] = new Dictionary<string, int> { ["state"] = 1 },
                    ["monitored"] = true,
                    ["limit"] = MaxUnsupportedRows + 1,
                }, cancellationToken).ConfigureAwait(false);
                var failing = items.Rows.Select(i => i.Text("hostid") ?? "").ToList();
                if (!items.Ok)
                    error = $"Unsupported items could not be counted: {items.Error}";
                else if (failing.Count > MaxUnsupportedRows)
                    error = "Unsupported items were not counted: there are too many. Ask for fewer hosts.";
                else
                    unsupported = failing.CountBy(id => id, StringComparer.Ordinal).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);
            }

            var mapped = rows.Select(r => MapHost(r, unsupported)).ToList();
            return new GetZabbixHostsResult
            {
                Status = error is null ? "ok" : "partial",
                Error = error,
                Truncated = truncated,
                Notes = mapped.Any(h => h.Templates.Count == 0) ? [HiddenTemplates] : [],
                Hosts = mapped,
            };
        }
    }

    internal static void RequireConfigured(IOptions<ZabbixOptions> options)
    {
        if (!options.Value.Configured)
            throw new McpException("Zabbix tools are not configured: set Zabbix:Url to the Zabbix frontend address.");
    }

    /// <summary>
    /// Caller text, trimmed; null when there is none. It goes to the log and into error messages,
    /// where a line break could fake an entry. No name in Zabbix contains one.
    /// </summary>
    internal static string? Argument(string? text, string parameter)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.Length > MaxArgumentLength || text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new McpException($"{parameter} must be a single line of at most {MaxArgumentLength} characters.");
        return text;
    }

    /// <summary>
    /// Hosts a name stands for: those with exactly this name, then those with exactly this
    /// address, otherwise all that contain it. The exact lookup comes first so that "srv1" does
    /// not drag "srv10" in. A complete IP address is never searched for: 192.0.2.5 is contained in
    /// 192.0.2.50, and the caller could not see that the answer is about another machine.
    /// </summary>
    internal static async Task<(List<JsonElement> Hosts, ZabbixResponse? Failure)> FindHostsAsync(
        ZabbixApi api, string name, CancellationToken cancellationToken)
    {
        name = name.Trim();
        var completeAddress = IPAddress.TryParse(name, out var address) && Same(address.ToString(), name);
        foreach (var match in completeAddress ? new[] { "filter" } : ["filter", "search"])
        {
            var response = await api.CallAsync(ZabbixMethod.HostGet, _ => new()
            {
                ["output"] = new[] { "hostid", "host", "name" },
                [match] = AnyHostField(name),
                ["searchByAny"] = true,
                ["sortfield"] = "name",
                ["limit"] = MaxFilterMatches + 1,
            }, cancellationToken).ConfigureAwait(false);
            if (!response.Ok)
                return ([], response);

            var hosts = response.Rows.ToList();
            // Whether "filter" ignores case depends on the Zabbix database; the search always does.
            var same = hosts.Where(h => Same(h.Text("name"), name) || Same(h.Text("host"), name)).ToList();
            if (same.Count > 0)
                return (same, null);
            if (hosts.Count > 0)
                return (hosts, null);
        }

        throw new McpException(
            $"No Zabbix host matches '{name}' (or the API account may not see it). "
            // Part of an address would only find other machines.
            + (completeAddress ? "Try the host name, or list hosts with get_zabbix_hosts."
                : "Try a shorter part of the name, for example without the domain, or list hosts with get_zabbix_hosts."));
    }

    private static async Task<(string?[]? Ids, ZabbixResponse? Failure)> FindHostIdsAsync(ZabbixApi api, string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (null, null);
        var (hosts, failure) = await FindHostsAsync(api, name, cancellationToken).ConfigureAwait(false);
        if (hosts.Count > MaxFilterMatches)
            throw new McpException($"'{name}' matches more than {MaxFilterMatches} hosts; give more of the name or use host_group.");
        return (hosts.Select(h => h.Text("hostid")).ToArray(), failure);
    }

    private static async Task<(string?[]? Ids, ZabbixResponse? Failure)> FindGroupIdsAsync(ZabbixApi api, string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (null, null);
        name = name.Trim();
        var response = await api.CallAsync(ZabbixMethod.HostGroupGet, _ => new()
        {
            // Since 7.0 the id is left out unless it is asked for.
            ["output"] = new[] { "groupid", "name" },
            ["search"] = new Dictionary<string, string> { ["name"] = name },
            ["sortfield"] = "name",
            ["limit"] = MaxFilterMatches + 1,
        }, cancellationToken).ConfigureAwait(false);
        if (!response.Ok)
            return (null, response);

        var groups = response.Rows.ToList();
        if (groups.Count == 0)
            throw new McpException($"No Zabbix host group matches '{name}' (or the API account may not see it).");
        if (groups.Count > MaxFilterMatches)
            throw new McpException($"'{name}' matches more than {MaxFilterMatches} host groups; give more of the name.");
        // Zabbix nests groups by name only: "Linux" does not contain the hosts of "Linux/Web".
        if (groups.Any(g => Same(g.Text("name"), name)))
            groups = groups.Where(g => Same(g.Text("name"), name) || g.Text("name")!.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)).ToList();
        return (groups.Select(g => g.Text("groupid")).ToArray(), null);
    }

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> AnyHostField(string name)
        => new[] { "host", "name", "dns", "ip" }.ToDictionary(field => field, _ => name.Trim());

    private static string[] EventFields(Version version)
        => ["eventid", "objectid", "clock", "name", "severity", "acknowledged", "suppressed", "opdata",
            .. version >= CauseAndSymptom ? ["cause_eventid"] : Array.Empty<string>()];

    /// <summary>The key is the only field here that can carry a credential; see <see cref="ZabbixJson.DisplayKey"/>.</summary>
    internal static string[] ItemFields(Version version)
        => ["itemid", "name", "key_", "units", "value_type", "history", "trends", "state", "error", "lastvalue", "lastclock",
            .. ResolvedName(version)];

    /// <summary>From 7.0 on "name" keeps user macros unresolved and this field has them resolved. Empty for some items, e.g. web checks.</summary>
    internal static string[] ResolvedName(Version version) => version >= ResolvedItemNames ? ["name_resolved"] : [];

    internal static string ItemName(JsonElement item) => item.Text("name_resolved") ?? item.Text("name") ?? "";

    /// <summary>Null when Zabbix has no current value, which it reports as value "0" at time 0. Binary values are never text.</summary>
    internal static string? LastValue(JsonElement item)
        => item.Long("lastclock") == 0 || item.Text("value_type") == "5" ? null : item.Text("lastvalue", MaxValueLength);

    private static ZabbixProblemDto MapProblem(JsonElement row, List<JsonElement> hosts) => new()
    {
        EventId = row.Text("eventid") ?? "",
        Name = row.Text("name") ?? "",
        Severity = row.Severity("severity"),
        Since = row.Time("clock"),
        Hosts = hosts.Select(h => h.Text("name")).OfType<string>().ToList(),
        OperationalData = row.Text("opdata", MaxValueLength),
        Acknowledged = row.Flag("acknowledged"),
        Suppressed = row.Flag("suppressed"),
        InMaintenance = hosts.Any(h => h.Flag("maintenance_status")),
        Tags = row.Tags(),
        CauseEventId = row.Id("cause_eventid"),
    };

    private static ZabbixItemValueDto MapItem(JsonElement item) => new()
    {
        ItemId = item.Text("itemid") ?? "",
        Host = item.Names("hosts").FirstOrDefault(),
        Name = ItemName(item),
        Key = ZabbixJson.DisplayKey(item.Text("key_", int.MaxValue)),
        LastValue = LastValue(item),
        Units = item.Text("units"),
        LastValueAt = item.Time("lastclock"),
        Unsupported = item.Flag("state"),
        Error = item.TextWithKeys("error"),
    };

    private static ZabbixProblemUpdateDto MapUpdate(JsonElement update)
    {
        var action = update.Long("action");
        return new ZabbixProblemUpdateDto
        {
            At = update.Time("clock"),
            User = update.Text("username"),
            Actions = UpdateActions.Where(a => (action & a.Bit) != 0).Select(a => a.Name).ToList(),
            Message = update.Text("message"),
            NewSeverity = (action & 8) != 0 ? update.Severity("new_severity") : null,
        };
    }

    private static ZabbixHostDto MapHost(JsonElement row, Dictionary<string, int>? unsupported)
    {
        var inMaintenance = row.Flag("maintenance_status");
        return new ZabbixHostDto
        {
            Host = row.Text("host") ?? "",
            Name = row.Text("name") ?? "",
            Enabled = !row.Flag("status"),
            InMaintenance = inMaintenance,
            MaintenanceSince = inMaintenance ? row.Time("maintenance_from") : null,
            MaintenanceStopsCollection = inMaintenance && row.Flag("maintenance_type"),
            ActiveAgent = row.Text("active_available") is null ? null : row.Availability("active_available"),
            Interfaces = row.Rows("interfaces").Select(i => new ZabbixInterfaceDto
            {
                Type = i.Text("type") switch { "1" => "agent", "2" => "snmp", "3" => "ipmi", "4" => "jmx", _ => "other" },
                Address = $"{i.Text(i.Flag("useip") ? "ip" : "dns")}:{i.Text("port")}",
                Availability = i.Availability("available"),
                Error = i.Text("error"),
                UnavailableSince = i.Time("errors_from"),
            }).ToList(),
            Groups = row.Names("hostgroups").Concat(row.Names("groups")).Take(MaxNamesPerHost).ToList(),
            Templates = row.Names("parentTemplates").Take(MaxNamesPerHost).ToList(),
            UnsupportedItems = unsupported?.GetValueOrDefault(row.Text("hostid") ?? ""),
        };
    }
}
