using System.Management.Automation.Language;

namespace AiOps.Mcp.Tests;

/// <summary>
/// Installs and upgrades in a sandbox with the real installer and the real robocopy. The service, the
/// permissions and the smoke test are stand-ins; sc.exe is a program that writes down its arguments,
/// because what Windows PowerShell 5.1 passes on is not always what the script says.
/// </summary>
public sealed class InstallerTests : IDisposable
{
    private readonly string _sandbox = System.IO.Directory.CreateTempSubdirectory("aiops-install-").FullName;

    public void Dispose() => System.IO.Directory.Delete(_sandbox, recursive: true);

    [Theory]
    [InlineData("AiOpsMcp")]
    [InlineData(@"AiOpsMcp\")]
    [InlineData(@"Program Files\AiOpsMcp")]
    [InlineData(@"Program Files\AiOpsMcp\")]
    [InlineData("AiOpsMcp[prod]")]
    [InlineData("O'Brien & Co")]
    public async Task An_upgrade_keeps_the_settings_and_the_service_runs_from_the_given_folder(string folder)
    {
        var output = await RunAsync(folder,
            """
            Install
            Edit { param($config) $config.Alerts | Add-Member ForwardUrl 'http://orchestrator.contoso.local/' }
            Install
            $config = Read-Config
            "forward: $($config.Alerts.ForwardUrl)"
            "clients: $($config.Mcp.AllowedClientIps)"
            Get-Content -LiteralPath "$sandbox\sc.log"
            "service: $global:status"
            """);

        var path = $@"""{Path.Combine(_sandbox, folder).TrimEnd('\\')}\AiOps.Mcp.exe"" --http";
        Assert.Equal(
            [
                "forward: http://orchestrator.contoso.local/",
                "clients: 192.0.2.21",
                $@"create|AiOpsMcp|binPath=|{path}|obj=|CONTOSO\gMSA-AIOps$|start=|auto|DisplayName=|AiOps MCP Server",
                "failure|AiOpsMcp|reset=|86400|actions=|restart/60000/restart/60000/restart/60000",
                $@"config|AiOpsMcp|binPath=|{path}|obj=|CONTOSO\gMSA-AIOps$|start=|auto",
                "failure|AiOpsMcp|reset=|86400|actions=|restart/60000/restart/60000/restart/60000",
                "service: Running",
            ], output);
    }

    [Fact]
    public async Task A_package_folder_may_have_any_name()
        => Assert.Equal(["Running"], await RunAsync("AiOpsMcp",
            """
            Rename-Item $publish 'AiOpsMcp 1.2.0 [1]'
            $publish = "$sandbox\AiOpsMcp 1.2.0 [1]\"
            Install
            $global:status
            """));

    [Fact]
    public async Task An_upgrade_reads_a_configuration_without_a_byte_order_mark()
        // PowerShell 7 and most editors write it that way.
        => Assert.Equal(["True"], await RunAsync("AiOpsMcp",
            """
            $searchBase = 'OU=İstanbul Işık Sunucuları,DC=contoso,DC=local'
            Install
            Edit { param($config) $config | Add-Member Directory @{ DefaultSearchBase = $searchBase } }
            Install
            (Read-Config).Directory.DefaultSearchBase -ceq $searchBase
            """));

    [Theory]
    [InlineData("create", "Install", "")]
    [InlineData("config", "Install; Install", "Running")]
    public async Task A_service_that_could_not_be_set_up_is_reported(string verb, string steps, string statusBefore)
        => Assert.Equal([$"sc.exe {verb} failed with exit code 1057", $"before: {statusBefore}, after: Stopped"], await RunAsync("AiOpsMcp",
            $$"""
            $before = ''
            $env:SC_REFUSES = '{{verb}}'
            try { {{steps.Replace("; ", "; $before = $global:status; ")}} } catch { [regex]::Match($_, '^sc\.exe \w+ failed with exit code \d+').Value }
            "before: $before, after: $global:status"
            """));

    [Fact]
    public async Task An_upgrade_that_cannot_take_a_rollback_copy_leaves_the_service_running()
        => Assert.Equal(["stopped by the error", "Running"], await RunAsync("AiOpsMcp",
            """
            Install
            function robocopy { $global:LASTEXITCODE = 16 }
            try { Install } catch { 'stopped by the error' }
            $global:status
            """));

    [Fact]
    public async Task A_copy_that_fails_into_a_new_folder_leaves_the_earlier_installation_running()
        => Assert.Equal(["stopped by the error", "Running"], await RunAsync("AiOpsMcp",
            """
            Install
            function robocopy { $global:LASTEXITCODE = 16 }
            try { Install @{ InstallDir = "$sandbox\elsewhere" } } catch { 'stopped by the error' }
            $global:status
            """));

    [Fact]
    public async Task An_error_that_leaves_a_service_stopped_which_ran_before_says_so()
        => Assert.Equal(["Stopped", "1 warning"], await RunAsync("AiOpsMcp",
            """
            Install
            function icacls { $global:LASTEXITCODE = 1332 }
            try { Install } catch { }
            $global:status
            "$(@(Get-Content "$sandbox\install.log" | Select-String 'AiOpsMcp ran before and is stopped now').Count) warning"
            """));

    [Theory]
    // Windows PowerShell 5.1 does not read these two, the service does.
    [InlineData("{ \"Mcp\": { \"AllowedClientIps\": [ \"192.0.2.21\" ], }, }")]
    [InlineData("// comment\r\n{ }")]
    [InlineData("")]
    // Not UTF-8, and nothing says which code page it is.
    [InlineData("{ \"Directory\": { \"DefaultSearchBase\": \"OU=\u00fc\" } }")]
    public async Task A_configuration_that_cannot_be_read_stops_the_upgrade_before_it_changes_anything(string config)
        => Assert.Equal(["nothing was changed", "Running", "True", "True"], await RunAsync("AiOpsMcp",
            $$"""
            Install
            $bytes = [System.Text.Encoding]::GetEncoding(1254).GetBytes('{{config}}')
            [System.IO.File]::WriteAllBytes($configPath, $bytes)
            Set-Content "$publish\AiOps.Mcp.exe" 'the next version'
            try { Install } catch { [regex]::Match($_, 'nothing was changed').Value }
            $global:status
            [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($configPath)) -eq [Convert]::ToBase64String($bytes)
            (Get-Content "$installDir\AiOps.Mcp.exe") -eq 'not a program'
            """));

    [Fact]
    public async Task An_upgrade_checks_the_port_the_service_listens_on()
        => Assert.Equal(["http://127.0.0.1:5200/", "http://127.0.0.1:5200/"], await RunAsync("AiOpsMcp",
            """
            function Invoke-WebRequest { param($Uri) [void]$global:asked.Add($Uri); [pscustomobject]@{ StatusCode = 200; Content = 'AiOps.Mcp' } }
            $global:asked = New-Object System.Collections.ArrayList
            Install @{ Port = 5200 }
            Install
            $global:asked
            """));

    [Theory]
    [InlineData("$config.Mcp.AllowedClientIps = @()")]
    [InlineData("$config.Mcp.AllowedClientIps = $null")]
    [InlineData("$config.PSObject.Properties.Remove('Mcp')")]
    public async Task An_upgrade_warns_when_every_client_is_allowed(string change)
        => Assert.Equal(["1 warning"], await RunAsync("AiOpsMcp",
            $$"""
            Install
            Edit { param($config) {{change}} }
            Install
            "$(@(Get-Content "$sandbox\install.log" | Select-String 'AllowedClientIps is empty').Count) warning"
            """));

    [Theory]
    [InlineData(@"C:\")]
    [InlineData("C:")]
    [InlineData(@"\\localhost\C$\")]
    public async Task The_root_of_a_drive_is_no_install_folder(string folder)
        // Everything in the install folder that is not part of the package is deleted.
        => Assert.Equal(["InstallDir must be a folder of its own"], await RunAsync("AiOpsMcp",
            $$"""
            function robocopy { throw 'robocopy was started' }
            try { Install @{ InstallDir = '{{folder}}' } } catch { [regex]::Match($_, '^InstallDir must be a folder of its own|robocopy was started').Value }
            """));

    [Fact]
    public async Task A_package_at_the_root_of_a_drive_is_taken_from_there()
        // "C:" alone would be the current folder of that drive.
        => Assert.Equal([@"C:\"], await RunAsync("AiOpsMcp",
            """
            function robocopy { $args[0]; $global:source = $args[0]; $global:LASTEXITCODE = 1 }
            $publish = 'C:\'
            Install
            $global:source
            """));

    /// <summary>Runs the steps and returns the lines they print.</summary>
    private async Task<string[]> RunAsync(string installFolder, string steps)
    {
        var (exitCode, output, errors) = await WindowsPowerShellProcess.RunAsync(
            $$"""
            $ErrorActionPreference = 'Stop'
            [System.Threading.Thread]::CurrentThread.CurrentCulture = 'tr-TR'
            $sandbox    = '{{_sandbox}}'
            $installDir = "$sandbox\" + '{{CodeGeneration.EscapeSingleQuotedStringContent(installFolder)}}'
            $publish    = "$sandbox\publish"
            $null = New-Item -ItemType Directory $publish, "$sandbox\bin", "$sandbox\temp"
            Set-Content "$publish\AiOps.Mcp.exe" 'not a program'
            $env:TEMP = "$sandbox\temp"
            $env:PATH = "$sandbox\bin;$env:PATH"
            $env:SC_LOG = "$sandbox\sc.log"
            Add-Type -OutputType ConsoleApplication -OutputAssembly "$sandbox\bin\sc.exe" -TypeDefinition @'
            using System; using System.IO;
            public static class Program
            {
                public static int Main(string[] args)
                {
                    File.AppendAllText(Environment.GetEnvironmentVariable("SC_LOG"), string.Join("|", args) + "\r\n");
                    return args[0] == Environment.GetEnvironmentVariable("SC_REFUSES") ? 1057 : 0;
                }
            }
            '@

            $global:status = 'Stopped'
            function Get-Service {
                [CmdletBinding()] param($Name)
                if (Test-Path "$sandbox\sc.log") {
                    [pscustomobject]@{ Status = $global:status } | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value { param($status, $timeout) } -PassThru
                }
            }
            function Stop-Service  { param($Name, [switch]$Force) $global:status = 'Stopped' }
            function Start-Service { [CmdletBinding()] param($Name) $global:status = 'Running' }
            function Get-Process   { [CmdletBinding()] param($Name) }
            function Start-Sleep   { param($Seconds) }
            function icacls        { $global:LASTEXITCODE = 0 }
            function Invoke-WebRequest { [pscustomobject]@{ StatusCode = 200; Content = 'AiOps.Mcp' } }

            function Install($more = @{}) {
                $parameters = @{ InstallDir = $installDir }
                # Only the first time: an upgrade keeps what it is not told.
                if (-not (Test-Path "$sandbox\sc.log")) { $parameters.AllowedClientIps = '192.0.2.21' }
                foreach ($name in $more.Keys) { $parameters[$name] = $more[$name] }
                & '{{RepoFile("deploy/Install-AiOpsMcp.ps1")}}' -PublishDir $publish -ServiceAccount 'CONTOSO\gMSA-AIOps$' -SqlServer 'sql01.contoso.local' -Servers 'web01.contoso.local' @parameters *>> "$sandbox\install.log"
            }
            $configPath = $installDir.TrimEnd('\') + '\appsettings.Production.json'
            function Read-Config { [System.IO.File]::ReadAllText($configPath) | ConvertFrom-Json }
            function Edit($change) {
                $config = Read-Config
                & $change $config
                [System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 6))
            }

            {{steps}}
            """);

        Assert.True(exitCode == 0 && errors.Length == 0, output + errors);
        return output.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    }

    private static string RepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
            dir = dir.Parent;
        return Path.GetFullPath(Path.Combine(dir?.FullName ?? throw new FileNotFoundException(relativePath), relativePath));
    }
}
