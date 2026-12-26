using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiOps.Mcp.Tools.Grafana;

/// <summary>One stored query of a panel, ready to send, or the reason why it is not sent.</summary>
internal sealed record GrafanaPanelQuery(string RefId, string? DatasourceType, bool Hidden, bool IsExpression, JsonObject? Body, string? Skipped)
{
    public const int MaxTextLength = 300;

    /// <summary>
    /// Milliseconds per point a query that was sent asks for. In Elasticsearch the interval of the
    /// date histogram decides, unless it is "auto".
    /// </summary>
    public long StepMs
        => (Body?["bucketAggs"] as JsonArray)?.OfType<JsonObject>()
            .Where(a => a["type"]?.ToString() == "date_histogram")
            .Select(a => GrafanaInterval.Parse((a["settings"] as JsonObject)?["interval"]?.ToString()))
            .FirstOrDefault(ms => ms > 0) is > 0 and var ms ? ms : Body!["intervalMs"]!.GetValue<long>();

    /// <summary>Where the common data sources keep the query text.</summary>
    private static readonly string[] TextFields = ["expr", "rawSql", "query", "target", "queryText", "rawQueryText"];

    /// <summary>Not part of what a query asks for.</summary>
    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "refId", "datasource", "datasourceId", "hide", "key", "intervalMs", "maxDataPoints", "legendFormat", "alias",
    };

    /// <summary>Properties that identify the query and must not be subject to variable replacement.</summary>
    private static readonly HashSet<string> NotExpanded = new(StringComparer.Ordinal) { "refId", "datasource", "datasourceId", "hide", "key" };

    /// <summary>
    /// The stored queries. A missing refId becomes the next free letter, as in Grafana; so does a
    /// repeated one, because results are matched by it and one query would be shown as the other.
    /// </summary>
    public static List<(JsonElement Json, string RefId)> Targets(JsonElement panel)
    {
        var targets = panel.Items("targets").Where(t => t.ValueKind == JsonValueKind.Object).ToList();
        var taken = targets.Select(t => t.Str("refId")).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        return targets.Select(t =>
        {
            var refId = t.Str("refId");
            if (string.IsNullOrEmpty(refId) || !used.Add(refId))
            {
                refId = Enumerable.Range(0, int.MaxValue).Select(i => i < 26 ? ((char)('A' + i)).ToString() : $"Q{i}").First(id => !taken.Contains(id));
                taken.Add(refId);
            }

            return (t, refId);
        }).ToList();
    }

    /// <summary>The query as a person would read it; builder-style queries fall back to their JSON.</summary>
    public static string TextOf(JsonElement target)
    {
        if (!GrafanaDataSources.IsExpression(target.Prop("datasource")))
        {
            foreach (var field in TextFields)
            {
                if (target.Prop(field) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text)
                    return TextUtil.Truncate(text, MaxTextLength);
            }
        }

        if (target.ValueKind != JsonValueKind.Object)
            return "";
        var rest = target.EnumerateObject().Where(p => !Noise.Contains(p.Name)).DistinctBy(p => p.Name).ToDictionary(p => p.Name, p => p.Value);
        return TextUtil.Truncate(JsonSerializer.Serialize(rest), MaxTextLength);
    }

    public static List<GrafanaPanelQuery> Build(
        JsonElement panel, GrafanaDataSources sources, GrafanaInterpolator interpolator, TimeSpan window, int maxDataPoints, List<string> notes)
    {
        var targets = Targets(panel);
        var refIds = targets.Select(t => t.RefId).ToList();
        var minimum = MinimumInterval(panel, interpolator, notes);
        // The source's own minimum counts when the panel has none; a mixed panel has no single source, so Grafana uses none there.
        var mixed = GrafanaDataSources.Reference(panel.Prop("datasource")) == GrafanaDataSources.Mixed;
        // A hidden query is not shown, but an expression may read it; Grafana then runs it and drops its result.
        var hasExpression = targets.Exists(t => !t.Json.Flag("hide") && GrafanaDataSources.IsExpression(t.Json.Prop("datasource")));
        var hidden = hasExpression ? 0 : targets.RemoveAll(t => t.Json.Flag("hide"));
        if (hidden > 0)
            notes.Add($"{hidden} hidden query/queries of the panel were not run.");

        var queries = new List<GrafanaPanelQuery>();
        foreach (var (json, refId) in targets)
        {
            var isExpression = GrafanaDataSources.IsExpression(json.Prop("datasource"));
            string? skipped = null;
            var source = isExpression
                ? GrafanaDataSources.Expression
                : ResolveSource(EffectiveReference(panel, json), json, refId, sources, interpolator, out skipped);
            if (source is null)
            {
                queries.Add(new GrafanaPanelQuery(refId, null, json.Flag("hide"), isExpression, null, skipped));
                continue;
            }

            if (!isExpression)
                interpolator.StepMs = GrafanaInterval.Step(window, maxDataPoints, minimum ?? (mixed ? 0 : source.MinIntervalMs));
            var context = new GrafanaQueryContext(refId, source, source.Dialect) { RefIds = refIds };
            var body = JsonNode.Parse(json.GetRawText())!.AsObject();
            foreach (var field in body.Select(p => p.Key).Where(k => !NotExpanded.Contains(k)).ToList())
                body[field] = Expand(body[field], context, interpolator, field);

            body["refId"] = refId;
            body["datasource"] = new JsonObject { ["type"] = source.Type, ["uid"] = source.Uid };
            body.Remove("datasourceId"); // legacy routing by number; the uid above is what was checked
            body.Remove("timeRange"); // would override the window this tool enforces and reports
            if (!isExpression)
            {
                body["intervalMs"] = interpolator.StepMs;
                body["maxDataPoints"] = maxDataPoints;
            }

            if (body.ContainsKey("exemplar"))
                body["exemplar"] = false; // trace samples: extra load, and not part of the series

            if (context.Unresolved.Count > 0)
                skipped = $"Not sent, unresolved: {string.Join("; ", context.Unresolved.Distinct(StringComparer.Ordinal))}";
            queries.Add(new GrafanaPanelQuery(refId, source.Type, json.Flag("hide"), isExpression, body, skipped));
        }

        return queries;
    }

    private static long? MinimumInterval(JsonElement panel, GrafanaInterpolator interpolator, List<string> notes)
    {
        if (panel.Str("interval") is not { Length: > 0 } stored)
            return null;
        var (text, unresolved) = interpolator.ExpandSetting(stored, "of this panel", "minimum interval");
        if (unresolved is null && GrafanaInterval.Parse(text) is > 0 and var ms)
            return ms;
        notes.Add($"The panel's minimum interval '{TextUtil.Truncate(stored, 100)}' could not be resolved and was ignored; values per time bucket may differ from the panel.");
        return null;
    }

    /// <summary>
    /// The given queries and every expression that reads one of them, directly or through another
    /// expression; each with the given query that is behind it.
    /// </summary>
    public static Dictionary<string, string> WithDependents(IEnumerable<string> refIds, IReadOnlyCollection<GrafanaPanelQuery> queries)
    {
        var affected = refIds.ToDictionary(id => id, StringComparer.Ordinal);
        while (queries.Where(q => q.IsExpression && !affected.ContainsKey(q.RefId))
                   .Select(q => (q.RefId, Input: affected.Keys.FirstOrDefault(q.Mentions))).FirstOrDefault(q => q.Input is not null) is { Input: { } input } next)
        {
            affected[next.RefId] = affected[input];
        }

        return affected;
    }

    /// <summary>Whether an expression names the query: "$A", "${A}", "A" or a table name in a SQL expression.</summary>
    private bool Mentions(string refId)
        => Body is not null && Body.Where(p => p.Key is not ("refId" or "datasource")).SelectMany(p => Strings(p.Value)).Any(text =>
            Regex.IsMatch(text, $"(?<![A-Za-z0-9_]){Regex.Escape(refId)}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant));

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonObject members => members.SelectMany(p => Strings(p.Value)),
        JsonArray items => items.SelectMany(Strings),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => [value.GetValue<string>()],
        _ => [],
    };

    private static JsonNode? Expand(JsonNode? node, GrafanaQueryContext context, GrafanaInterpolator interpolator, string field)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var key in members.Select(p => p.Key).ToList())
                    members[key] = Expand(members[key], context, interpolator, key);
                return members;
            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    // Unlike an object, an array refuses a node that already has a parent, even its own element.
                    var expanded = Expand(items[i], context, interpolator, field);
                    if (!ReferenceEquals(expanded, items[i]))
                        items[i] = expanded;
                }

                return items;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return JsonValue.Create(interpolator.Expand(value.GetValue<string>(), context, field));
            default:
                return node;
        }
    }

    /// <summary>
    /// The panel's data source wins over the one stored in the query, except in a mixed panel;
    /// Grafana does the same, because the query's copy goes stale when the panel is switched.
    /// </summary>
    public static JsonElement? EffectiveReference(JsonElement panel, JsonElement target)
    {
        var own = target.Prop("datasource");
        return GrafanaDataSources.IsExpression(own) ? own : GrafanaDataSources.Reference(panel.Prop("datasource")) switch
        {
            null => own ?? panel.Prop("datasource"),
            GrafanaDataSources.Mixed => own,
            _ => panel.Prop("datasource"),
        };
    }

    private static GrafanaDataSource? ResolveSource(
        JsonElement? reference, JsonElement target, string refId,
        GrafanaDataSources sources, GrafanaInterpolator interpolator, out string? skipped)
    {
        skipped = null;
        var name = GrafanaDataSources.Reference(reference);
        if (name == GrafanaDataSources.SharedPanel)
        {
            // Resolved by the browser; the server knows no such source.
            skipped = $"Not sent: it reuses the result of panel {target.Str("panelId") ?? "(unknown)"} on the same dashboard. Call again with that panel_id.";
            return null;
        }

        if (name is not null)
        {
            // A free value here would pick a data source the dashboard does not offer.
            (name, var unresolved) = interpolator.ExpandSetting(name, refId, "data source selection");
            if (unresolved is not null)
            {
                skipped = $"Not sent, unresolved data source: {unresolved}";
                return null;
            }
        }

        if (sources.Find(name) is { } found)
            return found;
        if (!string.IsNullOrEmpty(name) && reference is { ValueKind: JsonValueKind.Object } stored)
            return new GrafanaDataSource(name, name, stored.Str("type") ?? "unknown", false, Verified: false);

        skipped = name is null
            ? "Not sent: the query uses the default data source, which the service account cannot see."
            : $"Not sent: data source '{TextUtil.Truncate(name, 100)}' does not exist or the service account cannot see it.";
        return null;
    }
}
