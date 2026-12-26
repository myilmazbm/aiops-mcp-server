using System.Text.Json;

namespace AiOps.Mcp.Tests;

/// <summary>
/// Runs the wrapper functions of the shipped SCOM role in Windows PowerShell 5.1, as the
/// management server does. The OperationsManager module does not exist here, so each script
/// brings the Get-SCOM* cmdlets it needs as functions.
/// </summary>
internal static class ScomWrapperScript
{
    /// <summary>What one wrapper call wrote: objects and errors.</summary>
    public sealed record Call(JsonElement[] Rows, string[] Errors)
    {
        public string[] Values(string property) => [.. Rows.Select(row => row.GetProperty(property).ToString())];
    }

    /// <summary>
    /// The script returns a hashtable of named Read-Wrapper results. Format-Fake builds an SDK
    /// object from its properties and methods.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, Call>> RunAsync(string script)
    {
        var (exitCode, output, errors) = await WindowsPowerShellProcess.RunAsync(
            $$"""
            foreach ($f in (& ([scriptblock]::Create([System.IO.File]::ReadAllText('{{RoleFile().Replace("'", "''")}}')))).FunctionDefinitions) {
                Set-Item "function:$($f.Name)" $f.ScriptBlock
            }
            function Get-Module { 'loaded' }
            function Format-Fake([hashtable] $properties, [hashtable] $methods = @{}) {
                $fake = [pscustomobject]$properties
                foreach ($name in $methods.Keys) { $fake | Add-Member -MemberType ScriptMethod -Name $name -Value $methods[$name] }
                $fake
            }
            function New-TerminatingError($message) {
                [System.Management.Automation.ErrorRecord]::new([Exception]::new($message), 'Fake', 'ConnectionError', $null)
            }
            function Read-Wrapper([scriptblock] $call) {
                $all = @(& $call 2>&1)
                @{
                    Rows   = @($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] })
                    Errors = @($all | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
                }
            }
            & {
            {{script}}
            } | ConvertTo-Json -Depth 5 -Compress
            """);

        Assert.True(exitCode == 0 && errors.Length == 0, output + errors);
        return JsonSerializer.Deserialize<Dictionary<string, Call>>(output)!;
    }

    private static string RoleFile()
    {
        const string RelativePath = @"deploy\jea\scom\AIOpsScomReader.psrc";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, RelativePath)))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new FileNotFoundException(RelativePath), RelativePath);
    }
}
