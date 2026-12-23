using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Tools.Grafana;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.ApiTests.Grafana;

[CollectionDefinition(Name)]
public class GrafanaCollection : ICollectionFixture<GrafanaServer>
{
    public const string Name = "Grafana";
}

/// <summary>See <see cref="Preparations{TStep}"/>.</summary>
public enum Preparation
{
    LibraryPanel,
    Alerts,
    Prometheus,
}

/// <summary>
/// Grafana reads its data sources, dashboards and most alert rules from the files next to this
/// class. The rest needs the API: a folder the service account may not see, a library panel, a
/// silence and the accounts. Nothing is cleaned up: the server is thrown away with the machine it
/// runs on.
/// </summary>
public sealed class GrafanaServer : IAsyncLifetime
{
    public const string Overview = "apitest-overview";
    public const string Root = "apitest-root";
    public const string Concealed = "apitest-concealed";

    private const string UrlVariable = "AIOPS_GRAFANA_URL";
    private const string PasswordVariable = "AIOPS_GRAFANA_ADMIN_PASSWORD";
    private const string VersionVariable = "AIOPS_GRAFANA_EXPECTED_VERSION";
    private const string TokenVariable = "AIOPS_GRAFANA_TOKEN";
    private const string PowerlessTokenVariable = "AIOPS_GRAFANA_TOKEN_NONE";

    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);

    private readonly Preparations<Preparation> _preparations = new();
    private MonitoringClient? _client;
    private GrafanaAdmin? _admin;

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    internal IJsonApiClient Http => _client!.Api;

    internal GrafanaAdmin Admin => _admin!;

    internal IOptions<GrafanaOptions> Options { get; private set; } = null!;

    /// <summary>The same server with a service account that has no role.</summary>
    internal IOptions<GrafanaOptions> PowerlessOptions { get; private set; } = null!;

    /// <summary>First line of every test, with the steps it depends on.</summary>
    public void Require(params Preparation[] steps)
    {
        Skip.If(_client is null, $"{UrlVariable} is not set.");
        foreach (var step in steps)
            _preparations.Require(step);
    }

    public Task<GetGrafanaAlertsResult> AlertsAsync(string? state = null, string? name = null)
        => GrafanaAlertsTool.GetGrafanaAlerts(Http, Options, NullLoggerFactory.Instance, state, name);

    public Task<SearchGrafanaDashboardsResult> SearchAsync(string? query = null, string? tag = null, int max = 50)
        => GrafanaDashboardTools.SearchGrafanaDashboards(Http, Options, NullLoggerFactory.Instance, query, tag, max);

    public Task<GetGrafanaDashboardResult> DashboardAsync(string uid)
        => GrafanaDashboardTools.GetGrafanaDashboard(Http, Options, NullLoggerFactory.Instance, uid);

    public Task<GetGrafanaPanelDataResult> PanelAsync(int panel, object? variables = null, bool samples = false)
        => GrafanaDashboardTools.GetGrafanaPanelData(Http, Options, NullLoggerFactory.Instance, Overview, panel,
            variables: variables is null ? null : JsonSerializer.SerializeToElement(variables).EnumerateObject().ToDictionary(v => v.Name, v => v.Value),
            include_samples: samples);

    internal static IOptions<GrafanaOptions> OptionsFor(Uri root, string tokenVariable)
        => Microsoft.Extensions.Options.Options.Create(new GrafanaOptions
        {
            Url = root.AbsoluteUri,
            TokenFile = tokenVariable,
            AllowInsecureHttp = true,
            TimeoutSeconds = 60,
        });

    public async Task InitializeAsync()
    {
        if (ApiTestEnvironment.Read(UrlVariable, PasswordVariable, VersionVariable) is not [var url, var password, var version])
            return;

        var root = ApiTestEnvironment.Loopback(url);
        ToolResult.Hide(password);
        _admin = new GrafanaAdmin(root, password);

        var health = await Eventually.GetAsync(() => _admin.GetAsync("api/health"), h => Text(h, "database") == "ok", 2 * TwoMinutes, "Grafana is up");
        if (Text(health, "version")?.StartsWith(version + ".", StringComparison.Ordinal) != true)
            throw new InvalidOperationException($"This is Grafana {Text(health, "version")}, not {version}.");
        // Files are read after the API has started to answer.
        await Eventually.GetAsync(() => _admin.GetAsync($"api/dashboards/uid/{Overview}"), _ => true, TwoMinutes, "the dashboards are loaded");

        await ConcealAsync();
        await CreateAccountAsync("aiops-viewer", "Viewer", TokenVariable);
        await CreateAccountAsync("aiops-powerless", "None", PowerlessTokenVariable);
        await Task.WhenAll(
            _preparations.RunAsync(Preparation.LibraryPanel, CreateLibraryPanelAsync),
            _preparations.RunAsync(Preparation.Alerts, SilenceAndWaitForAlertsAsync),
            _preparations.RunAsync(Preparation.Prometheus, WaitForPrometheusAsync));

        Options = OptionsFor(root, TokenVariable);
        PowerlessOptions = OptionsFor(root, PowerlessTokenVariable);
        _client = new MonitoringClient();
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        _admin?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A folder without permissions, with a dashboard and an alert rule in it that is firing.</summary>
    private async Task ConcealAsync()
    {
        const string folder = "apitest-hidden";
        await _admin!.PostAsync("api/folders", new { uid = folder, title = "Concealed" });
        // A new folder grants its viewers to read. An empty list takes that back.
        await _admin.PostAsync($"api/folders/{folder}/permissions", new { items = Array.Empty<object>() });
        await _admin.PostAsync("api/dashboards/db", new
        {
            dashboard = new { uid = Concealed, title = "Concealed overview", schemaVersion = 39, panels = Array.Empty<object>() },
            folderUid = folder,
        });
        await _admin.PostAsync("api/v1/provisioning/alert-rules", new
        {
            uid = "apitest-concealed-rule",
            title = "Api concealed",
            orgID = 1,
            folderUID = folder,
            ruleGroup = "concealed",
            condition = "B",
            @for = "0s",
            noDataState = "NoData",
            execErrState = "Error",
            data = new object[]
            {
                new
                {
                    refId = "A",
                    datasourceUid = "testdata",
                    relativeTimeRange = new { from = 600, to = 0 },
                    model = new { refId = "A", scenarioId = "csv_metric_values", stringInput = "95,95" },
                },
                new
                {
                    refId = "B",
                    datasourceUid = "__expr__",
                    relativeTimeRange = new { from = 0, to = 0 },
                    model = new { refId = "B", type = "reduce", expression = "A", reducer = "last" },
                },
            },
        });
    }

    private async Task CreateAccountAsync(string name, string role, string variable)
    {
        var account = await _admin!.PostAsync("api/serviceaccounts", new { name, role });
        var token = await _admin.PostAsync($"api/serviceaccounts/{Text(account, "id")}/tokens", new { name, secondsToLive = 86400 });
        MonitoringClient.SetToken(variable, Text(token, "key")!);
    }

    /// <summary>The dashboard refers to it by uid; it cannot be provisioned from a file.</summary>
    private async Task CreateLibraryPanelAsync()
    {
        const string uid = "apitest-library";
        var folders = await _admin!.GetAsync("api/folders?limit=100");
        var folder = folders.EnumerateArray().Single(f => Text(f, "title") == "API tests");
        await _admin.PostAsync("api/library-elements", new
        {
            uid,
            kind = 1,
            name = "Shared numbers",
            folderUid = Text(folder, "uid"),
            model = new
            {
                title = "Shared numbers",
                type = "timeseries",
                datasource = new { type = "grafana-testdata-datasource", uid = "testdata" },
                targets = new[] { new { refId = "A", scenarioId = "csv_metric_values", stringInput = "4,5,6" } },
            },
        });
        await _admin.GetAsync($"api/library-elements/{uid}");
    }

    private async Task SilenceAndWaitForAlertsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await _admin!.PostAsync("api/alertmanager/grafana/api/v2/silences", new
        {
            matchers = new[] { new { name = "alertname", value = "Api silenced", isRegex = false, isEqual = true } },
            startsAt = now.ToString("O"),
            endsAt = now.AddHours(2).ToString("O"),
            createdBy = "admin",
            comment = "API test",
        });

        string[] expected =
        [
            "Api concealed: Alerting", "Api error ok: Normal (Error)", "Api error: Error", "Api firing: Alerting", "Api nodata fires: Alerting (NoData)",
            "Api nodata ok: Normal (NoData)", "Api nodata: NoData", "Api pending: Pending", "Api silenced: Alerting",
        ];
        await Eventually.GetAsync(
            async () =>
            {
                var rules = (await _admin.GetAsync("api/prometheus/grafana/api/v1/rules")).GetProperty("data").GetProperty("groups").EnumerateArray()
                    .SelectMany(g => g.GetProperty("rules").EnumerateArray());
                return rules.SelectMany(r => Rows(r, "alerts").Select(a => $"{Text(r, "name")}: {Text(a, "state")}")).Order(StringComparer.Ordinal).ToList();
            },
            states => expected.All(states.Contains), TwoMinutes, "every rule has its state: " + string.Join(", ", expected));

        // A rule tells the Alertmanager some time after its state has changed.
        await Eventually.GetAsync(
            async () =>
            {
                var alerts = await _admin.GetAsync("api/alertmanager/grafana/api/v2/alerts");
                return alerts.EnumerateArray().Select(a =>
                {
                    var labels = a.GetProperty("labels");
                    var silenced = Rows(a.GetProperty("status"), "silencedBy").Any() ? " (silenced)" : "";
                    return (Text(labels, "rulename") ?? Text(labels, "alertname")) + silenced;
                }).ToList();
            },
            names => new[] { "Api firing", "Api silenced (silenced)", "Api nodata", "Api nodata fires", "Api error" }.All(names.Contains),
            TwoMinutes, "the Alertmanager lists the alerts");
    }

    private async Task WaitForPrometheusAsync()
    {
        // Newer versions install this plugin after they have started.
        await Eventually.GetAsync(() => _admin!.GetAsync("api/plugins/prometheus/settings"), _ => true, 2 * TwoMinutes, "the Prometheus plugin is installed");
        // A range as in the panels: it ends at the last full step, so for up to 15 seconds it does not
        // have the first value yet, which an instant query already returns.
        await Eventually.GetAsync(
            () => _admin!.PostAsync("api/ds/query", new
            {
                from = "now-5m",
                to = "now",
                queries = new[] { new { refId = "A", datasource = new { uid = "prometheus" }, expr = "up", range = true, instant = false, intervalMs = 15000, maxDataPoints = 100 } },
            }),
            answer => answer.GetRawText().Contains("localhost:9090", StringComparison.Ordinal), TwoMinutes, "Prometheus has scraped itself");
    }

    private static IEnumerable<JsonElement> Rows(JsonElement row, string property)
        => row.TryGetProperty(property, out var rows) && rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray() : [];

    private static string? Text(JsonElement row, string property) => row.TryGetProperty(property, out var value) ? value.ToString() : null;
}
