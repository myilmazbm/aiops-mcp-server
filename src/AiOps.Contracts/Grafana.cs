namespace AiOps.Contracts;

public sealed record GetGrafanaAlertsResult
{
    /// <summary>ok | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>True when alert instances or labels were left out because of the caps.</summary>
    public bool Truncated { get; init; }

    /// <summary>What an empty or incomplete list may be hiding (no readable or matching rules, failing rules, unknown silences).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public IReadOnlyList<GrafanaAlertDto> Alerts { get; init; } = [];
}

/// <summary>One instance (label set) of a Grafana-managed alert rule that is not in the Normal state.</summary>
public sealed record GrafanaAlertDto
{
    public required string Rule { get; init; }
    public string? RuleUid { get; init; }
    public string? Folder { get; init; }
    public string? Group { get; init; }

    /// <summary>firing | pending | nodata | error | recovering</summary>
    public required string State { get; init; }

    /// <summary>Why the state was forced, e.g. "NoData" for a rule configured to fire on missing data.</summary>
    public string? StateReason { get; init; }

    public DateTimeOffset? ActiveSince { get; init; }

    /// <summary>
    /// Latest value of each step of the rule by refId, e.g. "B: 95.3, C: 1"; a step with 0 or 1 is usually
    /// the threshold check. "condition: 1" when only the result of the condition is known (pending alerts).
    /// </summary>
    public string? Value { get; init; }

    public string? Summary { get; init; }
    public string? Description { get; init; }
    public string? RunbookUrl { get; init; }

    /// <summary>The panel the rule is linked to; pass both to get_grafana_panel_data.</summary>
    public string? DashboardUid { get; init; }
    public string? PanelId { get; init; }

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>Null when unknown: the Alertmanager does not list the alert (pending ones never), or could not be read.</summary>
    public bool? Silenced { get; init; }

    /// <summary>The last evaluation error of the rule, when it has one.</summary>
    public string? RuleError { get; init; }
}

public sealed record SearchGrafanaDashboardsResult
{
    /// <summary>ok | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }
    public bool Truncated { get; init; }
    public IReadOnlyList<GrafanaDashboardHitDto> Dashboards { get; init; } = [];
}

public sealed record GrafanaDashboardHitDto
{
    public required string Uid { get; init; }
    public required string Title { get; init; }

    /// <summary>Null for a dashboard at the root ("Dashboards"/"General").</summary>
    public string? Folder { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? Url { get; init; }
}

public sealed record GetGrafanaDashboardResult
{
    /// <summary>ok | partial | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }
    public string? Uid { get; init; }
    public string? Title { get; init; }

    /// <summary>"General" for a dashboard at the root, where the search has null.</summary>
    public string? Folder { get; init; }

    /// <summary>True when panels, variables or queries were left out because of the caps.</summary>
    public bool Truncated { get; init; }

    public IReadOnlyList<GrafanaVariableDto> Variables { get; init; } = [];
    public IReadOnlyList<GrafanaPanelDto> Panels { get; init; } = [];
}

public sealed record GrafanaVariableDto
{
    public required string Name { get; init; }

    /// <summary>query | custom | textbox | constant | interval | datasource | adhoc | ...</summary>
    public required string Type { get; init; }

    public string? Label { get; init; }

    /// <summary>The saved value(s); "All" when every option is selected.</summary>
    public IReadOnlyList<string> Current { get; init; } = [];

    /// <summary>
    /// The options saved in the dashboard. Empty for most query variables: Grafana loads those
    /// when the dashboard opens and does not save them.
    /// </summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    public int OptionsTotal { get; init; }
    public bool Multi { get; init; }
    public bool IncludeAll { get; init; }
}

public sealed record GrafanaPanelDto
{
    public required int Id { get; init; }
    public string? Title { get; init; }
    public string? Type { get; init; }

    /// <summary>Title of the row the panel sits in.</summary>
    public string? Row { get; init; }

    public string? DatasourceType { get; init; }

    /// <summary>Set for a library panel (shared between dashboards).</summary>
    public string? LibraryPanel { get; init; }

    public IReadOnlyList<GrafanaPanelQueryDto> Queries { get; init; } = [];

    /// <summary>Why the panel could not be described completely.</summary>
    public string? Error { get; init; }
}

public sealed record GrafanaPanelQueryDto
{
    public required string RefId { get; init; }

    /// <summary>Set only when it differs from the panel, i.e. in a mixed panel.</summary>
    public string? DatasourceType { get; init; }

    /// <summary>The stored query, truncated. Variables are not replaced.</summary>
    public required string Text { get; init; }

    public bool Hidden { get; init; }
}
