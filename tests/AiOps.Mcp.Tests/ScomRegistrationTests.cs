using System.Management.Automation.Language;

namespace AiOps.Mcp.Tests;

/// <summary>
/// The registration of the SCOM endpoint has to give access to exactly the principal it was called
/// with, and has to work on a server whose existing registration is damaged. The real script runs
/// here against a sandbox; only the commands that would touch this machine are replaced.
/// </summary>
public sealed class ScomRegistrationTests : IDisposable
{
    private const string Principal = @"CONTOSO\gMSA-AIOps$";

    private readonly string _sandbox = System.IO.Directory.CreateTempSubdirectory("aiops-scom-").FullName;

    public void Dispose() => System.IO.Directory.Delete(_sandbox, recursive: true);

    [Theory]
    [InlineData(Principal)]
    [InlineData(@"CONTOSO\İzleme Işığı Grubu")]
    [InlineData(@"CONTOSO\O'Brien Team")]
    // PowerShell ends a single-quoted string at a typographic apostrophe too.
    [InlineData("CONTOSO\\O\u2019Brien\u2019\u2019s Team")]
    // "$&" stands for the matched text in the new text of -replace.
    [InlineData(@"CONTOSO\R$&D")]
    public async Task Only_the_given_principal_gets_the_role(string principal)
        => Assert.Equal("registered", await RunAsync("Register", principal));

    [Theory]
    [InlineData("")]
    [InlineData("[System.IO.File]::WriteAllText($registered, '')")]
    [InlineData("[System.IO.File]::WriteAllText($registered, [System.IO.File]::ReadAllText($registered).Substring(0, 500))")]
    [InlineData("Remove-Item $registered")]
    public async Task Registering_again_replaces_the_registration_whatever_its_state(string damage)
        => Assert.Equal("registered", await RunAsync($"Register; {damage}; Register"));

    [Theory]
    [InlineData("$folders[$transcripts].Owner = 'S-1-5-18'")]
    // Some servers let an administrator own what he creates. The account that runs the script, and
    // the one that registered an endpoint here before and therefore owns the module folder too.
    [InlineData("$folders[$parent].Owner = $folders[$transcripts].Owner = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value")]
    [InlineData("$folders[$module] = New-Folder $somebody; $folders[$parent].Owner = $folders[$transcripts].Owner = $somebody")]
    public async Task Registering_again_takes_over_the_transcript_folder_of_an_administrator(string owner)
        => Assert.Equal("registered", await RunAsync($"Register; {owner}; Register; if ($folders[$transcripts].Owner -ne $administrators) {{ throw 'the owner is still another account' }}"));

    [Theory]
    // C:\ProgramData lets every local user create a folder, or a link to one of his own.
    [InlineData("$folders[$parent].Owner = $somebody")]
    [InlineData("$folders[$transcripts].Owner = $somebody")]
    [InlineData("$folders[$parent].Attributes = 'Directory, ReparsePoint'")]
    [InlineData("$folders[$transcripts].Attributes = 'Directory, ReparsePoint'")]
    [InlineData("$folders[$transcripts].PSIsContainer = $false")]
    public async Task A_refused_registration_leaves_the_working_endpoint_alone(string reason)
        => Assert.Equal("registered", await RunAsync(
            $"Register; {reason}; $global:changed = $false; try {{ Register; throw 'registered' }} catch {{ if (\"$_\" -notlike '*the endpoint was not changed*') {{ throw }} }}; if ($global:changed) {{ throw 'the endpoint was changed' }}"));

    /// <summary>Runs the steps, then reports whether the registered file grants the role to the principal alone.</summary>
    private async Task<string> RunAsync(string steps, string principal = Principal)
    {
        var (exitCode, output, errors) = await WindowsPowerShellProcess.RunAsync(
            $$"""
            $ErrorActionPreference = 'Stop'
            [System.Threading.Thread]::CurrentThread.CurrentCulture = 'tr-TR'
            $sandbox     = '{{_sandbox}}'
            $principal   = '{{CodeGeneration.EscapeSingleQuotedStringContent(principal)}}'
            $registered  = "$sandbox\SessionConfig\AIOpsScomReader.pssc"
            $env:ProgramFiles = "$sandbox\Program Files"
            $module      = "$env:ProgramFiles\WindowsPowerShell\Modules\AIOpsJea"
            $parent      = 'C:\ProgramData\AIOps'
            $transcripts = "$parent\Transcripts"
            # The administrator copies the folder to the server, under any name.
            $stage       = "$sandbox\scom[1]"
            $null = New-Item -ItemType Directory "$sandbox\SessionConfig", $stage
            Copy-Item '{{RepoFile("deploy/jea/scom/Register-AIOpsScomReader.ps1")}}', '{{RepoFile("deploy/jea/scom/AIOpsScomReader.psrc")}}', '{{RepoFile("deploy/jea/scom/AIOpsScomReader.pssc")}}' $stage

            function Get-Module { 'OperationsManager' }

            # Like the real cmdlets: a query evaluates the registered file, which ends in an error that
            # -ErrorAction does not silence when it is damaged. Registration starts with such a query, so it
            # cannot replace a damaged endpoint even with -Force, and keeps its own copy of the file.
            function Register-PSSessionConfiguration {
                param($Name, $Path, [switch]$Force)
                if ($global:endpoint) {
                    $null = Get-PSSessionConfiguration -Name $Name
                    if (-not $Force) { throw "$Name is already registered" }
                    Unregister-PSSessionConfiguration -Name $Name -Force
                }
                Copy-Item -LiteralPath $Path $registered
                $global:endpoint = $global:changed = $true
            }
            function Unregister-PSSessionConfiguration {
                param($Name, [switch]$Force)
                if (-not $global:endpoint) { throw "$Name is not registered" }
                Remove-Item $registered -ErrorAction Ignore
                $global:endpoint = $false
                $global:changed = $true
            }
            function Get-PSSessionConfiguration {
                [CmdletBinding()] param($Name)
                if (-not $global:endpoint) { Write-Error "No session configuration matches criteria '$Name'."; return }
                if (Test-Path $registered) {
                    try { $null = Invoke-Expression (Get-Content $registered -Raw) } catch { $PSCmdlet.ThrowTerminatingError($_) }
                }
                [pscustomobject]@{ Name = $Name }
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
                param([Parameter(Position = 0)] $Path, $LiteralPath)
                if ($folders.ContainsKey("$Path$LiteralPath")) { $true }
                elseif ($LiteralPath -eq 'WSMan:\localhost\Plugin\AIOpsScomReader') { [bool]$global:endpoint }
                else { Microsoft.PowerShell.Management\Test-Path @PSBoundParameters }
            }
            function Get-Item {
                param([Parameter(Position = 0)] $Path, $LiteralPath, [switch]$Force)
                if ($folders.ContainsKey("$LiteralPath")) { $folders["$LiteralPath"] } else { Microsoft.PowerShell.Management\Get-Item @PSBoundParameters }
            }
            # An access rule needs an account that exists; the principals here do not.
            function New-Object {
                param([Parameter(Position = 0)] $TypeName, [Parameter(Position = 1)] $ArgumentList)
                if ($TypeName -ne 'System.Security.Principal.NTAccount') { return Microsoft.PowerShell.Utility\New-Object @PSBoundParameters }
                [System.Security.Principal.SecurityIdentifier]'S-1-5-32-545'
            }

            function Register { $null = & "$stage\Register-AIOpsScomReader.ps1" -Principal $principal }

            {{steps}}
            $roles = (Invoke-Expression ([System.IO.File]::ReadAllText($registered))).RoleDefinitions
            if (-not (Test-Path "$env:ProgramFiles\WindowsPowerShell\Modules\AIOpsJea\RoleCapabilities\AIOpsScomReader.psrc")) { 'the role itself is missing' }
            elseif ($roles.Count -eq 1 -and @($roles.Keys)[0] -ceq $principal -and $roles[$principal].RoleCapabilities -eq 'AIOpsScomReader') { 'registered' }
            else { "the role went to: $($roles.Keys -join ', ')" }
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
