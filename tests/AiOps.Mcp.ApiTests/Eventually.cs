using System.Diagnostics;

namespace AiOps.Mcp.ApiTests;

internal static class Eventually
{
    private const int MaxResultLength = 3000;

    /// <summary>
    /// Reads until the condition holds. An exception counts as "not yet", because a server that
    /// is starting answers with every kind of error; the last one is part of the message.
    /// </summary>
    public static async Task<T> GetAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan limit, string what)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            string last;
            try
            {
                var value = await read();
                if (done(value))
                    return value;
                last = ToolResult.Text(value);
            }
            catch (Exception ex)
            {
                last = ToolResult.Masked($"{ex.GetType().Name}: {ex.Message}");
            }

            if (elapsed.Elapsed >= limit)
                throw new TimeoutException($"{what}: not reached within {limit.TotalSeconds:0} s. Last result: {TextUtil.Truncate(last, MaxResultLength)}");
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }
}
