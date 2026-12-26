using System.Management.Automation.Language;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace AiOps.Mcp.Tests;

/// <summary>
/// The SCCM baseline has to notice every change of the endpoint, and nothing else: a change it
/// misses never reaches the fleet, and one it imagines re-registers the endpoint, which restarts
/// WinRM, on every server at every evaluation. The real register and discovery scripts run here
/// against a sandbox; only the commands that would touch this machine are replaced.
/// </summary>
public sealed class SccmBaselineTests : IDisposable
{
    private const string Principal = @"CONTOSO\gMSA-AIOps$";

    private readonly string _sandbox = System.IO.Directory.CreateTempSubdirectory("aiops-baseline-").FullName;

    public void Dispose() => System.IO.Directory.Delete(_sandbox, recursive: true);

    [Theory]
    [InlineData("$expectedPsrcHash", "deploy/jea/AIOpsReader.psrc")]
    [InlineData("$expectedPsscHash", "deploy/jea/AIOpsReader.pssc")]
    [InlineData("$expectedRegisterHash", "deploy/jea/Register-AIOpsReader.ps1")]
    public void The_discovery_script_embeds_the_hash_of_every_file_it_guards(string variable, string file)
    {
        // A stale constant is invisible until it is deployed: the change then never reaches the
        // fleet, or every server reports NonCompliant on every evaluation cycle forever.
        var embedded = Regex.Match(File.ReadAllText(RepoFile("deploy/sccm/Detect-AIOpsReader.ps1")),
            $@"^{Regex.Escape(variable)}\s*= '([0-9A-F]{{64}})'\r?$", RegexOptions.Multiline).Groups[1].Value;
        var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(RepoFile(file))));

        Assert.True(embedded == actual,
            $"{file} changed: set {variable} in deploy/sccm/Detect-AIOpsReader.ps1 to '{actual}' (it is '{embedded}').");
    }

    [Theory]
    [InlineData(Principal)]
    [InlineData(@"CONTOSO\İzleme Işığı Grubu")]
    [InlineData(@"CONTOSO\O'Brien Team")]
    // PowerShell ends a single-quoted string at a typographic apostrophe too.
    [InlineData("CONTOSO\\O\u2019Brien\u2019\u2019s Team")]
    public async Task A_server_the_current_scripts_registered_is_compliant(string principal)
        => Assert.Equal("Compliant", await DetectAsync("Register", principal));

    [Fact]
    public async Task The_folder_of_the_scripts_may_have_any_name()
        => Assert.Equal("Compliant", await DetectAsync(@"Rename-Item $stage 'jea[1]'; $stage = ""$sandbox\jea[1]""; Register"));

    [Fact]
    public async Task Registering_again_keeps_the_server_compliant()
        => Assert.Equal("Compliant", await DetectAsync("Register; Register"));

    [Theory]
    [InlineData("''")]
    [InlineData("([System.IO.File]::ReadAllText($registered).Substring(0, 500))")]
    public async Task Registering_again_repairs_a_registered_file_that_no_longer_parses(string content)
        => Assert.Equal("Compliant", await DetectAsync($"Register; [System.IO.File]::WriteAllText($registered, {content}); Register"));

    [Theory]
    [InlineData("AIOpsReader.psrc")]
    [InlineData("AIOpsReader.pssc")]
    [InlineData("Register-AIOpsReader.ps1")]
    public async Task A_server_registered_with_another_version_of_one_file_is_not_compliant(string file)
        => Assert.Equal("NonCompliant", await DetectAsync($@"Add-Content ""$stage\{file}"" '# another version'; Register"));

    [Theory]
    // Never registered.
    [InlineData("")]
    // Registered before the stamp existed.
    [InlineData(@"Register; Remove-Item ""$module\AIOpsReader.registered""")]
    [InlineData(@"Register; Remove-Item ""$module\RoleCapabilities\AIOpsReader.psrc""")]
    [InlineData("Register; Remove-Item $registered")]
    // The endpoint exists but was not registered from a configuration file.
    [InlineData("Register; $global:withoutFile = $true")]
    [InlineData("Register; Unregister-PSSessionConfiguration -Name AIOpsReader")]
    // The registered configuration was changed afterwards.
    [InlineData("Register; Edit $registered 'NoLanguage' 'FullLanguage'")]
    [InlineData(@"Register; Edit $registered ""    RoleDefinitions      = @{"" ""    RoleDefinitions      = @{`n        'CONTOSO\Everybody' = @{ RoleCapabilities = 'AIOpsReader' }""")]
    [InlineData(@"Register; Edit $registered ""    RoleDefinitions      = @{"" ""    RoleDefinitions      = @{`n        'CONTOSO\Everybody' = @{`n            RoleCapabilities = 'AIOpsReader'`n        }""")]
    [InlineData("Register; [System.IO.File]::WriteAllText($registered, '')")]
    // A later run stopped before it registered anything.
    [InlineData("Register; $global:invalidConfiguration = $true; try { Register } catch { }")]
    public async Task Anything_else_is_not_compliant(string steps)
        => Assert.Equal("NonCompliant", await DetectAsync(steps));

    [Theory]
    [InlineData("$folders[$transcripts].Owner = 'S-1-5-18'")]
    // Some servers let an administrator own what he creates. The account that runs the script, and
    // the one that registered an endpoint here before and therefore owns the module folder too.
    [InlineData("$folders[$parent].Owner = $folders[$transcripts].Owner = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value")]
    [InlineData("$folders[$module] = New-Folder $somebody; $folders[$parent].Owner = $folders[$transcripts].Owner = $somebody")]
    public async Task Registering_again_takes_over_the_transcript_folder_of_an_administrator(string owner)
        => Assert.Equal("Compliant", await DetectAsync($"Register; {owner}; Register; if ($folders[$transcripts].Owner -ne $administrators) {{ throw 'the owner is still another account' }}"));

    [Theory]
    // C:\ProgramData lets every local user create a folder, or a link to one of his own.
    [InlineData("$folders[$parent].Owner = $somebody")]
    [InlineData("$folders[$transcripts].Owner = $somebody")]
    [InlineData("$folders[$parent].Attributes = 'Directory, ReparsePoint'")]
    [InlineData("$folders[$transcripts].Attributes = 'Directory, ReparsePoint'")]
    [InlineData("$folders[$transcripts].PSIsContainer = $false")]
    // A typing error, or no domain controller that answers.
    [InlineData("$global:unknownPrincipal = $true")]
    public async Task A_refused_registration_leaves_the_working_endpoint_alone(string reason)
        => Assert.Equal("Compliant", await DetectAsync(
            $"Register; {reason}; $global:changed = $false; try {{ Register; throw 'registered' }} catch {{ if (\"$_\" -notlike '*the endpoint was not changed*') {{ throw }} }}; if ($global:changed) {{ throw 'the endpoint was changed' }}"));

    [Fact]
    public async Task A_domain_controller_is_compliant_and_never_registered()
        => Assert.Equal("Compliant", await DetectAsync(
            "$global:productType = 2; Register; if (Test-Path $module) { throw 'registered on a domain controller' }"));

    /// <summary>Runs the steps and then the discovery script, whose whole stdout is returned.</summary>
    private async Task<string> DetectAsync(string steps, string principal = Principal)
    {
        var (exitCode, output, errors) = await WindowsPowerShellProcess.RunAsync(
            $$"""
            $ErrorActionPreference = 'Stop'
            [System.Threading.Thread]::CurrentThread.CurrentCulture = 'tr-TR'      # as on much of the fleet
            $sandbox    = '{{_sandbox}}'
            $stage      = "$sandbox\stage"
            $registered = "$sandbox\SessionConfig\AIOpsReader.pssc"
            $env:ProgramFiles = "$sandbox\Program Files"
            $module     = "$env:ProgramFiles\WindowsPowerShell\Modules\AIOpsJea"
            $parent     = 'C:\ProgramData\AIOps'
            $transcripts = "$parent\Transcripts"
            $global:productType = 3
            $null = New-Item -ItemType Directory "$sandbox\SessionConfig", $stage
            Copy-Item '{{RepoFile("deploy/jea/AIOpsReader.psrc")}}', '{{RepoFile("deploy/jea/AIOpsReader.pssc")}}', '{{RepoFile("deploy/jea/Register-AIOpsReader.ps1")}}' $stage

            function Get-CimInstance { [pscustomobject]@{ ProductType = $global:productType } }

            # Like the real cmdlets: registration copies the file, and a query evaluates the copy, which
            # ends in an error that -ErrorAction does not silence when it is damaged, and returns its path.
            function Register-PSSessionConfiguration { param($Name, $Path, [switch]$Force) Copy-Item -LiteralPath $Path $registered; $global:endpoint = $global:changed = $true }
            function Unregister-PSSessionConfiguration { param($Name, [switch]$Force) Remove-Item $registered; $global:endpoint = $false; $global:changed = $true }
            function Get-PSSessionConfiguration {
                [CmdletBinding()] param($Name)
                if (-not $global:endpoint) { Write-Error "No session configuration matches criteria '$Name'."; return }
                if (Test-Path $registered) {
                    try { $null = Invoke-Expression (Get-Content $registered -Raw) } catch { $PSCmdlet.ThrowTerminatingError($_) }
                }
                if ($global:withoutFile) { [pscustomobject]@{ Name = $Name } } else { [pscustomobject]@{ Name = $Name; ConfigFilePath = $registered } }
            }
            function Test-PSSessionConfigurationFile {
                param($Path)
                -not $global:invalidConfiguration -and (Microsoft.PowerShell.Core\Test-PSSessionConfigurationFile -Path $Path)
            }

            # The transcript folder and its parent have fixed paths outside the sandbox: pretend they are
            # there. The endpoint is looked up on the WSMan: drive.
            function New-Folder($owner) {
                [pscustomobject]@{ PSIsContainer = $true; Attributes = [System.IO.FileAttributes]::Directory; Owner = $owner } |
                    Add-Member -PassThru -MemberType ScriptMethod -Name GetAccessControl -Value {
                        $acl = [System.Security.AccessControl.DirectorySecurity]::new()
                        $acl.SetOwner([System.Security.Principal.SecurityIdentifier]$this.Owner)
                        $acl
                    } |
                    Add-Member -PassThru -MemberType ScriptMethod -Name SetAccessControl -Value {
                        param($acl)
                        $this.Owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
                    }
            }
            $administrators = 'S-1-5-32-544'
            $somebody       = 'S-1-5-21-1-2-3-1001'
            $folders        = @{ $parent = New-Folder $administrators; $transcripts = New-Folder $administrators }
            function Test-Path {
                param([Parameter(Position = 0)] $Path, $LiteralPath, $PathType)
                if ($folders.ContainsKey("$Path$LiteralPath")) { $true }
                elseif ($LiteralPath -eq 'WSMan:\localhost\Plugin\AIOpsReader') { [bool]$global:endpoint }
                else { Microsoft.PowerShell.Management\Test-Path @PSBoundParameters }
            }
            function Get-Item {
                param([Parameter(Position = 0)] $Path, $LiteralPath, [switch]$Force)
                if ($folders.ContainsKey("$LiteralPath")) { $folders["$LiteralPath"] } else { Microsoft.PowerShell.Management\Get-Item @PSBoundParameters }
            }
            # The principals here do not exist, and a name must not be looked up on the network.
            function New-Object {
                param([Parameter(Position = 0)] $TypeName, [Parameter(Position = 1)] $ArgumentList)
                if ($TypeName -ne 'System.Security.Principal.NTAccount') { return Microsoft.PowerShell.Utility\New-Object @PSBoundParameters }
                if ($global:unknownPrincipal) { [pscustomobject]@{} | Add-Member -PassThru -MemberType ScriptMethod -Name Translate -Value { throw 'no such account' } }
                else { [System.Security.Principal.SecurityIdentifier]'S-1-5-32-545' }
            }

            function Register { $null = & "$stage\Register-AIOpsReader.ps1" -Principal '{{CodeGeneration.EscapeSingleQuotedStringContent(principal)}}' -WarningAction SilentlyContinue }
            function Edit($file, $old, $new) {
                $text = [System.IO.File]::ReadAllText($file)
                if (-not $text.Contains($old)) { throw "'$old' is not in $file" }
                [System.IO.File]::WriteAllText($file, $text.Replace($old, $new))
            }

            {{steps}}
            # In a try block, which turns every terminating error in the script into the end of it: how the
            # SCCM client calls the script is not known, and a value has to come out either way.
            try { & '{{RepoFile("deploy/sccm/Detect-AIOpsReader.ps1")}}' } catch { "ended without a value: $_" }
            """);

        Assert.True(exitCode == 0 && errors.Length == 0, output + errors);
        return output.TrimEnd('\r', '\n');
    }

    private static string RepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
            dir = dir.Parent;
        return Path.GetFullPath(Path.Combine(dir?.FullName ?? throw new FileNotFoundException(relativePath), relativePath));
    }
}
