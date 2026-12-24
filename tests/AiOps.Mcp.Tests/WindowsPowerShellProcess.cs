using System.Diagnostics;

namespace AiOps.Mcp.Tests;

/// <summary>
/// Runs a command in Windows PowerShell 5.1, which the deploy scripts are written for. The
/// PowerShell SDK of the test process is version 7 and differs, for example in file encodings.
/// </summary>
internal static class WindowsPowerShellProcess
{
    public static async Task<(int ExitCode, string Output, string Errors)> RunAsync(string command)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
            start.ArgumentList.Add(argument);
        // A PowerShell 7 parent exports its module path, which breaks 5.1's own modules.
        start.Environment.Remove("PSModulePath");

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output, await errors);
    }
}
