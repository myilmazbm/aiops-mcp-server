using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace AiOps.Mcp.Tools.Grafana;

/// <summary>Decides how a value without an explicit format is written into a query, as each Grafana plugin does.</summary>
internal enum QueryDialect
{
    Other,
    Prometheus,
    Loki,
    Sql,
    Lucene,
    InfluxDb,
    Graphite,

    /// <summary>Not a query: the name or uid of a data source.</summary>
    DataSourceReference,
}

/// <summary>The query a text belongs to. Problems found while expanding are collected here.</summary>
internal sealed record GrafanaQueryContext(string RefId, GrafanaDataSource Source, QueryDialect Dialect)
{
    /// <summary>Queries of the same panel; in an expression "$A" means the result of query A.</summary>
    public IReadOnlyCollection<string> RefIds { get; init; } = [];

    public List<string> Unresolved { get; } = [];

    public static QueryDialect DialectOf(string type) => type switch
    {
        "prometheus" or "grafana-amazonprometheus-datasource" or "grafana-azureprometheus-datasource" => QueryDialect.Prometheus,
        "loki" => QueryDialect.Loki,
        "mssql" or "mysql" or "postgres" or "grafana-postgresql-datasource" => QueryDialect.Sql,
        "elasticsearch" or "grafana-opensearch-datasource" => QueryDialect.Lucene,
        "influxdb" => QueryDialect.InfluxDb,
        "graphite" => QueryDialect.Graphite,
        _ => QueryDialect.Other,
    };
}

/// <summary>
/// Replaces dashboard variables in stored queries. This is the security boundary of
/// get_grafana_panel_data: POST /api/ds/query runs whatever text it is given, with the rights of
/// the data source and even for a Viewer, so a value chosen by the caller is an injection
/// attempt until proven otherwise.
///
/// A value that is saved in the dashboard (an option, or the current selection) is what Grafana
/// itself would send and is always allowed. Any other value is allowed only
///  - for a variable whose values Grafana would take from user input (query, custom, textbox),
///  - in a query to a Prometheus or Loki source, by Grafana's word and not the dashboard's,
///  - not as a time range or offset, where a plain number would undo the limit on the time window,
///  - made of characters that cannot end a string literal or add an operator at that position.
/// Everything else throws before a single query is sent. A SQL query therefore only ever
/// receives saved values, because quoting alone is no protection there: many dashboards write
/// variables outside quotes.
/// </summary>
internal sealed partial class GrafanaInterpolator
{
    private const int MaxValuesPerVariable = 100;
    private const int MaxListedOptions = 20;

    /// <summary>Expanded by the Prometheus and Loki backends, which know the scrape interval; Grafana leaves them alone too.</summary>
    private static readonly HashSet<string> BackendGlobals = new(StringComparer.Ordinal)
    {
        "__interval", "__interval_ms", "__rate_interval", "__rate_interval_ms", "__range", "__range_s", "__range_ms", "__auto",
    };

    /// <summary>
    /// Globals that only a browser can fill in. Any other "$__name" sent to a SQL-like source is
    /// a macro of that source ($__timeFilter, $__timeGroup, ...): Grafana does not allow variable
    /// names that start with "__".
    /// </summary>
    private static readonly HashSet<string> BrowserGlobals = new(StringComparer.Ordinal)
    {
        "__rate_interval", "__rate_interval_ms", "__range", "__range_s", "__range_ms", "__auto", "__org", "__user", "__dashboard",
        "__timezone", "__name", "__url_time_range", "__all_variables", "__field", "__series", "__data", "__value", "__cell",
    };

    private sealed record Selection(
        GrafanaVariable Variable, IReadOnlyList<GrafanaOption> Options, IReadOnlyList<GrafanaOption> Values, bool All, IReadOnlyList<string> Unlisted,
        string? Note = null);

    /// <summary>What a PromQL/LogQL query is in the middle of.</summary>
    internal enum Position
    {
        Code,
        StringLiteral,

        /// <summary>Inside [...] or behind "offset" or "@": a bare number there is a duration or a time.</summary>
        TimeRange,
    }

    private readonly Dictionary<string, Selection> _selections = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _from;
    private readonly DateTimeOffset _to;

    public GrafanaInterpolator(
        IReadOnlyList<GrafanaVariable> variables, GrafanaDataSources sources, IReadOnlyDictionary<string, JsonElement>? requested,
        DateTimeOffset from, DateTimeOffset to)
    {
        _from = from;
        _to = to;
        foreach (var variable in variables)
        {
            var existing = variable.Type == "datasource" ? sources.OptionsFor(variable) : [];
            IReadOnlyList<GrafanaOption> options = [.. existing, .. variable.Options];
            var selection = requested is not null && requested.TryGetValue(variable.Name, out var value)
                ? Select(variable, options, ReadValues(variable.Name, value))
                : existing.Count > 0 ? SavedSource(variable, options, existing) : Saved(variable, options);
            // "All" are the sources that exist here; the saved ones can be from another server.
            _selections[variable.Name] = selection.All && existing.Count > 0 ? selection with { Options = existing } : selection;
        }

        if (requested?.Keys.FirstOrDefault(k => !_selections.ContainsKey(k)) is { } unknown)
        {
            throw new McpException($"The dashboard has no variable '{TextUtil.Truncate(unknown, 100)}'. " +
                (_selections.Count == 0 ? "It defines none." : $"It defines: {string.Join(", ", _selections.Keys)}."));
        }
    }

    /// <summary>Milliseconds per point; known only after the panel's own minimum interval has been read.</summary>
    public long StepMs { get; set; } = 1000;

    /// <summary>Variables met so far, with the value used.</summary>
    public SortedDictionary<string, string> Used { get; } = new(StringComparer.Ordinal);

    public List<string> Notes { get; } = [];

    private Selection Saved(GrafanaVariable variable, IReadOnlyList<GrafanaOption> options)
    {
        if (variable.Current is [{ Value: GrafanaVariable.AllValueToken }])
            return new Selection(variable, options, [], All: true, []);

        // A provisioned dashboard may have no saved selection; Grafana then takes the first option.
        var values = variable.Current.Count > 0 ? variable.Current : options.Take(1).ToList();
        return new Selection(variable, options, values.Select(v => WithoutAuto(variable, v)).ToList(), All: false, []);
    }

    /// <summary>
    /// The saved source may not exist here (an imported dashboard) or be missing (a provisioned one).
    /// Grafana then takes a source of the same name, or else its first option.
    /// </summary>
    private static Selection SavedSource(GrafanaVariable variable, IReadOnlyList<GrafanaOption> options, IReadOnlyList<GrafanaOption> existing)
    {
        var values = variable.Current.Select(c => c.Value is "default" or GrafanaVariable.AllValueToken ? c
            : existing.FirstOrDefault(o => o.Value == c.Value) ?? existing.FirstOrDefault(o => o.Text == c.Value || o.Text == c.Text)).OfType<GrafanaOption>().ToList();
        if (values is [{ Value: GrafanaVariable.AllValueToken }])
            return new Selection(variable, options, [], All: true, []);
        return values.Count > 0
            ? new Selection(variable, options, values, All: false, [])
            : new Selection(variable, options, [existing[0]], All: false, [],
                $"Data source variable '{variable.Name}' has no saved choice that exists here; '{existing[0].Text}' was used, as Grafana does.");
    }

    private Selection Select(GrafanaVariable variable, IReadOnlyList<GrafanaOption> options, IReadOnlyList<string> requested)
    {
        var known = options.Concat(variable.Current.Where(c => c.Value != GrafanaVariable.AllValueToken)).ToList();
        var values = new List<GrafanaOption>();
        var unlisted = new List<string>();
        var all = false;
        foreach (var text in requested.Distinct(StringComparer.Ordinal))
        {
            if ((known.Find(o => o.Value == text) ?? known.Find(o => o.Text == text)) is { } option)
            {
                values.Add(WithoutAuto(variable, option));
            }
            else if (text is GrafanaVariable.AllValueToken or "All")
            {
                if (!variable.IncludeAll)
                    throw new McpException($"Variable '{variable.Name}' has no 'All' option. {Listed(options)}");
                all = true;
            }
            else
            {
                unlisted.Add(text);
                values.Add(new GrafanaOption(text, text));
            }
        }

        if (!all && values.Count > 1 && !variable.Multi)
            throw new McpException($"Variable '{variable.Name}' takes a single value.");
        return all ? new Selection(variable, options, [], true, []) : new Selection(variable, options, values, false, unlisted);
    }

    private static List<string> ReadValues(string name, JsonElement value)
    {
        var values = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.Text()).ToList() : [value.Text()];
        if (values.Count is 0 or > MaxValuesPerVariable || values.Contains(null))
            throw new McpException($"Variable '{name}' must be a string, a number or an array of 1 to {MaxValuesPerVariable} of those.");
        return values.OfType<string>().ToList();
    }

    /// <summary>The "auto" entry of an interval variable is a placeholder for range / auto_count.</summary>
    private GrafanaOption WithoutAuto(GrafanaVariable variable, GrafanaOption option)
    {
        if (variable.Type != "interval" || !option.Value.StartsWith("$__auto", StringComparison.Ordinal))
            return option;
        var text = GrafanaInterval.Text(GrafanaInterval.Step(_to - _from, variable.AutoCount, GrafanaInterval.Parse(variable.AutoMin)));
        return new GrafanaOption(text, text);
    }

    /// <summary>
    /// Expands a text that is not part of a query, such as the reference to a data source. A value the
    /// caller made up is never allowed there. Also returns the first reference that has no value.
    /// </summary>
    public (string Text, string? Unresolved) ExpandSetting(string template, string refId, string what)
    {
        var context = new GrafanaQueryContext(refId, new GrafanaDataSource("", "", what, false, false), QueryDialect.DataSourceReference);
        var text = Expand(template, context, what);
        return (text, context.Unresolved.FirstOrDefault());
    }

    public string Expand(string template, GrafanaQueryContext context, string field)
    {
        var output = new StringBuilder();
        var position = 0;
        foreach (Match match in Reference().Matches(template))
        {
            output.Append(template, position, match.Index - position);
            position = match.Index + match.Length;
            output.Append(Replace(match, template, output.ToString(), context, field));
        }

        return output.Append(template, position, template.Length - position).ToString();
    }

    private string Replace(Match match, string template, string before, GrafanaQueryContext context, string field)
    {
        var after = template.AsSpan(match.Index + match.Length);
        var name = match.Groups["name"].Value;
        var format = match.Groups["format"] is { Success: true } f ? f.Value : null;
        // Legend texts are display only: Grafana leaves an unknown reference as it is, and so may we.
        var display = field is "legendFormat" or "alias";

        var problem = "field access is not supported";
        if (_selections.TryGetValue(name, out var selection))
        {
            Authorize(selection, context,
                display || format is "singlequote" or "doublequote" ? Position.StringLiteral : field == "expr" ? PositionAfter(before) : Position.Code);
            // Elasticsearch: only query strings are Lucene. The same escaping would turn the name of a field into another one.
            var dialect = context.Dialect == QueryDialect.Lucene && field != "query" ? QueryDialect.Other : context.Dialect;
            if (format is null && dialect == QueryDialect.InfluxDb && IsEscapedByInflux(selection, match, template))
                format = "regex";
            var text = match.Groups["path"].Success ? null : Format(
                selection, format, dialect, IsWholeRegexMatcher(before, after), field == "expr" && IsEqualityMatcher(before), out problem);
            if (text is not null && Reference().Matches(text).Any(m => _selections.ContainsKey(m.Groups["name"].Value)))
                problem = "its value contains another variable";
            else if (text is not null)
            {
                Used[name] = Shown(selection);
                if (selection.Note is not null)
                    Notes.Add(selection.Note);
                if (context.Dialect == QueryDialect.DataSourceReference)
                    ReportUnused(selection, text, context.Source.Type);
                return text;
            }
        }
        else if (Global(match.Value, name, format, context) is { } text)
        {
            return text;
        }
        else
        {
            problem = name.StartsWith("__", StringComparison.Ordinal) ? "not available outside a browser" : "not defined in the dashboard";
        }

        if (!display)
            context.Unresolved.Add($"{match.Value} ({problem})");
        return match.Value;
    }

    private static void Authorize(Selection selection, GrafanaQueryContext context, Position position)
    {
        if (selection.Unlisted.Count == 0)
            return;

        var variable = selection.Variable;
        var freeText = context.Source.Verified
            && context.Dialect is QueryDialect.Prometheus or QueryDialect.Loki
            && variable.Type is "query" or "custom" or "textbox";
        if (!freeText)
        {
            var unverified = context.Source.Verified || context.Dialect == QueryDialect.DataSourceReference ? "" : ", type not verified";
            throw new McpException(
                $"Value '{TextUtil.Truncate(selection.Unlisted[0], 100)}' is not allowed for variable '{variable.Name}': query {context.RefId} " +
                $"({context.Source.Type}{unverified}) accepts only values saved in the dashboard. {Listed([.. selection.Options, .. variable.Current])}");
        }

        if (position == Position.TimeRange)
        {
            throw new McpException(
                $"Value '{TextUtil.Truncate(selection.Unlisted[0], 100)}' is not allowed for variable '{variable.Name}': query {context.RefId} " +
                $"uses it as a time range or offset, which accepts only values saved in the dashboard. {Listed([.. selection.Options, .. variable.Current])}");
        }

        var quoted = position == Position.StringLiteral;
        var pattern = quoted ? QuotedValue() : BareValue();
        if (selection.Unlisted.FirstOrDefault(v => !pattern.IsMatch(v)) is { } bad)
        {
            throw new McpException(
                $"Value '{TextUtil.Truncate(bad, 100)}' is not allowed for variable '{variable.Name}' in query {context.RefId}. " + (quoted
                    ? "A value that is not saved in the dashboard may contain only ASCII letters, digits, spaces and _ . : / @ - ; pass several values as an array."
                    : "The query uses it outside quotes, so a value that is not saved in the dashboard must be a plain name or number."));
        }
    }

    private static string Listed(IReadOnlyList<GrafanaOption> options)
    {
        var values = options.Select(o => o.Value).Where(v => v != GrafanaVariable.AllValueToken).Distinct(StringComparer.Ordinal).ToList();
        return values.Count == 0
            ? "The dashboard has no saved values for it."
            : $"Saved values: {string.Join(", ", values.Take(MaxListedOptions).Select(v => TextUtil.Truncate(v, 100)))}{(values.Count > MaxListedOptions ? ", ..." : "")}.";
    }

    private static string Shown(Selection selection)
        => selection.All ? "All" : TextUtil.Truncate(string.Join(", ", selection.Values.Select(v => v.Value)), 200);

    private static IReadOnlyList<GrafanaOption> Selected(Selection selection) => selection.All ? selection.Options : selection.Values;

    /// <summary>A setting takes one value, for several data sources Grafana takes the first. What the others hold stays unknown.</summary>
    private void ReportUnused(Selection selection, string used, string what)
    {
        var selected = Selected(selection).DistinctBy(o => o.Value).ToList();
        if (selected.Count < 2 || selected[0].Value != used)
            return;

        Used[selection.Variable.Name] = TextUtil.Truncate(used, 200);
        var others = string.Join(", ", selected.Skip(1).Take(MaxListedOptions).Select(o => TextUtil.Truncate(o.Text, 100)));
        Notes.Add($"Variable '{selection.Variable.Name}' has several values, but only '{TextUtil.Truncate(selected[0].Text, 100)}' was used for the {what}. " +
            $"For the others call again with each of: {others}{(selected.Count > MaxListedOptions + 1 ? ", ..." : "")}.");
    }

    internal static Position PositionAfter(string query) => PositionAfter(query, out _);

    /// <summary>
    /// Where text appended to <paramref name="query"/> lands. Looks at the query as built so far, so
    /// a saved value that contains a quote counts.
    /// </summary>
    /// <param name="opened">Index of the quote that opens the string literal, if the text lands in one.</param>
    private static Position PositionAfter(string query, out int opened)
    {
        opened = 0;
        var quote = '\0';
        var bracket = false;
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (quote == '\0')
            {
                if (c is '"' or '\'' or '`')
                    (quote, opened) = (c, i);
                else if (c is '[' or ']')
                    bracket = c == '[';
                else if (c == '#' && (i = query.IndexOf('\n', i)) < 0) // comment: quotes in it mean nothing
                    return Position.Code;
            }
            else if (c == '\\' && quote != '`')
            {
                i++;
            }
            else if (c == quote)
            {
                quote = '\0';
            }
        }

        return quote != '\0' ? Position.StringLiteral
            : bracket || TimeModifier().IsMatch(query) ? Position.TimeRange
            : Position.Code;
    }

    /// <summary>True for the variable in {label=~"$var"}, where "any value" can be written as a regex.</summary>
    private static bool IsWholeRegexMatcher(string before, ReadOnlySpan<char> after)
        => before.EndsWith('"') && after.StartsWith('"') && before.AsSpan()[..^1].TrimEnd() is var head
           && (head.EndsWith("=~", StringComparison.Ordinal) || head.EndsWith("!~", StringComparison.Ordinal));

    /// <summary>
    /// True for the variable in {label="$var"}. A list is written as a regex, which finds nothing
    /// there and excludes nothing behind "!=".
    /// </summary>
    private static bool IsEqualityMatcher(string before)
        => PositionAfter(before, out var opened) == Position.StringLiteral && before.AsSpan(0, opened).TrimEnd().EndsWith("=", StringComparison.Ordinal);

    /// <summary>
    /// The InfluxDB plugin escapes a value that is not multi-value where "$name", but not "${name}",
    /// stands in a regex literal. It leaves alone what starts with a number.
    /// </summary>
    private static bool IsEscapedByInflux(Selection selection, Match reference, string template)
        => !selection.Variable.Multi && reference.Value == $"${reference.Groups["name"].Value}"
           && !(selection.Values is [var single] && LeadingNumber().IsMatch(single.Value))
           && RegexLiteral().Matches(template).Any(r => r.Index < reference.Index && reference.Index < r.Index + r.Length);

    /// <summary>Built-in variables. Returns null for one that cannot be resolved here.</summary>
    private string? Global(string reference, string name, string? format, GrafanaQueryContext context)
    {
        if (name is "__from" or "__to")
        {
            var time = name == "__from" ? _from : _to;
            return format switch
            {
                null or "raw" => time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                "date" or "date:iso" => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                "date:seconds" => time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
        }

        if (context.Dialect is QueryDialect.Prometheus or QueryDialect.Loki && BackendGlobals.Contains(name))
            return reference.StartsWith("$_", StringComparison.Ordinal) ? reference : $"${{{name}}}"; // the backends know only these two notations
        if (name == "__interval")
            return GrafanaInterval.Text(StepMs);
        if (name == "__interval_ms")
            return StepMs.ToString(CultureInfo.InvariantCulture);

        var literal = name.All(char.IsAsciiDigit) // "$1": a capture group of label_replace or a regex
            || (context.Source.Type == GrafanaDataSources.Expression.Type && context.RefIds.Contains(name))
            || (context.Dialect == QueryDialect.InfluxDb && name is "timeFilter" or "interval") // expanded by the InfluxDB backend
            || (name is "left" or "right" // the two sides of a KQL join
                && context.Source.Type is "grafana-azure-monitor-datasource" or "grafana-azure-data-explorer-datasource")
            || (name.StartsWith("__", StringComparison.Ordinal) && !BrowserGlobals.Contains(name)
                && context.Dialect is not (QueryDialect.Prometheus or QueryDialect.Loki or QueryDialect.DataSourceReference));
        return literal ? reference : null;
    }

    private string? Format(
        Selection selection, string? format, QueryDialect dialect, bool wholeRegexMatcher, bool equalityMatcher, out string problem)
    {
        var variable = selection.Variable;
        problem = "";
        if (selection.All && !string.IsNullOrEmpty(variable.CustomAll) && format is not ("text" or "percentencode"))
        {
            problem = "its custom All value contains another variable";
            return Reference().IsMatch(variable.CustomAll) ? null : variable.CustomAll;
        }

        var options = Selected(selection);
        if (options.Count == 0)
        {
            // Most query variables are saved without options. "Any value" is the closest match for
            // Prometheus and Loki; ".+" rather than ".*" because Loki refuses a selector that can be empty.
            if (selection.All && wholeRegexMatcher && dialect is QueryDialect.Prometheus or QueryDialect.Loki)
            {
                Notes.Add($"Variable '{variable.Name}' is set to All and its options are not saved in the dashboard, so it was sent as '.+' (any value).");
                return ".+";
            }

            problem = selection.All
                ? "All is selected but its options are not saved in the dashboard; pass the wanted values in variables"
                : "it has no saved value; pass one in variables";
            return null;
        }

        var values = options.Select(o => o.Value).ToList();
        if (format is null && values.Count > 1 && (dialect == QueryDialect.Other || (dialect == QueryDialect.InfluxDb && !variable.Multi)))
        {
            // Most plugins write a list in their own way. A guess that is wrong matches nothing, which
            // would be reported as "no data".
            problem = "it has several values and how this data source writes a list is not known; pass a single value in variables";
            return null;
        }

        if (format is null && values.Count > 1 && equalityMatcher && dialect is QueryDialect.Prometheus or QueryDialect.Loki)
        {
            problem = "the query compares it with '=' or '!=', which take one value; pass a single value in variables";
            return null;
        }

        // Grafana formats the selection of a multi-value variable as a list even when it holds one value.
        var list = variable.Multi || selection.All;
        problem = $"format '{format}' is not supported";
        return format switch
        {
            null => FormatDefault(variable, values, list, dialect),
            "raw" or "csv" or "join" => string.Join(',', values),
            "pipe" => string.Join('|', values),
            "glob" => Glob(values),
            "regex" => Alternatives(values.Select(EscapeRegex).ToList()),
            "lucene" => Lucene(values, list),
            "json" => list ? JsonSerializer.Serialize(values, PlainJson) : values[0],
            "singlequote" => string.Join(',', values.Select(v => $"'{v.Replace("'", @"\'", StringComparison.Ordinal)}'")),
            "doublequote" => string.Join(',', values.Select(v => $"\"{v.Replace("\"", "\\\"", StringComparison.Ordinal)}\"")),
            "sqlstring" => string.Join(',', values.Select(v => SqlLiteral(v.Replace("\"", "\\\"", StringComparison.Ordinal)))),
            "percentencode" => Uri.EscapeDataString(list ? $"{{{string.Join(',', values)}}}" : values[0]),
            "distributed" => string.Join(',', values.Select((v, i) => i == 0 ? v : $"{variable.Name}={v}")),
            "text" => selection.All ? "All" : string.Join(" + ", options.Select(o => o.Text)),
            _ => null,
        };
    }

    /// <summary>Mirrors interpolateQueryExpr / interpolateVariable of the respective Grafana plugin.</summary>
    private static string FormatDefault(GrafanaVariable variable, List<string> values, bool list, QueryDialect dialect)
    {
        var escaped = variable.Multi || variable.IncludeAll;
        switch (dialect)
        {
            case QueryDialect.DataSourceReference:
                return values[0];
            case QueryDialect.Prometheus when escaped:
                return Alternatives(values.Select(EscapeLabelRegex).ToList());
            case QueryDialect.Prometheus:
                return values[0].Replace(@"\", @"\\", StringComparison.Ordinal).Replace("'", @"\\'", StringComparison.Ordinal);
            case QueryDialect.Loki when escaped:
                return string.Join('|', values.Select(EscapeLabelRegex));
            case QueryDialect.Loki:
                return values[0].Replace("'", @"\\'", StringComparison.Ordinal);
            case QueryDialect.Sql when escaped:
                return string.Join(',', values.Select(SqlLiteral));
            case QueryDialect.Sql:
                return values[0].Replace("'", "''", StringComparison.Ordinal);
            case QueryDialect.Lucene:
                return Lucene(values, list);
            case QueryDialect.InfluxDb when variable.Multi:
                return $"({string.Join('|', values.Select(EscapeRegex))})";
            default:
                return Glob(values);
        }
    }

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Glob(List<string> values) => values.Count == 1 ? values[0] : $"{{{string.Join(',', values)}}}";

    private static string Alternatives(List<string> values) => values.Count == 1 ? values[0] : $"({string.Join('|', values)})";

    private static string SqlLiteral(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string EscapeRegex(string value) => RegexSpecial().Replace(value, @"\$0");

    /// <summary>For a regex inside a PromQL/LogQL string literal, where a backslash is itself escaped.</summary>
    private static string EscapeLabelRegex(string value)
        => LabelRegexSpecial().Replace(value.Replace(@"\", @"\\\\", StringComparison.Ordinal), @"\\$0");

    private static string Lucene(List<string> values, bool list)
        => list ? $"({string.Join(" OR ", values.Select(v => $"\"{EscapeLucene(v)}\""))})" : EscapeLucene(values[0]);

    private static string EscapeLucene(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? value : LuceneSpecial().Replace(value, @"\$0");

    /// <summary>
    /// $name, [[name]], [[name:format]], ${name}, ${name.path}, ${name:format}. Same as Grafana's
    /// own pattern, with \w spelled out: in JavaScript it is ASCII only, in .NET it is not.
    /// </summary>
    [GeneratedRegex(
        @"\$(?<name>[A-Za-z0-9_]+)|\[\[(?<name>[A-Za-z0-9_]+?)(?::(?<format>[A-Za-z0-9_]+))?\]\]|\$\{(?<name>[A-Za-z0-9_]+)(?:\.(?<path>[^:^}]+))?(?::(?<format>[^}]+))?\}",
        RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    // \z, not $: in .NET "$" also matches in front of a trailing newline.
    [GeneratedRegex(@"\A[A-Za-z0-9_.:/@ -]{1,200}\z", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedValue();

    [GeneratedRegex(@"\A(?:[A-Za-z_][A-Za-z0-9_:]{0,199}|[0-9]{1,15}(?:\.[0-9]{1,6})?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex BareValue();

    /// <summary>"offset" or "@" as the last thing in the query, possibly with the start of its operand.</summary>
    [GeneratedRegex(@"(?:\boffset|@)\s*-?\s*[A-Za-z0-9.]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeModifier();

    [GeneratedRegex(@"[\\^$*+?.()|[\]{}/]", RegexOptions.CultureInvariant)]
    private static partial Regex RegexSpecial();

    /// <summary>A regex literal of InfluxQL, as Grafana recognizes it: anything between two slashes of one line.</summary>
    [GeneratedRegex(@"/(?:[^\r\n\[/\\]|\\.|\[(?:[^\r\n\]\\]|\\.)*\])+/", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RegexLiteral();

    [GeneratedRegex(@"\A\s*[+-]?\.?[0-9]", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"[$^*{}\[\]'+?.()|]", RegexOptions.CultureInvariant)]
    private static partial Regex LabelRegexSpecial();

    [GeneratedRegex("""[!*+\-=<>\s&|()\[\]{}^~?:\\/"]""", RegexOptions.CultureInvariant)]
    private static partial Regex LuceneSpecial();
}

/// <summary>Grafana interval texts ("30s", "5m") and the choice of a step for a time range.</summary>
internal static partial class GrafanaInterval
{
    private const long Second = 1000, Minute = 60 * Second, Hour = 60 * Minute, Day = 24 * Hour;

    private static readonly long[] Steps =
    [
        Second, 2 * Second, 5 * Second, 10 * Second, 15 * Second, 30 * Second, Minute, 2 * Minute, 5 * Minute, 10 * Minute,
        15 * Minute, 30 * Minute, Hour, 2 * Hour, 3 * Hour, 6 * Hour, 12 * Hour, Day, 7 * Day,
    ];

    /// <summary>The smallest round step that keeps the range within <paramref name="points"/> points.</summary>
    public static long Step(TimeSpan range, int points, long minimumMs)
    {
        var exact = range.TotalMilliseconds / points;
        return Math.Max(Steps.FirstOrDefault(s => s >= exact, Steps[^1]), minimumMs);
    }

    public static string Text(long ms)
        => ms % Day == 0 ? Invariant(ms / Day, "d")
            : ms % Hour == 0 ? Invariant(ms / Hour, "h")
            : ms % Minute == 0 ? Invariant(ms / Minute, "m")
            : ms % Second == 0 ? Invariant(ms / Second, "s")
            : Invariant(ms, "ms");

    /// <summary>Milliseconds of "30s", "&gt;1m", "60" (seconds), ...; 0 when absent or not a plain interval.</summary>
    public static long Parse(string? text)
    {
        if (text is null || Interval().Match(text) is not { Success: true } match)
            return 0;
        var unit = match.Groups[2].Value switch { "ms" => 1, "m" => Minute, "h" => Hour, "d" => Day, "w" => 7 * Day, _ => Second };
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * unit;
    }

    private static string Invariant(long value, string unit) => value.ToString(CultureInfo.InvariantCulture) + unit;

    [GeneratedRegex(@"\A>?([0-9]{1,6})(ms|s|m|h|d|w)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Interval();
}
