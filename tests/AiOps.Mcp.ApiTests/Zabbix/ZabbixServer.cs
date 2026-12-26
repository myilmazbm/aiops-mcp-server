using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.ApiTests.Zabbix;

[CollectionDefinition(Name)]
public class ZabbixCollection : ICollectionFixture<ZabbixServer>
{
    public const string Name = "Zabbix";
}

/// <summary>See <see cref="Preparations{TStep}"/>.</summary>
public enum Preparation
{
    Problems,
    // From here to Maintenance: need the events of Problems.
    Updates,
    Suppression,
    Ranking,
    FailingItem,
    Maintenance,
    ActiveAgent,
    PassiveAgent,
    Trends,
}

/// <summary>
/// Fills an empty Zabbix server with hosts and problems, then gives the tools an account that is
/// restricted exactly as deploy/README.md section 11 says. Nothing is cleaned up: the server is
/// thrown away with the machine it runs on.
/// </summary>
public sealed class ZabbixServer : IAsyncLifetime
{
    public const string TokenVariable = "AIOPS_ZABBIX_TOKEN";
    private const string UrlVariable = "AIOPS_ZABBIX_URL";
    private const string TrapperVariable = "AIOPS_ZABBIX_TRAPPER";
    private const string VersionVariable = "AIOPS_ZABBIX_EXPECTED_VERSION";

    public const string HiddenHost = "apitest-concealed";
    public const string PassiveHost = "apitest-web1";
    public const string ActiveHost = "apitest-active";

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);
    private static readonly Version TemplateGroups = new(6, 2);
    private static readonly Version ActiveAvailability = new(6, 2);
    private static readonly Version OperatorSuppression = new(6, 2);
    private static readonly Version CauseAndSymptom = new(6, 4);

    /// <summary>One item with a trigger that fires while the value is not 0, unless Condition says otherwise.</summary>
    private sealed record Alarm(string Name, string Host, string Key, string Title, int Severity)
    {
        public string? Condition { get; init; }
        public string? Recovery { get; init; }
        public string? OperationalData { get; init; }
        public string? Comment { get; init; }
        public string? Tag { get; init; }
        public string[] DependsOn { get; init; } = [];
        public int ValueType { get; init; } = 3;
        public string ItemName { get; init; } = "Alarm";
    }

    private readonly List<Alarm> _alarms;
    private readonly ConcurrentDictionary<string, string> _events = new(StringComparer.Ordinal);
    private readonly Preparations<Preparation> _preparations = new();
    private readonly Dictionary<string, string> _hostIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _triggerIds = new(StringComparer.Ordinal);
    private MonitoringClient? _client;
    private ZabbixAdmin? _admin;
    private ZabbixTrapper? _trapper;

    public ZabbixServer()
    {
        Marker = "marker" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        _alarms =
        [
            new("up", "apitest-srv1", "api.up", "Upstream down", 5),
            new("concealed", HiddenHost, "api.alarm", "Concealed alarm", 2),
            new("dependent", "apitest-srv10", "api.dep", "Downstream down", 2) { DependsOn = ["up", "concealed"] },
            new("disk", "apitest-srv1", "api.disk", "Disk full on {HOST.NAME}", 4)
            {
                ItemName = "Disk used",
                ValueType = 0,
                Condition = "last(/apitest-srv1/api.disk)>90",
                Recovery = "last(/apitest-srv1/api.disk)<80",
                OperationalData = "Current: {ITEM.LASTVALUE1}",
                Comment = "Free space on {HOST.NAME}",
                Tag = "scope:capacity",
            },
            // The second parameter stands for a password somebody wrote into a key.
            new("login", "apitest-srv1", $"api.login[svc,{Marker}]", "Login fails", 3) { ItemName = "Login check" },
            new("done", "apitest-srv1", "api.done", "Batch job failed", 1),
            new("held", "apitest-srv1", "api.held", "Held without an end", 2),
            new("until", "apitest-srv1", "api.until", "Held for two hours", 2),
            new("cause", "apitest-srv1", "api.cause", "Switch down", 2),
            new("symptom", "apitest-srv1", "api.symptom", "Port down", 2),
            new("ip5", "apitest-ip5", "api.alarm", "Alarm on 5", 2),
            new("ip50", "apitest-ip50", "api.alarm", "Alarm on 50", 2),
            new("maintained", "apitest-maint", "api.alarm", "Alarm during maintenance", 2),
            new("off", "apitest-off", "api.alarm", "Alarm of a disabled host", 2),
            new("orphan", "apitest-srv1", "api.orphan", "Depends on a disabled host", 2) { DependsOn = ["off"] },
        ];
    }

    /// <summary>Part of an item key that must not appear in any result.</summary>
    public string Marker { get; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Start of the hour that was running when the values were sent.</summary>
    public DateTimeOffset ThisHour { get; private set; }

    public DateTimeOffset SuppressedUntil { get; private set; }

    public Version Version => _admin!.Version;

    internal IJsonApiClient Http => _client!.Api;

    internal ZabbixApi Api { get; private set; } = null!;

    internal IOptions<ZabbixOptions> Options { get; private set; } = null!;

    /// <summary>First line of every test, with the steps it depends on.</summary>
    public void Require(params Preparation[] steps)
    {
        Skip.If(_client is null, $"{UrlVariable} is not set.");
        foreach (var step in steps)
        {
            if (step is >= Preparation.Updates and <= Preparation.Maintenance)
                _preparations.Require(Preparation.Problems);
            _preparations.Require(step);
        }
    }

    public string EventId(string alarm)
        => _events.TryGetValue(alarm, out var id) ? id
            : throw new InvalidOperationException($"No event of '{alarm}': {_preparations.Failure(Preparation.Problems) ?? "not raised yet"}");

    public Task<GetZabbixProblemsResult> ProblemsAsync(
        string? host = null, string? group = null, int minSeverity = 0, bool acknowledged = true, bool suppressed = false, int? hours = null, int max = 100)
        => ZabbixTools.GetZabbixProblems(Api, Options, NullLoggerFactory.Instance, host, group, minSeverity, acknowledged, suppressed, hours, max);

    public Task<GetZabbixProblemDetailResult> DetailAsync(string eventId)
        => ZabbixTools.GetZabbixProblemDetail(Api, Options, NullLoggerFactory.Instance, eventId);

    /// <summary>What Zabbix has stored, which for a disabled trigger the tools do not show. "1" is a problem.</summary>
    public async Task<string?> StoredValueAsync(string alarm)
        => Text((await _admin!.CallAsync("trigger.get", new { output = new[] { "value" }, triggerids = _triggerIds[alarm] }))[0], "value");

    public Task<GetZabbixHostsResult> HostsAsync(string? name = null, string? group = null, bool onlyUnavailable = false)
        => ZabbixTools.GetZabbixHosts(Api, Options, NullLoggerFactory.Instance, name, group, onlyUnavailable);

    public Task<GetZabbixMetricsResult> MetricsAsync(string host, string? item = null, int hours = 24, bool samples = false)
        => ZabbixMetricsTool.GetZabbixMetrics(Api, Options, NullLoggerFactory.Instance, host, item, hours, include_samples: samples);

    internal static IOptions<ZabbixOptions> OptionsFor(Uri root, string tokenVariable)
        => Microsoft.Extensions.Options.Options.Create(new ZabbixOptions
        {
            Url = root.AbsoluteUri,
            TokenFile = tokenVariable,
            AllowInsecureHttp = true,
            TimeoutSeconds = 60,
        });

    public async Task InitializeAsync()
    {
        if (ApiTestEnvironment.Read(UrlVariable, TrapperVariable, VersionVariable) is not [var url, var trapper, var version])
            return;

        var root = ApiTestEnvironment.Loopback(url);
        var values = ApiTestEnvironment.Loopback("tcp://" + trapper);
        _trapper = new ZabbixTrapper(values.Host, values.Port);
        _admin = new ZabbixAdmin(root);

        // The server listens once it has created the database. The frontend can answer earlier, and
        // what is created while the initial data is still being loaded could collide with it.
        await Eventually.GetAsync(() => _trapper.SendAsync("apitest", "ready", (DateTimeOffset.UtcNow, "1")), _ => true, 8 * OneMinute, "the Zabbix server answers");
        await Eventually.GetAsync(async () => { await _admin.SignInAsync(); return _admin.FullVersion; }, _ => true, 2 * OneMinute, "the Zabbix frontend answers");
        if (!_admin.FullVersion.StartsWith(version + ".", StringComparison.Ordinal))
            throw new InvalidOperationException($"This is Zabbix {_admin.FullVersion}, not {version}.");

        var (hostGroups, templateGroups) = await CreateHostsAsync();
        await CreateItemsAsync();
        await CreateAccountAsync(hostGroups, templateGroups);

        // Created last: once its value is accepted, the server knows all the other items as well. It reads
        // the triggers after the items, so only the second one, which it finds with a later refresh, proves
        // that it knows them too. A value that arrives before its trigger never raises a problem.
        foreach (var key in new[] { "api.sentinel1", "api.sentinel2" })
        {
            await CreateItemAsync("apitest-srv1", key, key, 3);
            await _trapper.DeliverAsync("apitest-srv1", key, (DateTimeOffset.UtcNow, "1"));
        }

        Options = OptionsFor(root, TokenVariable);
        await Task.WhenAll(
            _preparations.RunAsync(Preparation.Problems, RaiseProblemsAsync),
            _preparations.RunAsync(Preparation.Trends, SendValuesAsync),
            _preparations.RunAsync(Preparation.PassiveAgent, () => WaitForInterfaceAsync(PassiveHost)),
            _preparations.RunAsync(Preparation.ActiveAgent, StopActiveAgentAsync));

        _client = new MonitoringClient();
        Api = new ZabbixApi(_client.Api, _client.Secrets, Options);
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        _admin?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Returns the groups the restricted account may read. Before 6.2 templates are in host groups as well.</summary>
    private async Task<(string[] Hosts, string[] Templates)> CreateHostsAsync()
    {
        var main = await _admin!.CreateAsync("hostgroup.create", "groupids", new { name = "ApiTest" });
        var web = await _admin.CreateAsync("hostgroup.create", "groupids", new { name = "ApiTest/Web" });
        var other = await _admin.CreateAsync("hostgroup.create", "groupids", new { name = "ApiTest-Other" });
        var concealed = await _admin.CreateAsync("hostgroup.create", "groupids", new { name = "Concealed" });
        var readableTemplates = main;
        var concealedTemplates = concealed;
        if (Version >= TemplateGroups)
        {
            readableTemplates = await _admin.CreateAsync("templategroup.create", "groupids", new { name = "ApiTest templates" });
            concealedTemplates = await _admin.CreateAsync("templategroup.create", "groupids", new { name = "Concealed templates" });
        }

        var template = await AddTemplateAsync("apitest-template", readableTemplates);
        var concealedTemplate = await AddTemplateAsync("apitest-concealed-template", concealedTemplates);

        await AddAsync("apitest-srv1", "API Test 1", main, new()
        {
            ["macros"] = new[] { new { macro = "{$APITEST.VOLUME}", value = "data" } },
            ["templates"] = new[] { new { templateid = template }, new { templateid = concealedTemplate } },
        });
        await AddAsync("apitest-srv10", "API Test 10", main, new() { ["templates"] = new[] { new { templateid = concealedTemplate } } });
        await AddAsync(PassiveHost, "API Test web", web, Agent("127.0.0.1"));
        await AddAsync("apitest-ip5", "API Test address 5", other, Agent("192.0.2.5"));
        await AddAsync("apitest-ip50", "API Test address 50", other, Agent("192.0.2.50"));
        await AddAsync("apitest-maint", "API Test maintenance", other);
        await AddAsync("apitest-off", "API Test off", other);
        if (Version >= ActiveAvailability)
            await AddAsync(ActiveHost, "API Test active", main);
        await AddAsync(HiddenHost, "API Test concealed", concealed);
        return ([main, web, other], [readableTemplates]);

        Task<string> AddTemplateAsync(string host, string group)
            => _admin!.CreateAsync("template.create", "templateids", new { host, groups = new[] { new { groupid = group } } });

        async Task AddAsync(string host, string name, string group, Dictionary<string, object>? more = null)
            => _hostIds[host] = await _admin!.CreateAsync("host.create", "hostids",
                new Dictionary<string, object>(more ?? []) { ["host"] = host, ["name"] = name, ["groups"] = new[] { new { groupid = group } } });

        static Dictionary<string, object> Agent(string address)
            => new() { ["interfaces"] = new[] { new { type = 1, main = 1, useip = 1, ip = address, dns = "", port = "10050" } } };
    }

    private async Task CreateItemsAsync()
    {
        await CreateItemAsync("apitest-srv1", "Load", "api.load", 0, new() { ["units"] = "%" });
        await CreateItemAsync("apitest-srv1", "Count", "api.count", 3);
        await CreateItemAsync("apitest-srv1", "Release", "api.text", 4);
        await CreateItemAsync("apitest-srv1", "Never", "api.never", 0);
        await CreateItemAsync("apitest-srv1", "Space", "vfs.fs.size[/data,pused]", 0);
        await CreateItemAsync("apitest-srv1", "Volume {$APITEST.VOLUME}", "api.volume", 0);

        var interfaces = await _admin!.CallAsync("hostinterface.get", new { output = new[] { "interfaceid" }, hostids = _hostIds[PassiveHost] });
        await CreateItemAsync(PassiveHost, "Agent ping", "agent.ping", 3,
            new() { ["type"] = 0, ["delay"] = "5s", ["interfaceid"] = interfaces[0].GetProperty("interfaceid").GetString()! });
        if (Version >= ActiveAvailability)
            await CreateItemAsync(ActiveHost, "Agent ping", "agent.ping", 3, new() { ["type"] = 7, ["delay"] = "1m" });

        foreach (var alarm in _alarms)
        {
            await CreateItemAsync(alarm.Host, alarm.ItemName == "Alarm" ? $"Alarm {alarm.Name}" : alarm.ItemName, alarm.Key, alarm.ValueType);
            var trigger = new Dictionary<string, object>
            {
                ["description"] = alarm.Title,
                ["expression"] = alarm.Condition ?? $"last(/{alarm.Host}/{alarm.Key})>0",
                ["priority"] = alarm.Severity,
                ["dependencies"] = alarm.DependsOn.Select(name => new { triggerid = _triggerIds[name] }).ToArray(),
            };
            if (alarm.Recovery is not null)
                (trigger["recovery_mode"], trigger["recovery_expression"]) = (1, alarm.Recovery);
            if (alarm.OperationalData is not null)
                trigger["opdata"] = alarm.OperationalData;
            if (alarm.Comment is not null)
                trigger["comments"] = alarm.Comment;
            if (alarm.Tag?.Split(':') is [var tag, var value])
                trigger["tags"] = new[] { new { tag, value } };
            _triggerIds[alarm.Name] = await _admin.CreateAsync("trigger.create", "triggerids", trigger);
        }
    }

    /// <summary>A trapper item unless "type" says otherwise. Text items take no trends, and trapper items no interval.</summary>
    private async Task CreateItemAsync(string host, string name, string key, int valueType, Dictionary<string, object>? more = null)
    {
        var item = new Dictionary<string, object>
        {
            ["hostid"] = _hostIds[host],
            ["name"] = name,
            ["key_"] = key,
            ["type"] = 2,
            ["value_type"] = valueType,
            ["history"] = "31d",
        };
        if (valueType is 0 or 3)
            item["trends"] = "365d";
        foreach (var (field, value) in more ?? [])
            item[field] = value;
        // Zabbix 8.0 lets only the server itself send values unless an item says otherwise, and the
        // tests are outside its container.
        if (item["type"] is 2)
            item["trapper_hosts"] = "0.0.0.0/0";
        await _admin!.CreateAsync("item.create", "itemids", item);
    }

    /// <summary>The role, group and token of deploy/README.md section 11, not a shortcut: what they allow is part of the test.</summary>
    private async Task CreateAccountAsync(string[] hostGroups, string[] templateGroups)
    {
        var role = await _admin!.CreateAsync("role.create", "roleids", new Dictionary<string, object>
        {
            ["name"] = "AIOps read-only",
            ["type"] = 1,
            ["rules"] = new Dictionary<string, object>
            {
                ["ui"] = new[] { new { name = "monitoring.dashboard", status = 1 } },
                ["ui.default_access"] = 0,
                ["actions.default_access"] = 0,
                ["modules.default_access"] = 0,
                ["api.access"] = 1,
                ["api.mode"] = 1,
                ["api"] = Enum.GetValues<ZabbixMethod>().Select(ZabbixApi.WireName).ToArray(),
            },
        });
        var rights = Version >= TemplateGroups
            ? new Dictionary<string, object> { ["hostgroup_rights"] = Read(hostGroups), ["templategroup_rights"] = Read(templateGroups) }
            : new() { ["rights"] = Read(hostGroups.Union(templateGroups)) };
        var group = await _admin.CreateAsync("usergroup.create", "usrgrpids", new Dictionary<string, object>(rights) { ["name"] = "AIOps read-only" });
        // Never used and never shown: the account signs in with its token. The end satisfies the password rules.
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "Aa1!";
        ToolResult.Hide(password);
        var user = await _admin.CreateAsync("user.create", "userids",
            new { username = "aiops-readonly", passwd = password, roleid = role, usrgrps = new[] { new { usrgrpid = group } } });
        var token = await _admin.CreateAsync("token.create", "tokenids",
            new { name = "aiops", userid = user, expires_at = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() });
        var generated = await _admin.CallAsync("token.generate", new[] { token });
        MonitoringClient.SetToken(TokenVariable, generated[0].GetProperty("token").GetString()!);

        static object Read(IEnumerable<string> groups) => groups.Select(id => new { id, permission = 2 }).ToArray();
    }

    private async Task RaiseProblemsAsync()
    {
        // A trigger does not fire while one it depends on is in problem state, so this one goes first,
        // and "orphan" goes before "off".
        await RaiseAsync("dependent");
        await RaiseAsync("up");
        foreach (var alarm in _alarms.Select(a => a.Name).Except(["dependent", "up", "off"]))
            await RaiseAsync(alarm);
        // The newest problem has to be the one of the disabled host.
        await RaiseAsync("off");
        await _admin!.CallAsync("host.update", new { hostid = _hostIds["apitest-off"], status = 1 });

        await SendAsync("done", "0");
        await EventAsync("done", "has recovered", e => Text(e, "r_eventid") is not (null or "0"));

        // One after the other: while a new database has no acknowledgement yet, requests at the same time
        // all create the row that counts them, and all but one fail with a database error. The maintenance
        // comes later because the server of Zabbix 8.0 writes such rows itself when it starts.
        await _preparations.RunAsync(Preparation.Updates, UpdateDiskAsync);
        await _preparations.RunAsync(Preparation.Suppression, SuppressAsync);
        await _preparations.RunAsync(Preparation.Ranking, RankAsync);
        await Task.WhenAll(
            _preparations.RunAsync(Preparation.FailingItem, BreakItemAsync),
            _preparations.RunAsync(Preparation.Maintenance, StartMaintenanceAsync));
    }

    private async Task RaiseAsync(string alarm)
    {
        await SendAsync(alarm, alarm == "disk" ? "95.3" : "1");
        _events[alarm] = Text(await EventAsync(alarm, "has fired", _ => true), "eventid")!;
    }

    private Task SendAsync(string alarm, string value)
    {
        var item = _alarms.Single(a => a.Name == alarm);
        return _trapper!.DeliverAsync(item.Host, item.Key, (DateTimeOffset.UtcNow, value));
    }

    private async Task<JsonElement> EventAsync(string alarm, string what, Func<JsonElement, bool> done)
    {
        var rows = await Eventually.GetAsync(
            () => _admin!.CallAsync("event.get", new Dictionary<string, object>
            {
                ["output"] = "extend",
                ["objectids"] = _triggerIds[alarm],
                ["source"] = 0,
                ["object"] = 0,
                ["value"] = 1,
            }),
            rows => rows.GetArrayLength() > 0 && done(rows[0]), OneMinute, $"'{alarm}' {what}");
        return rows[0];
    }

    private async Task UpdateDiskAsync()
    {
        // 2 acknowledge, 4 message, 8 severity
        await _admin!.CallAsync("event.acknowledge", new { eventids = EventId("disk"), action = 2 + 4 + 8, message = "looking into it", severity = 5 });
        await EventAsync("disk", "is acknowledged", e => Text(e, "acknowledged") == "1" && Text(e, "severity") == "5");
    }

    private async Task SuppressAsync()
    {
        if (Version < OperatorSuppression)
            return;
        SuppressedUntil = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds());
        await _admin!.CallAsync("event.acknowledge", new { eventids = EventId("held"), action = 32, suppress_until = 0 });
        await _admin.CallAsync("event.acknowledge", new { eventids = EventId("until"), action = 32, suppress_until = SuppressedUntil.ToUnixTimeSeconds() });
        await EventAsync("held", "is suppressed", e => Text(e, "suppressed") == "1");
        await EventAsync("until", "is suppressed", e => Text(e, "suppressed") == "1");
    }

    private async Task RankAsync()
    {
        if (Version < CauseAndSymptom)
            return;
        await _admin!.CallAsync("event.acknowledge", new { eventids = EventId("symptom"), action = 256, cause_eventid = EventId("cause") });
        await EventAsync("symptom", "is a symptom", e => Text(e, "cause_eventid") == EventId("cause"));
    }

    private async Task BreakItemAsync()
    {
        await SendAsync("login", "not-a-number");
        await Eventually.GetAsync(
            () => _admin!.CallAsync("item.get", new { output = new[] { "key_", "state", "error" }, hostids = _hostIds["apitest-srv1"], filter = new { state = 1 } }),
            rows => rows.GetArrayLength() == 1, OneMinute, "the login item is unsupported");
    }

    private async Task StartMaintenanceAsync()
    {
        var start = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
        await _admin!.CallAsync("maintenance.create", new
        {
            name = "API test",
            active_since = start,
            active_till = start + 7200,
            hosts = new[] { new { hostid = _hostIds["apitest-maint"] } },
            timeperiods = new[] { new { timeperiod_type = 0, start_date = start, period = 3600 } },
        });
        // The server looks at its maintenance windows once a minute.
        await Eventually.GetAsync(
            () => _admin.CallAsync("host.get", new { output = new[] { "host", "maintenance_status" }, hostids = _hostIds["apitest-maint"] }),
            rows => Text(rows[0], "maintenance_status") == "1", 3 * OneMinute, "the maintenance has started");
        await EventAsync("maintained", "is suppressed", e => Text(e, "suppressed") == "1");
    }

    /// <summary>One sign of life, then none: the server calls the agent unavailable after two intervals.</summary>
    private async Task StopActiveAgentAsync()
    {
        if (Version < ActiveAvailability)
            return;
        await _trapper!.HeartbeatAsync(ActiveHost, 5);
        await Eventually.GetAsync(
            () => _admin!.CallAsync("host.get", new { output = new[] { "host", "active_available" }, hostids = _hostIds[ActiveHost] }),
            rows => Text(rows[0], "active_available") == "2", 2 * OneMinute, "the active agent is unavailable");
    }

    private Task WaitForInterfaceAsync(string host)
        => Eventually.GetAsync(
            () => _admin!.CallAsync("hostinterface.get", new { output = new[] { "available", "error" }, hostids = _hostIds[host] }),
            rows => Text(rows[0], "available") == "2", 2 * OneMinute, $"the interface of {host} is unavailable");

    private async Task SendValuesAsync()
    {
        var now = DateTimeOffset.UtcNow;
        ThisHour = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 3600 * 3600);
        // Oldest first: an hourly row is written when a value of another hour arrives.
        await _trapper!.DeliverAsync("apitest-srv1", "api.load", Values("10", "20", "60", "40", "50", "5"));
        await _trapper.DeliverAsync("apitest-srv1", "api.count", Values("1", "2", "2", "4", "4", "7"));
        await _trapper.DeliverAsync("apitest-srv1", "api.text", (now, "release 4.2"));
        await _trapper.DeliverAsync("apitest-srv1", "vfs.fs.size[/data,pused]", (now, "12.5"));
        await _trapper.DeliverAsync("apitest-srv1", "api.volume", (now, "1"));

        foreach (var key in new[] { "api.load", "api.count" })
        {
            var item = await _admin!.CallAsync("item.get", new { output = new[] { "itemid" }, hostids = _hostIds["apitest-srv1"], filter = new { key_ = key } });
            await Eventually.GetAsync(
                () => _admin.CallAsync("trend.get", new { output = "extend", itemids = item[0].GetProperty("itemid").GetString() }),
                rows => rows.GetArrayLength() == 2, 2 * OneMinute, $"{key} has hourly rows");
        }

        (DateTimeOffset, string)[] Values(params string[] v) =>
        [
            (ThisHour.AddHours(-4).AddMinutes(1), v[0]), (ThisHour.AddHours(-4).AddMinutes(2), v[1]), (ThisHour.AddHours(-4).AddMinutes(3), v[2]),
            (ThisHour.AddHours(-3).AddMinutes(1), v[3]), (ThisHour.AddHours(-3).AddMinutes(2), v[4]), (now, v[5]),
        ];
    }

    private static string? Text(JsonElement row, string property)
        => row.TryGetProperty(property, out var value) ? Convert.ToString(value.ToString(), CultureInfo.InvariantCulture) : null;
}
