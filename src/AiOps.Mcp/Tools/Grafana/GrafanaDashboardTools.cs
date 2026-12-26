using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools.Grafana;

[McpServerToolType]
public static class GrafanaDashboardTools
{
    public const int DefaultMaxResults = 50;
    /// <summary>Hard cap; requests above it are clamped, never honored.</summary>
    public const int MaxResultsCeiling = 200;
    public const int MaxPanels = 150;
    public const int MaxQueriesPerPanel = 5;
    public const int MaxVariables = 50;
    public const int MaxOptionsPerVariable = 30;
    public const int MaxOptionLength = 200;

    public const int DefaultMaxSeries = 50;
    public const int MaxSeriesCeiling = 200;
    /// <summary>With raw samples each series carries up to 100 points; same reasoning as in get_counters.</summary>
    public const int MaxSeriesCeilingWithSamples = 25;
    /// <summary>30 days. A longer range makes the data source read raw data for months.</summary>
    public const int MaxHours = 720;
    public const int MaxDataPoints = 300;
    /// <summary>Queries of one panel that are run; each is a separate load on a data source.</summary>
    public const int MaxQueries = 10;
    private const int RetryConcurrency = 4;

    [McpServerTool(Name = "search_grafana_dashboards", ReadOnly = true)]
    [Description("Finds Grafana dashboards by title and/or tag. Returns uid, title, folder, tags and URL. Pass the uid to get_grafana_dashboard to see its panels.")]
    public static async Task<SearchGrafanaDashboardsResult> SearchGrafanaDashboards(
        IJsonApiClient client,
        IOptions<GrafanaOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Words from the dashboard title, e.g. 'sql server' (optional)")] string? query = null,
        [Description("Exact dashboard tag, e.g. 'production' (optional)")] string? tag = null,
        [Description("Maximum dashboards to return (default 50, hard cap 200)")] int max_results = DefaultMaxResults,
        CancellationToken cancellationToken = default)
    {
        var grafana = GrafanaApi.RequireConfigured(options);
        var maxResults = Math.Clamp(max_results, 1, MaxResultsCeiling);
        var path = string.Create(CultureInfo.InvariantCulture, $"api/search?type=dash-db&limit={maxResults + 1}");
        if (!string.IsNullOrWhiteSpace(query))
            path += $"&query={Uri.EscapeDataString(query.Trim())}";
        if (!string.IsNullOrWhiteSpace(tag))
            path += $"&tag={Uri.EscapeDataString(tag.Trim())}";

        var stopwatch = Stopwatch.StartNew();
        var reply = await GrafanaApi.GetAsync(client, grafana, path, cancellationToken).ConfigureAwait(false);
        var hits = reply.Status != ServerCallStatus.Ok || reply.Json.ValueKind != JsonValueKind.Array ? [] : reply.Json.EnumerateArray()
            .Where(h => h.Str("uid") is not null)
            .Select(h => new GrafanaDashboardHitDto
            {
                Uid = h.Str("uid")!,
                Title = h.Str("title") ?? "",
                Folder = h.Str("folderTitle"),
                Tags = h.Items("tags").Select(t => t.Text()).OfType<string>().Take(20).ToList(),
                // Already contains the sub-path when Grafana is served below one.
                Url = h.Str("url") is { } url && Uri.TryCreate(grafana.Url, UriKind.Absolute, out var root)
                    ? root.GetLeftPart(UriPartial.Authority) + url
                    : null,
            })
            .ToList();

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.search_grafana_dashboards").LogInformation(
            "search_grafana_dashboards query={Query} tag={Tag} status={Status} dashboards={Count} took {ElapsedMs} ms",
            GrafanaApi.ForLog(query), GrafanaApi.ForLog(tag), reply.Status, hits.Count, stopwatch.ElapsedMilliseconds);

        return new SearchGrafanaDashboardsResult
        {
            Status = reply.Status.ToWire(),
            Error = reply.Status == ServerCallStatus.Ok ? null : GrafanaApi.Describe(reply),
            Truncated = hits.Count > maxResults,
            Dashboards = hits.Take(maxResults).ToList(),
        };
    }

    [McpServerTool(Name = "get_grafana_dashboard", ReadOnly = true)]
    [Description("Describes one Grafana dashboard: its variables (saved values and options) and its panels with id, title, type, data source type and stored query text. Use it to find the panel_id and the variable names for get_grafana_panel_data. Returns no measurements.")]
    public static async Task<GetGrafanaDashboardResult> GetGrafanaDashboard(
        IJsonApiClient client,
        IOptions<GrafanaOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Dashboard uid from search_grafana_dashboards")] string uid,
        CancellationToken cancellationToken = default)
    {
        var grafana = GrafanaApi.RequireConfigured(options);
        if (string.IsNullOrWhiteSpace(uid))
            throw new McpException("uid is required.");
        uid = uid.Trim();

        var stopwatch = Stopwatch.StartNew();
        var (dashboard, status, error) = await GrafanaDashboard.LoadAsync(client, grafana, uid, cancellationToken).ConfigureAwait(false);
        GetGrafanaDashboardResult result;
        if (dashboard is null)
        {
            result = new GetGrafanaDashboardResult { Status = status.ToWire(), Error = error, Uid = uid };
        }
        else
        {
            // Only names old-style references and lists the choices of datasource variables; without it the rest is still useful.
            var (sources, _) = await GrafanaDataSources.LoadAsync(client, grafana, cancellationToken).ConfigureAwait(false);
            var panels = await GrafanaDashboard.ResolveLibraryPanelsAsync(
                client, grafana, dashboard.Panels.Take(MaxPanels).ToList(), cancellationToken).ConfigureAwait(false);
            var variables = dashboard.Variables.Take(MaxVariables).Select(v => MapVariable(v, sources)).ToList();
            result = new GetGrafanaDashboardResult
            {
                Status = panels.Any(p => p.Error is not null) ? "partial" : "ok",
                Uid = uid,
                Title = dashboard.Title,
                Folder = dashboard.Folder,
                Truncated = dashboard.Panels.Count > MaxPanels || dashboard.Variables.Count > MaxVariables
                    || variables.Exists(v => v.OptionsTotal > MaxOptionsPerVariable)
                    || panels.Any(p => GrafanaPanelQuery.Targets(p.Json).Count > MaxQueriesPerPanel),
                Variables = variables,
                Panels = panels.Select(p => MapPanel(p, sources)).ToList(),
            };
        }

        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_grafana_dashboard").LogInformation(
            "get_grafana_dashboard uid={Uid} status={Status} panels={Count} took {ElapsedMs} ms",
            uid, result.Status, result.Panels.Count, stopwatch.ElapsedMilliseconds);
        return result;
    }

    private static GrafanaVariableDto MapVariable(GrafanaVariable variable, GrafanaDataSources sources)
    {
        var options = variable is { Type: "datasource", Options.Count: 0 } ? sources.OptionsFor(variable) : variable.Options;
        return new GrafanaVariableDto
        {
            Name = variable.Name,
            Type = variable.Type,
            Label = variable.Label,
            Current = variable.Current.Take(MaxOptionsPerVariable)
                .Select(c => TextUtil.Truncate(c.Value == GrafanaVariable.AllValueToken ? "All" : c.Value, MaxOptionLength)).ToList(),
            Options = options.Take(MaxOptionsPerVariable).Select(o => TextUtil.Truncate(o.Value, MaxOptionLength)).ToList(),
            OptionsTotal = options.Count,
            Multi = variable.Multi,
            IncludeAll = variable.IncludeAll,
        };
    }

    private static GrafanaPanelDto MapPanel(GrafanaPanel panel, GrafanaDataSources sources)
    {
        var targets = GrafanaPanelQuery.Targets(panel.Json);
        // A text or list panel has no data source; without this it would seem to use the default one.
        var panelType = targets.Count > 0 ? TypeOf(panel.Json.Prop("datasource"), sources) : null;
        var queries = targets.Take(MaxQueriesPerPanel).Select(target =>
        {
            var type = TypeOf(GrafanaPanelQuery.EffectiveReference(panel.Json, target.Json), sources);
            return new GrafanaPanelQueryDto
            {
                RefId = target.RefId,
                DatasourceType = type == panelType ? null : type,
                Text = GrafanaPanelQuery.TextOf(target.Json),
                Hidden = target.Json.Flag("hide"),
            };
        }).ToList();
        return new GrafanaPanelDto
        {
            Id = panel.Id,
            Title = panel.Title,
            Type = panel.Type,
            Row = panel.Row,
            DatasourceType = panelType,
            LibraryPanel = panel.LibraryName,
            Queries = queries,
            Error = panel.Error,
        };
    }

    private static string? TypeOf(JsonElement? reference, GrafanaDataSources sources)
    {
        if (GrafanaDataSources.IsExpression(reference))
            return "expression";
        var name = GrafanaDataSources.Reference(reference);
        if (name == GrafanaDataSources.Mixed)
            return "mixed";
        return sources.Find(name)?.Type ?? reference?.Str("type") ?? name;
    }

    [McpServerTool(Name = "get_grafana_panel_data", ReadOnly = true)]
    [Description("Runs the queries stored in one Grafana panel and returns min/avg/max/last per series, or a small table for logs and SQL tables. Query text cannot be supplied. Dashboard variables keep their saved value unless overridden in variables, e.g. {\"instance\":\"srv01:9182\"} or {\"instance\":[\"srv01:9182\",\"srv02:9182\"]}; \"All\" works when the variable offers it. Prometheus and Loki panels accept new plain values, except as a time range like [5m]; every other data source accepts only values saved in the dashboard. Check notes and the status of each query before using the numbers; a count per time bucket covers step_seconds. Get panel_id and variable names from get_grafana_dashboard.")]
    public static async Task<GetGrafanaPanelDataResult> GetGrafanaPanelData(
        IJsonApiClient client,
        IOptions<GrafanaOptions> options,
        ILoggerFactory loggerFactory,
        [Description("Dashboard uid from search_grafana_dashboards or get_grafana_alerts")] string dashboard_uid,
        [Description("Panel id from get_grafana_dashboard or get_grafana_alerts")] int panel_id,
        [Description("How many hours back to look (default 1, max 720); ignored when start is given")] int hours = 1,
        [Description("Start of the time window, ISO-8601 with offset, e.g. 2026-01-31T08:00:00Z (optional)")] DateTimeOffset? start = null,
        [Description("End of the time window, ISO-8601 with offset (optional, default now); at most 30 days after start")] DateTimeOffset? end = null,
        [Description("Dashboard variable values by name, without '$' (optional)")] Dictionary<string, JsonElement>? variables = null,
        [Description("Maximum series to return (default 50, hard cap 200; 25 with include_samples)")] int max_series = DefaultMaxSeries,
        [Description("Return up to 100 raw samples per series in addition to the statistics")] bool include_samples = false,
        CancellationToken cancellationToken = default)
    {
        var grafana = GrafanaApi.RequireConfigured(options);
        if (string.IsNullOrWhiteSpace(dashboard_uid))
            throw new McpException("dashboard_uid is required.");
        var uid = dashboard_uid.Trim();
        var maxSeries = Math.Clamp(max_series, 1, include_samples ? MaxSeriesCeilingWithSamples : MaxSeriesCeiling);

        var to = (end ?? DateTimeOffset.UtcNow).ToUniversalTime();
        if (to < DateTimeOffset.UnixEpoch.AddHours(MaxHours)) // also keeps the subtraction below in range
            throw new McpException("end is not a plausible time.");
        var from = start?.ToUniversalTime() ?? to.AddHours(-Math.Clamp(hours, 1, MaxHours));
        if (from >= to)
            throw new McpException("end must be after start.");
        var notes = new List<string>();
        if (to - from > TimeSpan.FromHours(MaxHours))
        {
            from = to.AddHours(-MaxHours);
            notes.Add($"The window was shortened to the last {MaxHours / 24} days before end.");
        }

        var stopwatch = Stopwatch.StartNew();
        var result = await QueryPanelAsync(client, grafana, uid, panel_id, from, to, variables, maxSeries, include_samples, notes, cancellationToken)
            .ConfigureAwait(false);

        // Names only: values can carry whatever the caller typed.
        loggerFactory.CreateLogger("AiOps.Mcp.Tools.get_grafana_panel_data").LogInformation(
            "get_grafana_panel_data dashboard={Uid} panel={PanelId} from={From:o} to={To:o} variables={Variables} status={Status} queries={Queries} series={Series} tables={Tables} took {ElapsedMs} ms",
            uid, panel_id, from, to, variables is null ? "" : GrafanaApi.ForLog(string.Join(",", variables.Keys)), result.Status,
            result.Queries.Count, result.Series.Count, result.Tables.Count, stopwatch.ElapsedMilliseconds);
        return result;
    }

    private static async Task<GetGrafanaPanelDataResult> QueryPanelAsync(
        IJsonApiClient client, GrafanaOptions grafana, string uid, int panelId, DateTimeOffset from, DateTimeOffset to,
        Dictionary<string, JsonElement>? variables, int maxSeries, bool includeSamples, List<string> notes, CancellationToken cancellationToken)
    {
        var result = new GetGrafanaPanelDataResult { Status = "error", WindowStart = from, WindowEnd = to, Notes = notes };
        var (dashboard, status, error) = await GrafanaDashboard.LoadAsync(client, grafana, uid, cancellationToken).ConfigureAwait(false);
        if (dashboard is null)
            return result with { Status = status.ToWire(), Error = error };

        result = result with { DashboardTitle = dashboard.Title };
        if (dashboard.Panels.FirstOrDefault(p => p.Id == panelId) is not { } panel)
            return result with { Error = $"The dashboard has no panel {panelId}. Its panels: {string.Join(", ", dashboard.Panels.Take(30).Select(p => $"{p.Id} ({p.Title})"))}." };

        panel = (await GrafanaDashboard.ResolveLibraryPanelsAsync(client, grafana, [panel], cancellationToken).ConfigureAwait(false))[0];
        result = result with
        {
            PanelTitle = panel.Title,
            PanelType = panel.Type,
            Unit = panel.Json.Prop("fieldConfig")?.Prop("defaults")?.Str("unit"),
            Error = panel.Error,
        };
        if (panel.Error is not null)
            return result;
        if (GrafanaPanelQuery.Targets(panel.Json).Count == 0)
            return result with { Error = $"A '{panel.Type}' panel without queries has no data." };

        var (sources, sourcesError) = await GrafanaDataSources.LoadAsync(client, grafana, cancellationToken).ConfigureAwait(false);
        if (sourcesError is not null)
            notes.Add($"Data source types could not be verified, so only values saved in the dashboard are accepted: {sourcesError}");

        // Building throws on a value that is not allowed, so it comes before anything is sent.
        var maxDataPoints = panel.Json.Prop("maxDataPoints") is { ValueKind: JsonValueKind.Number } own && own.TryGetInt32(out var points)
            ? Math.Clamp(points, 1, MaxDataPoints)
            : MaxDataPoints;
        if (includeSamples)
            maxDataPoints = Math.Min(maxDataPoints, GrafanaFrames.MaxSamplesPerSeries);
        var interpolator = new GrafanaInterpolator(dashboard.Variables, sources, variables, from, to);
        var queries = GrafanaPanelQuery.Build(panel.Json, sources, interpolator, to - from, maxDataPoints, notes);
        notes.AddRange(interpolator.Notes.Distinct(StringComparer.Ordinal));
        AddPanelNotes(panel.Json, dashboard, interpolator, variables, notes);

        // An expression without its input is an error to Grafana, and one error fails the whole request.
        var sendable = queries.Where(q => q.Skipped is null).ToList();
        var unsent = GrafanaPanelQuery.WithDependents(queries.Except(sendable.Take(MaxQueries)).Select(q => q.RefId), queries);
        var replies = await SendAsync(client, grafana, sendable.Where(q => !unsent.ContainsKey(q.RefId)).ToList(), from, to, cancellationToken).ConfigureAwait(false);

        var frames = new GrafanaFrames(maxSeries, includeSamples);
        var outcomes = queries.Where(q => !q.Hidden).Select(q => q.Skipped is not null
            ? Outcome(q, "skipped", q.Skipped)
            : replies.TryGetValue(q.RefId, out var reply)
                ? Read(q, reply, frames, rowsMatter: panel.Type is "table" or "table-old", notes)
                : Outcome(q, "skipped", unsent[q.RefId] == q.RefId
                    ? $"Not sent: at most {MaxQueries} queries are run per call."
                    : $"Not sent: it needs the result of query {unsent[q.RefId]}, which was not sent.")).ToList();

        var good = outcomes.Count(o => o.Status is "ok" or "nodata");
        return result with
        {
            Status = good == outcomes.Count && good > 0 ? "ok"
                : good > 0 ? "partial"
                : outcomes.Exists(o => o.Status == "unreachable") ? "unreachable" : "error",
            Error = outcomes.Count == 0
                ? "All queries of the panel are hidden."
                : outcomes.Find(o => o.Error is not null) is { } failed ? $"Query {failed.RefId}: {failed.Error}" : null,
            StepSeconds = replies.Count > 0 ? StepSeconds(queries, outcomes, frames, interpolator.StepMs / 1000.0, notes) : null,
            Variables = interpolator.Used,
            Queries = outcomes,
            Series = frames.Series,
            SeriesTotal = frames.SeriesTotal,
            Tables = frames.Tables,
            Truncated = frames.Truncated || sendable.Count > MaxQueries,
        };
    }

    /// <summary>
    /// Seconds one point covers. The source knows best: a query can have a minimum step of its own,
    /// which the source applies to $__interval too. Null when the queries differ. An expression has
    /// the step of its inputs, and where there is no data there is nothing to misread.
    /// </summary>
    private static double? StepSeconds(
        List<GrafanaPanelQuery> queries, List<GrafanaQueryOutcomeDto> outcomes, GrafanaFrames frames, double requested, List<string> notes)
    {
        var steps = queries.Where(q => !q.IsExpression && outcomes.Exists(o => o.RefId == q.RefId && o.Status == "ok"))
            .Select(q => (q.RefId, Seconds: frames.StepMs.GetValueOrDefault(q.RefId, q.StepMs) / 1000.0)).ToList();
        if (steps.DistinctBy(s => s.Seconds).Count() <= 1)
            return steps.Count > 0 ? steps[0].Seconds : requested;

        notes.Add("One point does not cover the same time in every query: " +
            $"{string.Join(", ", steps.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.RefId} {s.Seconds} s")))}.");
        return null;
    }

    private static void AddPanelNotes(
        JsonElement panel, GrafanaDashboard dashboard, GrafanaInterpolator interpolator, Dictionary<string, JsonElement>? variables, List<string> notes)
    {
        var transformations = panel.Items("transformations").Where(t => !t.Flag("disabled")).Select(t => t.Str("id")).OfType<string>().ToList();
        if (transformations.Count > 0)
            notes.Add($"The panel post-processes these results in the browser ({string.Join(", ", transformations.Distinct().Take(10))}); that was not applied.");
        if (panel.Str("timeFrom") is not null || panel.Str("timeShift") is not null)
            notes.Add($"The panel has its own time range (timeFrom={panel.Str("timeFrom")}, timeShift={panel.Str("timeShift")}); the requested window was used instead.");
        // Only one data source is queried; the interpolator says which.
        if (panel.Str("repeat") is { Length: > 0 } repeat && !dashboard.Variables.Any(v => v.Name == repeat && v.Type == "datasource"))
            notes.Add($"Grafana draws this panel once per value of '{repeat}'; here all selected values are queried together.");
        if (dashboard.Variables.Where(v => v.Type == "adhoc" && v.HasFilters).Select(v => v.Name).ToList() is { Count: > 0 } filters)
            notes.Add($"Saved ad hoc filters were not applied: {string.Join(", ", filters)}.");
        if (variables?.Keys.Where(k => !interpolator.Used.ContainsKey(k)).ToList() is { Count: > 0 } unused)
            notes.Add($"The queries of this panel do not use: {string.Join(", ", unused)}.");
    }

    /// <summary>Runs the queries and returns the reply that holds the result of each.</summary>
    private static async Task<Dictionary<string, JsonApiResult>> SendAsync(
        IJsonApiClient client, GrafanaOptions grafana, List<GrafanaPanelQuery> queries, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (queries.Count == 0)
            return [];

        var reply = await PostAsync(queries).ConfigureAwait(false);
        var replies = queries.ToDictionary(q => q.RefId, _ => reply, StringComparer.Ordinal);

        // One failing query turns the whole answer into HTTP 400 (403/404/500 when its data source
        // cannot be used) and hides the results of the others, so they are repeated one by one.
        // Gateway errors and throttling are not repeated: they mean the source is already overloaded.
        if (queries.Count == 1 || reply.HttpStatus is not (HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.InternalServerError))
            return replies;

        var plain = queries.Where(q => !q.IsExpression).Select(q => q.RefId).ToList();
        var retried = await FanOut.RunAsync(plain, RetryConcurrency, id => PostAsync(queries.Where(q => q.RefId == id)), cancellationToken).ConfigureAwait(false);
        foreach (var (id, answer) in plain.Zip(retried))
            replies[id] = answer;

        // An expression runs only together with its inputs. Those that read a failed query share its
        // error; the others are asked for once more without it. When no input failed, an expression is
        // at fault and the same request would fail again.
        var failed = GrafanaPanelQuery.WithDependents(plain.Where(id => replies[id].Status != ServerCallStatus.Ok), queries);
        foreach (var (id, cause) in failed)
            replies[id] = replies[cause];
        var rest = queries.Where(q => !failed.ContainsKey(q.RefId)).ToList();
        if (failed.Count > 0 && rest.Exists(q => q.IsExpression))
        {
            var answer = await PostAsync(rest).ConfigureAwait(false);
            foreach (var query in rest.Where(q => q.IsExpression))
                replies[query.RefId] = answer;
        }

        return replies;

        Task<JsonApiResult> PostAsync(IEnumerable<GrafanaPanelQuery> batch) => client.SendAsync(grafana, HttpMethod.Post, "api/ds/query", new
        {
            from = from.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            to = to.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            queries = batch.Select(q => q.Body).ToList(),
        }, authenticate: true, cancellationToken);
    }

    private static GrafanaQueryOutcomeDto Read(GrafanaPanelQuery query, JsonApiResult reply, GrafanaFrames frames, bool rowsMatter, List<string> notes)
    {
        if (reply.Status != ServerCallStatus.Ok)
        {
            var reason = GrafanaApi.Describe(reply);
            return Outcome(query, reply.Status.ToWire(), query.IsExpression ? $"An expression of the panel or one of its inputs failed: {reason}" : reason);
        }

        // A data source with nothing to say may leave its entry out of a successful answer.
        // Grafana itself shows "No data" then, so calling it a failure would be a false alarm.
        if (reply.Json.Prop("results")?.Prop(query.RefId) is not { } result)
        {
            if (notes.Count < 20)
                notes.Add($"Query {query.RefId}: Grafana answered without a result for this query and shows it as 'No data'.");
            return Outcome(query, "nodata", null);
        }

        var rows = false;
        rowsMatter &= query.Body?["format"]?.ToString() != "time_series";
        foreach (var frame in result.Items("frames"))
        {
            rows |= frames.Add(query.RefId, frame, rowsMatter);
            foreach (var notice in (frame.Prop("schema")?.Prop("meta")?.Items("notices") ?? []).Take(3))
            {
                if (notice.Str("text") is { Length: > 0 } text && notes.Count < 20)
                    notes.Add($"Query {query.RefId}: {TextUtil.Truncate(text, GrafanaPanelQuery.MaxTextLength)}");
            }
        }

        return result.Str("error") is { } error
            ? Outcome(query, "error", TextUtil.Truncate(error, GrafanaApi.MaxErrorLength))
            : Outcome(query, rows ? "ok" : "nodata", null);
    }

    private static GrafanaQueryOutcomeDto Outcome(GrafanaPanelQuery query, string status, string? error) => new()
    {
        RefId = query.RefId,
        DatasourceType = query.DatasourceType,
        Status = status,
        Error = error,
        Text = query.Body is null ? null : GrafanaPanelQuery.TextOf(JsonSerializer.SerializeToElement(query.Body)),
    };
}
