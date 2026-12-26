# Functions for the folder that holds the API tokens, the SSH key and the known-hosts file of the
# MCP host, and for the install folder. Dot-sourced by Set-AiOpsSecret.ps1, New-AiOpsSshKey.ps1,
# Install-AiOpsMcp.ps1 and Test-AiOpsPrerequisites.ps1; running it alone does nothing.
#
# Ordinary users may create folders in C:\ProgramData and stay in control of what they create. Whoever
# created AiOpsMcp\secrets before the administrator did could later swap the known-hosts file or
# the token. An existing folder is therefore checked, never trusted, and never changed.

function Resolve-ServiceAccount {
    param([Parameter(Mandatory = $true)] [string]$Name)
    try {
        (New-Object System.Security.Principal.NTAccount($Name)).Translate([System.Security.Principal.SecurityIdentifier])
    } catch {
        throw "The account '$Name' could not be resolved. Use 'DOMAIN\name`$' for a gMSA."
    }
}

# Fills an empty security descriptor: SYSTEM and Administrators full control, the service account
# read, nobody else, nothing inherited, owned by Administrators.
function Set-SecretAcl {
    param([Parameter(Mandatory = $true)] $Acl, [Parameter(Mandatory = $true)] $ServiceSid)
    $inherit = 'None'
    $read    = 'Read'
    if ($Acl -is [System.Security.AccessControl.DirectorySecurity]) {
        $inherit = 'ContainerInherit, ObjectInherit'
        $read    = 'ReadAndExecute'
    }
    $system = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
    $admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $Acl.SetOwner($admins)
    $Acl.SetAccessRuleProtection($true, $false)
    foreach ($grant in @(@($system, 'FullControl'), @($admins, 'FullControl'), @($ServiceSid, $read))) {
        $Acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($grant[0], $grant[1], $inherit, 'None', 'Allow')))
    }
}

# The owner of a file or folder can always change its permissions. Returns the name of an owner other
# than SYSTEM, Administrators, TrustedInstaller and the caller, or $null.
function Get-ForeignOwner {
    param([Parameter(Mandatory = $true)] $Acl)
    $trusted = @(
        'S-1-5-18', 'S-1-5-32-544'
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'   # TrustedInstaller
        [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    )
    $owner = $Acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($trusted -contains $owner) { return $null }
    try { return $Acl.GetOwner([System.Security.Principal.NTAccount]).Value } catch { return $owner }
}

# Can an ordinary user replace this file, or a file in this folder? Returns the reason, or $null.
# Looks at the path itself and at the folders above it, up to ProgramData or the drive.
function Get-SecretPathProblem {
    param([Parameter(Mandatory = $true)] [string]$Path)
    # Everyone, INTERACTIVE, Authenticated Users, Users, Domain Users
    $everybody = '^(S-1-1-0|S-1-5-4|S-1-5-11|S-1-5-32-545|S-1-5-21-[\d-]+-513)$'
    # Delete, delete children, change permissions, take ownership, generic all and generic write.
    $replace = 0x10000 -bor 0x40 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
    $write   = $replace -bor 0x2 -bor 0x4                    # write or create, append or create folder

    $current = $Path.TrimEnd('\')
    $strict  = $true
    while ($current -and (Split-Path -Parent $current) -and $current -ne $env:ProgramData) {
        try { $acl = Get-Acl -LiteralPath $current -ErrorAction Stop } catch { return "the permissions of $current cannot be read: $($_.Exception.Message)" }
        $owner = Get-ForeignOwner $acl
        if ($owner) { return "$current belongs to $owner, who can change what is in it" }

        $forbidden = $replace
        if ($strict) { $forbidden = $write }
        foreach ($rule in $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -match $everybody -and
                -not ($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) -and
                ([int]$rule.FileSystemRights -band $forbidden)) {
                return "ordinary users ($($rule.IdentityReference.Value)) can write to $current"
            }
        }
        # Creating something next to the folder is harmless; in the folder of the file it is not.
        $strict  = $strict -and (Test-Path -LiteralPath $current -PathType Leaf)
        $current = Split-Path -Parent $current
    }
    if ($strict) { return "it needs a folder of its own below $current" }
    return $null
}

# Creates the folder with its final ACL, or throws when an existing one cannot be trusted.
function Initialize-SecretFolder {
    param(
        [Parameter(Mandatory = $true)] [string]$Path,
        [Parameter(Mandatory = $true)] [string]$ServiceAccount
    )
    $caller = New-Object System.Security.Principal.WindowsPrincipal([System.Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $caller.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script elevated ("Run as administrator").'
    }
    $serviceSid = Resolve-ServiceAccount $ServiceAccount
    if (-not (Test-Path -LiteralPath $Path)) {
        $acl = New-Object System.Security.AccessControl.DirectorySecurity
        Set-SecretAcl -Acl $acl -ServiceSid $serviceSid
        # In one step, so that nobody can put a file into it before the ACL is there.
        if ($PSVersionTable.PSVersion.Major -ge 6) {
            [void][System.IO.FileSystemAclExtensions]::CreateDirectory($acl, $Path)
        } else {
            [void][System.IO.Directory]::CreateDirectory($Path, $acl)
        }
    }
    $problem = Get-SecretPathProblem -Path $Path
    if ($problem) {
        throw "$Path cannot hold secrets: $problem. Look at what is in it. If nothing in it is needed, remove the folder and run this again, which creates it with the right permissions; otherwise restrict it to SYSTEM, Administrators and the service account."
    }
}

# Why Install-AiOpsMcp.ps1 may not install into this folder, or $null. It mirrors the package into it,
# which deletes everything else there except the logs and the configuration.
function Get-InstallFolderProblem {
    param([Parameter(Mandatory = $true)] [string]$InstallDir, [string]$PublishDir)
    if (-not (Test-Path -LiteralPath $InstallDir -PathType Container)) { return $null }
    if ($PublishDir -and (Test-Path -LiteralPath $PublishDir)) {
        $package, $target = $PublishDir, $InstallDir |
            ForEach-Object { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($_).TrimEnd('\') }
        if ($package.StartsWith("$target\", [System.StringComparison]::OrdinalIgnoreCase)) {
            return "$package is inside $target, where the installer deletes everything before it copies. Extract the package somewhere else"
        }
    }
    try {
        $known = @((Join-Path $InstallDir 'AiOps.Mcp.exe'), (Join-Path $InstallDir 'appsettings.Production.json') |
            Where-Object { Test-Path -LiteralPath $_ })
        if (-not $known -and (Get-ChildItem -LiteralPath $InstallDir -Force -ErrorAction Stop | Where-Object { $_.Name -ne 'logs' })) {
            return "$InstallDir holds something else, and the installer deletes everything in its folder that is not part of the package. Give it a folder of its own, or empty this one if it is left over from a failed first install"
        }
        # Whoever prepared the folder before the administrator did could change its permissions back, and
        # an existing configuration names programs and addresses the service uses.
        foreach ($path in @($InstallDir) + $known) {
            $owner = Get-ForeignOwner (Get-Acl -LiteralPath $path -ErrorAction Stop)
            if ($owner) {
                return "$path belongs to $owner, who can change what is in it. Look through $InstallDir, above all appsettings.Production.json. If nothing in it is needed, delete the folder; otherwise run: icacls `"$InstallDir`" /setowner *S-1-5-32-544 /T; icacls `"$InstallDir`" /reset /T"
            }
        }
    } catch { return "$InstallDir cannot be read: $($_.Exception.Message)" }
    return $null
}
