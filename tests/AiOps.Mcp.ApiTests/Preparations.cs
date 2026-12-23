using System.Collections.Concurrent;

namespace AiOps.Mcp.ApiTests;

/// <summary>
/// Set-up steps that only some tests need. One that fails is reported by those and leaves the
/// others to run: nobody can try again on the server, so a run should show all there is to fix.
/// </summary>
internal sealed class Preparations<TStep> where TStep : struct, Enum
{
    private readonly ConcurrentDictionary<TStep, string> _failures = new();

    public async Task RunAsync(TStep step, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            _failures[step] = ToolResult.Masked($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public string? Failure(TStep step) => _failures.GetValueOrDefault(step);

    public void Require(TStep step)
    {
        if (Failure(step) is { } reason)
            Assert.Fail($"Preparation '{step}' failed: {reason}");
    }
}
