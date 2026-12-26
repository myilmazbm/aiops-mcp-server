<#
.SYNOPSIS
    Registers the AIOpsScomReader JEA endpoint on the SCOM management server (one host
    only — not part of the fleet baseline). Idempotent. Windows PowerShell 5.1.

.PARAMETER Principal
    The MCP service identity, e.g. 'CONTOSO\gMSA-AIOps$'. It must also be a member of the
    SCOM "Read-Only Operators" user role (Operations Console → Administration → User Roles),
    because the session runs as the caller, not as a virtual account.

.EXAMPLE
    .\Register-AIOpsScomReader.ps1 -Principal 'CONTOSO\gMSA-AIOps$'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Principal
)

$ErrorActionPreference = 'Stop'

if (-not (Get-Module -ListAvailable OperationsManager)) {
    throw 'The OperationsManager module is not present; run this on the SCOM management server.'
}

$endpointName  = 'AIOpsScomReader'
$moduleName    = 'AIOpsJea'
$modulePath    = Join-Path $env:ProgramFiles "WindowsPowerShell\Modules\$moduleName"
$transcriptDir = 'C:\ProgramData\AIOps\Transcripts'
$scriptRoot    = Split-Path -Parent $MyInvocation.MyCommand.Path

# Transcript directory (mandatory for the session configuration).
# The ACL is set explicitly instead of inheriting from C:\ProgramData, whose default DACL
# grants BUILTIN\Users read access. JEA transcripts hold the full output of every command
# (alerts, discovered inventory, performance data), so inheriting that would let any local
# user on the management server read it. Inheritance is disabled; only SYSTEM and the local
# Administrators group keep full control.
# $Principal is granted Modify as well because this endpoint deliberately does NOT use a
# virtual account (RunAsVirtualAccount = $false, see the .pssc): the session runs as the
# connecting gMSA, which is not a local administrator here and would otherwise be unable to
# write its own transcript - JEA fails the session when transcription cannot be started.
# That grant goes to the MCP service identity itself, never to Users.
# Idempotent: the DACL is rewritten from scratch on every run.
# C:\ProgramData lets every local user create folders, and the owner of a folder can always change
# its ACL back. A folder that somebody else prepared, or a link to one, is therefore refused, not
# repaired: what is already in it would keep its own rights. Where Windows makes an administrator
# the personal owner of what he creates, two more owners are fine: the account running this
# script, and the owner of the module folder. Only an administrator can have created that one
# below Program Files, and an endpoint he registered must stay updatable by others.
$trustedOwners = @('S-1-5-18', 'S-1-5-32-544', [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
$ownerOnly     = [System.Security.AccessControl.AccessControlSections]::Owner
if (Test-Path -LiteralPath $modulePath) {
    $trustedOwners += (Get-Item -LiteralPath $modulePath -Force).GetAccessControl($ownerOnly).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
}
foreach ($dir in @((Split-Path -Parent $transcriptDir), $transcriptDir)) {
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    $item  = Get-Item -LiteralPath $dir -Force
    $owner = $item.GetAccessControl($ownerOnly).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if (-not $item.PSIsContainer -or ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or $trustedOwners -notcontains $owner) {
        throw "$dir is not a real folder owned by SYSTEM or Administrators (owner: $owner), so somebody else could read the transcripts. The endpoint was not changed. Inspect the folder, remove it with everything in it, then run this script again."
    }
}

$transcriptAcl = New-Object System.Security.AccessControl.DirectorySecurity
$transcriptAcl.SetAccessRuleProtection($true, $false)   # disable inheritance, drop inherited ACEs
$transcriptAcl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')))
$aclInherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
# Well-known SIDs, not names: localized (Turkish) Windows installations rename both groups.
foreach ($wellKnownSid in @('S-1-5-18', 'S-1-5-32-544')) {      # Local System, BUILTIN\Administrators
    $transcriptAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        (New-Object System.Security.Principal.SecurityIdentifier($wellKnownSid)),
        [System.Security.AccessControl.FileSystemRights]::FullControl,
        $aclInherit,
        [System.Security.AccessControl.PropagationFlags]::None,
        [System.Security.AccessControl.AccessControlType]::Allow)))
}
$transcriptAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
    (New-Object System.Security.Principal.NTAccount($Principal)),
    [System.Security.AccessControl.FileSystemRights]::Modify,
    $aclInherit,
    [System.Security.AccessControl.PropagationFlags]::None,
    [System.Security.AccessControl.AccessControlType]::Allow)))
(Get-Item -LiteralPath $transcriptDir -Force).SetAccessControl($transcriptAcl)

# Same module as the fleet role; a second role capability file alongside it.
$roleCapDir = Join-Path $modulePath 'RoleCapabilities'
if (-not (Test-Path $roleCapDir)) { New-Item -ItemType Directory -Path $roleCapDir -Force | Out-Null }
Copy-Item -LiteralPath (Join-Path $scriptRoot 'AIOpsScomReader.psrc') -Destination (Join-Path $roleCapDir 'AIOpsScomReader.psrc') -Force
if (-not (Test-Path (Join-Path $modulePath "$moduleName.psd1"))) {
    New-ModuleManifest -Path (Join-Path $modulePath "$moduleName.psd1") -ModuleVersion '1.0.0' -Description 'AIOps JEA role capabilities'
}

# The generated session configuration is written into the module directory under Program
# Files (writable by SYSTEM/Administrators only), not %TEMP% and not the transcript directory:
# the latter grants $Principal Modify, and whoever can rewrite this file between validation and
# registration decides who may connect and under which account the session runs.
# The name goes into a single-quoted string, which PowerShell also ends at a typographic apostrophe,
# and not through -replace, which reads a "$" in the new text as a reference.
$psscTemplate = Get-Content -LiteralPath (Join-Path $scriptRoot 'AIOpsScomReader.pssc') -Raw -Encoding UTF8
$psscContent  = $psscTemplate.Replace("'__AIOPS_PRINCIPAL__'", "'$([System.Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($Principal))'")
$psscPath     = Join-Path $modulePath 'AIOpsScomReader.generated.pssc'
if (Test-Path -LiteralPath $psscPath) { Remove-Item -LiteralPath $psscPath -Force }

try {
    Set-Content -Path $psscPath -Value $psscContent -Encoding UTF8
    if (-not (Test-PSSessionConfigurationFile -Path $psscPath)) { throw "Generated session configuration file is invalid: $psscPath" }

    # Not Get-PSSessionConfiguration: it evaluates the registered file, and for a damaged one it
    # ends this script whatever -ErrorAction says, so the endpoint could never be repaired.
    if (Test-Path -LiteralPath "WSMan:\localhost\Plugin\$endpointName") {
        Unregister-PSSessionConfiguration -Name $endpointName -Force
    }
    Register-PSSessionConfiguration -Name $endpointName -Path $psscPath -Force | Out-Null
} finally {
    # Registration keeps its own copy; the generated file is not needed afterwards.
    Remove-Item -LiteralPath $psscPath -Force -ErrorAction SilentlyContinue
}

Write-Output "JEA endpoint '$endpointName' registered for principal '$Principal'."
