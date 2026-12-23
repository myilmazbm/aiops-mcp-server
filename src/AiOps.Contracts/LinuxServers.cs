namespace AiOps.Contracts;

public sealed record GetLinuxServersResult
{
    /// <summary>Names to pass to the other get_linux_* tools, exactly as configured.</summary>
    public required IReadOnlyList<string> Servers { get; init; }

    /// <summary>Number of configured servers before the filter.</summary>
    public required int Configured { get; init; }
}
