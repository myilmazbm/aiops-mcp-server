namespace AiOps.Contracts;

public sealed record GetZabbixProblemsResult
{
    /// <summary>ok | partial | unreachable | error. "partial" means host names or older problems are missing; see Error.</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>True when more problems matched than were returned; the oldest ones are missing.</summary>
    public bool Truncated { get; init; }

    /// <summary>
    /// Problems left out because their host, item or trigger is disabled or deleted. Zabbix keeps
    /// such records for a while and its own web page hides them too: they describe no current state.
    /// </summary>
    public int HiddenInactive { get; init; }

    public IReadOnlyList<ZabbixProblemDto> Problems { get; init; } = [];
}

public sealed record ZabbixProblemDto
{
    /// <summary>Pass this to get_zabbix_problem_detail.</summary>
    public required string EventId { get; init; }

    public required string Name { get; init; }

    /// <summary>not classified | information | warning | average | high | disaster</summary>
    public required string Severity { get; init; }

    public DateTimeOffset? Since { get; init; }

    /// <summary>Visible host names; more than one when the trigger compares several hosts.</summary>
    public IReadOnlyList<string> Hosts { get; init; } = [];

    /// <summary>Operational data the trigger author chose to show, usually the current value.</summary>
    public string? OperationalData { get; init; }

    public bool Acknowledged { get; init; }

    /// <summary>Notifications are held back, by a maintenance window or by an operator.</summary>
    public bool Suppressed { get; init; }

    public bool InMaintenance { get; init; }

    /// <summary>"name:value" pairs.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Event id of the problem an operator marked as the cause of this one (Zabbix 6.4+).</summary>
    public string? CauseEventId { get; init; }
}

/// <summary>Why a problem fired and what happened to it since: the Zabbix side of a root-cause analysis.</summary>
public sealed record GetZabbixProblemDetailResult
{
    /// <summary>ok | partial | notfound | unreachable | error</summary>
    public required string Status { get; init; }

    public string? Error { get; init; }

    /// <summary>True when the item, dependency or update list was cut at its cap.</summary>
    public bool Truncated { get; init; }

    public ZabbixProblemDetailDto? Problem { get; init; }
}

public sealed record ZabbixProblemDetailDto
{
    public required string EventId { get; init; }
    public required string Name { get; init; }
    public required string Severity { get; init; }
    public DateTimeOffset? Since { get; init; }

    /// <summary>False once Zabbix recorded a recovery.</summary>
    public required bool Open { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }

    public IReadOnlyList<string> Hosts { get; init; } = [];
    public string? OperationalData { get; init; }
    public bool Acknowledged { get; init; }
    public bool Suppressed { get; init; }
    public DateTimeOffset? SuppressedUntil { get; init; }

    /// <summary>An operator suppressed it without an end; SuppressedUntil is then null even if a maintenance ends earlier.</summary>
    public bool SuppressedIndefinitely { get; init; }
    public bool InMaintenance { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? CauseEventId { get; init; }

    public required string TriggerId { get; init; }

    /// <summary>
    /// The condition with macros resolved. Item key parameters that could carry a credential are
    /// shown as [...].
    /// </summary>
    public string? Expression { get; init; }

    /// <summary>Separate condition that ends the problem; null when the problem ends as soon as Expression is false.</summary>
    public string? RecoveryExpression { get; init; }

    /// <summary>What the trigger author wrote about cause and remedy.</summary>
    public string? Description { get; init; }

    /// <summary>Set when Zabbix currently cannot evaluate the trigger.</summary>
    public string? TriggerError { get; init; }

    /// <summary>
    /// Triggers this one depends on. One of them in problem state is the more likely cause. Zabbix
    /// leaves out those on hosts the API account may not see, so an empty list does not rule one out.
    /// Those that are disabled, or whose host or item is, are left out as well.
    /// </summary>
    public IReadOnlyList<ZabbixDependencyDto> DependsOn { get; init; } = [];

    public IReadOnlyList<ZabbixItemValueDto> Items { get; init; } = [];

    /// <summary>What operators did with the problem, newest first. Since Zabbix 8.0 also what a maintenance window did; User is null then.</summary>
    public IReadOnlyList<ZabbixProblemUpdateDto> Updates { get; init; } = [];
}

public sealed record ZabbixDependencyDto
{
    public required string TriggerId { get; init; }
    public required string Name { get; init; }
    public required string Severity { get; init; }
    public IReadOnlyList<string> Hosts { get; init; } = [];
    public required bool InProblem { get; init; }
}

public sealed record ZabbixItemValueDto
{
    public required string ItemId { get; init; }
    public string? Host { get; init; }
    public required string Name { get; init; }
    public required string Key { get; init; }

    /// <summary>Null when Zabbix received no value within its display period (24 hours by default).</summary>
    public string? LastValue { get; init; }
    public string? Units { get; init; }
    public DateTimeOffset? LastValueAt { get; init; }

    /// <summary>True when the item is failing, i.e. the last value is stale. See Error.</summary>
    public bool Unsupported { get; init; }
    public string? Error { get; init; }
}

public sealed record ZabbixProblemUpdateDto
{
    public DateTimeOffset? At { get; init; }

    /// <summary>Null when the API account may not see that user, or when Zabbix itself made the update.</summary>
    public string? User { get; init; }

    /// <summary>
    /// closed | acknowledged | commented | severity changed | unacknowledged | suppressed | unsuppressed |
    /// ranked as cause | ranked as symptom; since Zabbix 8.0 also suppressed by maintenance |
    /// unsuppressed by maintenance | changed by event processing
    /// </summary>
    public IReadOnlyList<string> Actions { get; init; } = [];

    public string? Message { get; init; }

    /// <summary>Only when the update changed the severity.</summary>
    public string? NewSeverity { get; init; }
}
