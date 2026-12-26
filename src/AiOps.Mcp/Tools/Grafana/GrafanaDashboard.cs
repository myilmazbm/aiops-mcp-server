using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using ModelContextProtocol;

namespace AiOps.Mcp.Tools.Grafana;

/// <summary>One panel of a dashboard. <see cref="Json"/> is the library element's model for a library panel.</summary>
internal sealed record GrafanaPanel(int Id, string? Title, string? Row, JsonElement Json, string? LibraryName, string? Error = null)
{
    public string? Type => Json.Str("type");
}

/// <summary>A dashboard in the classic JSON model, as GET /api/dashboards/uid/:uid returns it.</summary>
internal sealed partial class GrafanaDashboard
{
    /// <summary>A library panel costs one extra request each.</summary>
    private const int MaxLibraryPanels = 20;
    private const int LibraryConcurrency = 4;

    public required string? Title { get; init; }
    public required string? Folder { get; init; }
    public required IReadOnlyList<GrafanaPanel> Panels { get; init; }
    public required IReadOnlyList<GrafanaVariable> Variables { get; init; }

    /// <summary>Returns the dashboard, or the failed reply with a message for the caller.</summary>
    public static async Task<(GrafanaDashboard? Dashboard, ServerCallStatus Status, string? Error)> LoadAsync(
        IJsonApiClient client, GrafanaOptions options, string uid, CancellationToken cancellationToken)
    {
        if (!UidPattern().IsMatch(uid))
            throw new McpException("The dashboard uid may contain only letters, digits, '-' and '_'. Take it from search_grafana_dashboards.");

        var reply = await GrafanaApi.GetAsync(client, options, $"api/dashboards/uid/{uid}", cancellationToken).ConfigureAwait(false);
        if (reply.Status != ServerCallStatus.Ok)
        {
            return (null, reply.Status, (int?)reply.HttpStatus switch
            {
                404 => $"Dashboard '{uid}' does not exist or the service account cannot see it.",
                406 => $"Dashboard '{uid}' is stored in the v2 (dynamic) schema, which this Grafana version does not serve on the classic API. Grafana 12.4 and later do.",
                _ => GrafanaApi.Describe(reply),
            });
        }

        if (reply.Json.Prop("dashboard") is not { ValueKind: JsonValueKind.Object } json)
            return (null, ServerCallStatus.Error, "Grafana answered without a dashboard; check the configured URL.");
        // Newer versions convert v2 dashboards to the classic model, but hand out the original when that fails.
        if (json.Prop("elements") is not null && json.Prop("panels") is null)
            return (null, ServerCallStatus.Error, $"Dashboard '{uid}' is stored in the v2 (dynamic) schema and Grafana could not convert it to the classic one.");

        var meta = reply.Json.Prop("meta") ?? default;
        return (new GrafanaDashboard
        {
            Title = json.Str("title"),
            Folder = meta.Str("folderTitle"),
            // "rows" is the layout before Grafana 5; old provisioned files still carry it.
            Panels = CompleteIds(Walk(json, null).Concat(json.Items("rows").SelectMany(r => Walk(r, r.Str("title")))).ToList()),
            Variables = (json.Prop("templating")?.Items("list") ?? []).Select(GrafanaVariable.Parse).Where(v => v.Name.Length > 0).ToList(),
        }, ServerCallStatus.Ok, null);
    }

    /// <summary>All panels in stored order, rows included; the id is 0 where none is stored.</summary>
    private static IEnumerable<GrafanaPanel> Walk(JsonElement container, string? row)
    {
        foreach (var panel in container.Items("panels"))
        {
            var id = panel.Prop("id") is { ValueKind: JsonValueKind.Number } stored && stored.TryGetInt32(out var number) ? number : 0;
            yield return new GrafanaPanel(id, panel.Str("title"), row, panel, panel.Prop("libraryPanel")?.Str("name"));
            if (panel.Str("type") != "row")
                continue;

            // An expanded row is followed by its panels, a collapsed one contains them and ends there.
            foreach (var child in Walk(panel, panel.Str("title")))
                yield return child;
            row = panel.Flag("collapsed") ? null : panel.Str("title");
        }
    }

    /// <summary>
    /// Generated dashboards have panels without an id or with the same one twice. Grafana gives those
    /// the next free numbers when it loads the dashboard, counting rows; the same is done here, so
    /// that every panel can be addressed and has the id its URL shows.
    /// </summary>
    private static List<GrafanaPanel> CompleteIds(List<GrafanaPanel> panels)
    {
        var used = new HashSet<int> { 0 };
        var next = panels.Select(p => p.Id).DefaultIfEmpty().Max() + 1;
        var complete = new List<GrafanaPanel>();
        foreach (var panel in panels)
            complete.Add(used.Add(panel.Id) ? panel : panel with { Id = next++ });
        return complete.Where(p => p.Type != "row").ToList();
    }

    /// <summary>A dashboard stores only a reference to a library panel; its queries live in the library element.</summary>
    public static async Task<IReadOnlyList<GrafanaPanel>> ResolveLibraryPanelsAsync(
        IJsonApiClient client, GrafanaOptions options, IReadOnlyList<GrafanaPanel> panels, CancellationToken cancellationToken)
    {
        var uids = panels.Select(LibraryUid).OfType<string>().Distinct(StringComparer.Ordinal).Take(MaxLibraryPanels).ToList();
        if (uids.Count == 0)
            return panels;

        var replies = await FanOut.RunAsync(uids, LibraryConcurrency,
            uid => GrafanaApi.GetAsync(client, options, $"api/library-elements/{Uri.EscapeDataString(uid)}", cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var byUid = uids.Zip(replies).ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);

        return panels.Select(panel =>
        {
            if (LibraryUid(panel) is not { } uid)
                return panel;
            if (!byUid.TryGetValue(uid, out var reply))
                return panel with { Error = $"Library panel not loaded: more than {MaxLibraryPanels} on this dashboard." };
            if (reply.Status != ServerCallStatus.Ok || reply.Json.Prop("result")?.Prop("model") is not { } model)
                return panel with { Error = $"Library panel could not be read: {GrafanaApi.Describe(reply)}" };
            return panel with { Json = model, Title = panel.Title ?? model.Str("title") };
        }).ToList();
    }

    private static string? LibraryUid(GrafanaPanel panel) => panel.Json.Prop("libraryPanel")?.Str("uid");

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,200}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UidPattern();
}

internal sealed record GrafanaOption(string Text, string Value);

/// <summary>A dashboard variable, reduced to what is needed to list it and to substitute it.</summary>
internal sealed partial record GrafanaVariable
{
    public const string AllValueToken = "$__all";

    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? Label { get; init; }
    public bool Multi { get; init; }
    public bool IncludeAll { get; init; }

    /// <summary>Text to use for "All" instead of the list of options, e.g. ".*".</summary>
    public string? CustomAll { get; init; }

    /// <summary>The options saved in the dashboard, without the "All" entry.</summary>
    public IReadOnlyList<GrafanaOption> Options { get; init; } = [];

    /// <summary>The saved selection; a single <see cref="AllValueToken"/> stands for "All".</summary>
    public IReadOnlyList<GrafanaOption> Current { get; init; } = [];

    /// <summary>Datasource variables: the plugin type and the name filter that produce the options.</summary>
    public string? Query { get; init; }
    public string? NameFilter { get; init; }

    /// <summary>Interval variables: how "auto" is computed.</summary>
    public int AutoCount { get; init; } = 30;
    public string? AutoMin { get; init; }

    public bool HasFilters { get; init; }

    public static GrafanaVariable Parse(JsonElement json)
    {
        var type = json.Str("type") ?? "query";
        var query = json.Str("query");
        var options = json.Items("options")
            .Select(o => (Text: o.Str("text"), Value: o.Str("value")))
            .Where(o => o.Value is not null && o.Value != AllValueToken)
            .Select(o => new GrafanaOption(o.Text ?? o.Value!, o.Value!))
            .ToList();
        // Not every version writes the options of these types; the definition is equivalent.
        if (options.Count == 0 && query is not null)
        {
            options = type switch
            {
                "custom" when json.Str("valuesFormat") != "json" => CustomEntry().Matches(query).Select(m => ParseCustomEntry(m.Value)).ToList(),
                "interval" => query.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => v.Trim('"', '\'')).Select(v => new GrafanaOption(v, v)).ToList(),
                "constant" or "textbox" => [new GrafanaOption(query, query)],
                _ => options,
            };
        }

        var values = Scalars(json.Prop("current")?.Prop("value"));
        var texts = Scalars(json.Prop("current")?.Prop("text"));
        var current = values.Contains(AllValueToken, StringComparer.Ordinal)
            ? [new GrafanaOption("All", AllValueToken)]
            : values.Select((v, i) => new GrafanaOption(texts.Count == values.Count ? texts[i] : v, v)).ToList();

        return new GrafanaVariable
        {
            Name = json.Str("name") ?? "",
            Type = type,
            Label = json.Str("label"),
            Multi = json.Flag("multi"),
            IncludeAll = json.Flag("includeAll"),
            CustomAll = json.Str("allValue"),
            Options = options,
            Current = current,
            Query = query,
            NameFilter = json.Str("regex"),
            AutoCount = json.Prop("auto_count") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var n) && n > 0 ? n : 30,
            AutoMin = json.Str("auto_min"),
            HasFilters = json.Items("filters").Any(),
        };
    }

    private static List<string> Scalars(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Select(v => v.Text()).OfType<string>().ToList(),
        { } scalar when scalar.Text() is { } text => [text],
        _ => [],
    };

    /// <summary>"value" or "text : value"; a comma inside an entry is written "\,".</summary>
    private static GrafanaOption ParseCustomEntry(string entry)
    {
        entry = entry.Replace(@"\,", ",", StringComparison.Ordinal);
        var separator = entry.LastIndexOf(" : ", StringComparison.Ordinal);
        return separator > 0
            ? new GrafanaOption(entry[..separator].Trim(), entry[(separator + 3)..].Trim())
            : new GrafanaOption(entry.Trim(), entry.Trim());
    }

    [GeneratedRegex(@"(?:\\,|[^,])+", RegexOptions.CultureInvariant)]
    private static partial Regex CustomEntry();
}

/// <param name="Verified">
/// The type comes from Grafana's own data source list. Grafana routes a query by uid only, so the
/// type written in a dashboard is a label that can be wrong, and rules that depend on the query
/// language must not be relaxed on its word.
/// </param>
internal sealed record GrafanaDataSource(string Uid, string Name, string Type, bool IsDefault, bool Verified)
{
    /// <summary>"Min time interval" of the source: the lower limit of $__interval when the panel sets none.</summary>
    public string? MinInterval { get; init; }

    /// <summary>InfluxDB: "InfluxQL", "Flux" or "SQL".</summary>
    public string? Version { get; init; }

    /// <summary>Flux has no notation of its own for a value: Grafana inserts it as it is, unlike in InfluxQL.</summary>
    public QueryDialect Dialect => Type == "influxdb" && Version == "Flux" ? QueryDialect.Other : GrafanaQueryContext.DialectOf(Type);

    public long MinIntervalMs => GrafanaInterval.Parse(MinInterval) is > 0 and var ms ? ms : Dialect switch
    {
        QueryDialect.Sql => 60_000, // the defaults of the plugins
        QueryDialect.Prometheus => 15_000,
        _ => 0,
    };
}

internal sealed class GrafanaDataSources(IReadOnlyList<GrafanaDataSource> all)
{
    public const string Mixed = "-- Mixed --";
    public const string SharedPanel = "-- Dashboard --";
    public static readonly GrafanaDataSource Expression = new("__expr__", "Expression", "__expr__", false, true);
    private static readonly GrafanaDataSource BuiltIn = new("grafana", "-- Grafana --", "grafana", false, true);

    /// <summary>Returns an empty list with a reason when the data sources cannot be listed.</summary>
    public static async Task<(GrafanaDataSources Sources, string? Error)> LoadAsync(
        IJsonApiClient client, GrafanaOptions options, CancellationToken cancellationToken)
    {
        var reply = await GrafanaApi.GetAsync(client, options, "api/datasources", cancellationToken).ConfigureAwait(false);
        if (reply.Status != ServerCallStatus.Ok || reply.Json.ValueKind != JsonValueKind.Array)
            return (new GrafanaDataSources([]), GrafanaApi.Describe(reply));

        return (new GrafanaDataSources(reply.Json.EnumerateArray()
            .Where(d => !string.IsNullOrEmpty(d.Str("uid")) && d.Str("type") is not null)
            .Select(d => new GrafanaDataSource(d.Str("uid")!, d.Str("name") ?? "", d.Str("type")!, d.Flag("isDefault"), true)
            {
                MinInterval = d.Prop("jsonData")?.Str("timeInterval"),
                Version = d.Prop("jsonData")?.Str("version"),
            })
            .ToList()), null);
    }

    public GrafanaDataSource? Find(string? nameOrUid)
        => nameOrUid is null or "default"
            ? all.FirstOrDefault(d => d.IsDefault)
            : nameOrUid == BuiltIn.Uid || nameOrUid == BuiltIn.Name
                ? BuiltIn
                : all.FirstOrDefault(d => d.Uid == nameOrUid) ?? all.FirstOrDefault(d => d.Name == nameOrUid);

    /// <summary>What Grafana offers for a datasource variable, in its order: sources of its type whose name passes its filter.</summary>
    public IReadOnlyList<GrafanaOption> OptionsFor(GrafanaVariable variable)
    {
        var filter = NameFilter(variable.NameFilter);
        return all.Where(d => d.Type == variable.Query && filter(d.Name))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new GrafanaOption(d.Name, d.Uid))
            .ToList();
    }

    private static Func<string, bool> NameFilter(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return _ => true;

        // Grafana accepts "/pattern/flags" or a bare pattern that must match completely.
        var options = RegexOptions.CultureInvariant;
        var end = pattern.LastIndexOf('/');
        if (pattern[0] == '/' && end > 0)
        {
            if (pattern[end..].Contains('i', StringComparison.Ordinal))
                options |= RegexOptions.IgnoreCase;
            pattern = pattern[1..end];
        }
        else
        {
            pattern = $"^{pattern}$";
        }

        try
        {
            var regex = new Regex(pattern, options, TimeSpan.FromMilliseconds(100));
            return name =>
            {
                try
                {
                    return regex.IsMatch(name);
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
            };
        }
        catch (ArgumentException)
        {
            return _ => false; // JavaScript-only syntax: offer nothing rather than everything
        }
    }

    /// <summary>True for a reference to the server-side expression engine, in any notation Grafana has used.</summary>
    public static bool IsExpression(JsonElement? reference)
        => reference is { } r && (IsExpressionId(r.Text()) || IsExpressionId(r.Str("uid")) || r.Str("type") == Expression.Type);

    private static bool IsExpressionId(string? id) => id is "__expr__" or "-100";

    public static string? Reference(JsonElement? reference)
        => reference is not { } r ? null : r.ValueKind == JsonValueKind.Object ? r.Str("uid") : r.Text();
}
