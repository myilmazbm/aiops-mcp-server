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
    public async Task An_upgrade_asks_where_the_service_listens()
        => Assert.Equal(
            [
                "http://127.0.0.1:5200/", "http://127.0.0.1:5200/",
                // Only an address: with a name the service listens everywhere.
                "http://192.0.2.7:5201/", "http://[2001:db8::7]:5202/", "http://127.0.0.1:5203/", "http://127.0.0.1:5204/", "http://127.0.0.1:5205/",
            ], await RunAsync("AiOpsMcp",
            """
            function Invoke-WebRequest { param($Uri) [void]$global:asked.Add($Uri); [pscustomobject]@{ StatusCode = 200; Content = 'AiOps.Mcp' } }
            $global:asked = New-Object System.Collections.ArrayList
            Install @{ Port = 5200 }
            Install
            foreach ($urls in 'http://192.0.2.7:5201', 'http://[2001:db8::7]:5202', 'http://*:5203', 'http://[::]:5204', 'http://mcp01.contoso.local:5205') {
                Edit { param($config) $config.Urls = $urls }
                Install
            }
            $global:asked
            """));

    [Fact]
    public async Task The_last_check_does_not_ask_a_proxy()
        => Assert.Equal(["direct", "proxy kept"], await RunAsync("AiOpsMcp",
            """
            function Invoke-WebRequest {
                $global:via = if ([System.Net.WebRequest]::DefaultWebProxy) { 'proxy' } else { 'direct' }
                [pscustomobject]@{ StatusCode = 200; Content = 'AiOps.Mcp' }
            }
            $proxy = New-Object System.Net.WebProxy 'http://192.0.2.1:8080'
            [System.Net.WebRequest]::DefaultWebProxy = $proxy
            Install
            $global:via
            if ([object]::ReferenceEquals([System.Net.WebRequest]::DefaultWebProxy, $proxy)) { 'proxy kept' }
            """));

    [Fact]
    public async Task A_service_that_refuses_this_host_is_healthy()
        => Assert.Equal(["Running", "1 note"], await RunAsync("AiOpsMcp",
            """
            function Invoke-WebRequest { throw (New-Object Exception 'refused' | Add-Member Response ([pscustomobject]@{ StatusCode = 403 }) -PassThru) }
            Install
            Edit { param($config) $config.Urls = 'http://192.0.2.7:5100' }
            Install
            $global:status
            "$(@(Get-Content "$sandbox\install.log" | Select-String '403: 192.0.2.7 is not in').Count) note"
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
            function Test-Path { $args[1] -eq 'C:\AiOps.Mcp.exe' -or (Microsoft.PowerShell.Management\Test-Path @args) }
            $publish = 'C:\'
            Install
            $global:source
            """));

    [Fact]
    public async Task Ordinary_users_cannot_put_a_file_next_to_the_program()
        // C:\ lets every user create files in the folders below it, and the service would load a DLL from there.
        => Assert.Equal(
            [
                "True for ",
                "True for \\runtimes",
                "True for \\runtimes\\a.dll",
                "S-1-5-19: ReadAndExecute, Synchronize", "S-1-5-19: Modify, Synchronize",
                "planted: False",
                "0 warnings",
            ], await RunAsync(@"drive\AiOpsMcp",
            """
            Remove-Item function:icacls
            $null = New-Item -ItemType Directory "$sandbox\drive", "$publish\runtimes"
            Set-Content "$publish\runtimes\a.dll" 'library'
            icacls "$sandbox\drive" /grant '*S-1-5-32-545:(OI)(CI)RX' '*S-1-5-32-545:(CI)(AD)' '*S-1-5-32-545:(CI)(IO)(WD)' /Q | Out-Null
            # Without elevation the test itself is not an administrator and would lose its access.
            $null = New-Item -ItemType Directory $installDir
            icacls $installDir /grant "*$([System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value):(OI)(CI)F" /Q | Out-Null
            Copy-Item "$publish\*" $installDir -Recurse
            Set-Content "$installDir\bcrypt.dll" 'planted'

            $sidType = [System.Security.Principal.SecurityIdentifier]
            Install @{ ServiceAccount = (New-Object $sidType 'S-1-5-19').Translate([System.Security.Principal.NTAccount]).Value }

            function Rules($folder) { (Get-Acl "$installDir$folder").GetAccessRules($true, $true, $sidType) }
            foreach ($folder in '', '\runtimes', '\runtimes\a.dll') {
                "$(@(Rules $folder | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-32-545' }).Count -eq 0) for $folder"
            }
            foreach ($folder in '', '\logs') { Rules $folder | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-19' -and -not $_.IsInherited } | ForEach-Object { "S-1-5-19: $($_.FileSystemRights)" } }
            "planted: $(Test-Path "$installDir\bcrypt.dll")"
            "$(@(Get-Content "$sandbox\install.log" | Select-String 'ordinary users').Count) warnings"
            """));

    [Fact]
    public async Task A_grant_to_ordinary_users_that_an_administrator_added_is_kept_and_reported()
        => Assert.Equal(["kept", "1 warning", "Running"], await RunAsync("AiOpsMcp",
            """
            Install
            icacls.exe $installDir /grant '*S-1-5-32-545:(OI)(CI)M' /Q | Out-Null
            Install
            if (icacls.exe $installDir | Select-String '\(OI\)\(CI\)\(M\)') { 'kept' }
            "$(@(Get-Content "$sandbox\install.log" | Select-String 'ordinary users').Count) warning"
            $global:status
            """));

    [Fact]
    public async Task A_folder_prepared_by_somebody_else_is_refused_before_anything_changes()
        // Its owner can change the permissions back, and an existing configuration is kept.
        => Assert.Equal(Enumerable.Repeat("belongs to somebody else, Nothing was changed, Running, not a program", 3), await RunAsync("AiOpsMcp",
            """
            Install
            Set-Content "$publish\AiOps.Mcp.exe" 'the next version'
            function Get-Acl {
                param($LiteralPath)
                if ($LiteralPath -ne $foreign) { return Microsoft.PowerShell.Security\Get-Acl -LiteralPath $LiteralPath }
                $acl = New-Object System.Security.AccessControl.DirectorySecurity
                $acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-19'))
                $acl
            }
            foreach ($foreign in $installDir, "$installDir\AiOps.Mcp.exe", $configPath) {
                try { Install; $answer = 'installed' }
                catch { $answer = if ("$_".StartsWith("$foreign belongs to ")) { 'belongs to somebody else' } else { "$_" }; $answer += ', ' + [regex]::Match($_, 'Nothing was changed').Value }
                "$answer, $global:status, $(Get-Content "$installDir\AiOps.Mcp.exe")"
            }
            """));

    [Fact]
    public async Task A_folder_with_something_else_in_it_is_refused()
        // Everything in the install folder that is not part of the package is deleted.
        => Assert.Equal(["holds something else", "data", "service: False", "Running", "log"], await RunAsync("Apps",
            """
            $null = New-Item -ItemType Directory "$installDir\Payroll", "$installDir\logs"
            Set-Content "$installDir\Payroll\data.db" 'data'
            Set-Content "$installDir\logs\aiops-mcp-1.log" 'log'
            try { Install } catch { [regex]::Match($_, 'holds something else').Value }
            Get-Content "$installDir\Payroll\data.db"
            "service: $(Test-Path "$sandbox\sc.log")"

            # Logs of an earlier installation are kept anyway.
            Remove-Item "$installDir\Payroll" -Recurse
            Install
            $global:status
            Get-Content "$installDir\logs\aiops-mcp-1.log"
            """));

    [Fact]
    public async Task An_upgrade_from_a_folder_without_the_program_keeps_the_installation()
        => Assert.Equal(["does not contain AiOps.Mcp.exe", "Nothing was changed", "Running", "not a program"], await RunAsync("AiOpsMcp",
            """
            Install
            $null = New-Item -ItemType Directory "$sandbox\package"
            Move-Item $publish "$sandbox\package"
            $publish = "$sandbox\package"
            try { Install } catch { [regex]::Matches($_, 'does not contain AiOps\.Mcp\.exe|Nothing was changed') | ForEach-Object { $_.Value } }
            $global:status
            Get-Content "$installDir\AiOps.Mcp.exe"
            """));

    [Fact]
    public async Task A_package_extracted_into_the_install_folder_is_refused()
        => Assert.Equal(["is inside", "Nothing was changed", "0 rollback copies", "not a program", "Running"], await RunAsync("AiOpsMcp",
            """
            $null = New-Item -ItemType Directory $installDir
            Move-Item $publish $installDir
            $publish = "$installDir\publish".ToUpperInvariant()
            try { Install } catch { [regex]::Matches($_, 'is inside|Nothing was changed') | ForEach-Object { $_.Value } }
            "$(@(Get-ChildItem $env:TEMP -Filter AiOpsMcp-rollback-*).Count) rollback copies"
            Get-Content "$publish\AiOps.Mcp.exe"

            # The folder itself as the source changes only the settings.
            Move-Item "$publish\AiOps.Mcp.exe" $installDir
            $publish = $installDir
            Install
            $global:status
            """));

    [Fact]
    public async Task An_address_list_written_as_text_stops_the_upgrade_before_it_changes_anything()
        => Assert.Equal(
            [
                """Mcp:AllowedClientIps, "AllowedClientIps": [ "<address>", "<address>" ], Nothing was changed, Running, not a program""",
                """Alerts:AllowedSourceIps, "AllowedSourceIps": [ "<address>", "<address>" ], Nothing was changed, Running, not a program""",
                "installed, the next version, 192.0.2.7",
            ], await RunAsync("AiOpsMcp",
            """
            Install
            Set-Content "$publish\AiOps.Mcp.exe" 'the next version'
            foreach ($setting in 'Mcp:AllowedClientIps', 'Alerts:AllowedSourceIps') {
                $section, $name = $setting -split ':'
                Edit { param($config) $config.$section.$name = '192.0.2.7' }
                $expected = '^{0}|"{1}": \[.*?\]|Nothing was changed' -f $setting, $name
                try { Install; 'installed' } catch { "$([regex]::Matches($_, $expected).Value -join ', '), $global:status, $(Get-Content "$installDir\AiOps.Mcp.exe")" }
                Edit { param($config) $config.$section.$name = @('192.0.2.7') }
            }

            # An address passed to the installer replaces the text, as before.
            Edit { param($config) $config.Mcp.AllowedClientIps = '192.0.2.21'; $config.Alerts.AllowedSourceIps = '' }
            Install @{ AllowedClientIps = '192.0.2.7' }
            $clients = (Read-Config).Mcp.AllowedClientIps
            "installed, $(Get-Content "$installDir\AiOps.Mcp.exe"), $(if ($clients -is [array]) { $clients })"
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
                $parameters = @{ InstallDir = $installDir; ServiceAccount = 'CONTOSO\gMSA-AIOps$' }
                # Only the first time: an upgrade keeps what it is not told.
                if (-not (Test-Path "$sandbox\sc.log")) { $parameters.AllowedClientIps = '192.0.2.21' }
                foreach ($name in $more.Keys) { $parameters[$name] = $more[$name] }
                & '{{RepoFile("deploy/Install-AiOpsMcp.ps1")}}' -PublishDir $publish -SqlServer 'sql01.contoso.local' -Servers 'web01.contoso.local' @parameters *>> "$sandbox\install.log"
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
