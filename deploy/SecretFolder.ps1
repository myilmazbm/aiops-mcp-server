# Functions for the folder that holds the API tokens, the SSH key and the known-hosts file of the
# MCP host. Dot-sourced by Set-AiOpsSecret.ps1, New-AiOpsSshKey.ps1 and Test-AiOpsPrerequisites.ps1;
# running it alone does nothing.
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

# Can an ordinary user replace this file, or a file in this folder? Returns the reason, or $null.
# Looks at the path itself and at the folders above it, up to ProgramData or the drive.
function Get-SecretPathProblem {
    param([Parameter(Mandatory = $true)] [string]$Path)
    $trusted = @(
        'S-1-5-18', 'S-1-5-32-544'
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'   # TrustedInstaller
        [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    )
    # Everyone, INTERACTIVE, Authenticated Users, Users, Domain Users
    $everybody = '^(S-1-1-0|S-1-5-4|S-1-5-11|S-1-5-32-545|S-1-5-21-[\d-]+-513)$'
    # Delete, delete children, change permissions, take ownership, generic all and generic write.
    $replace = 0x10000 -bor 0x40 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
    $write   = $replace -bor 0x2 -bor 0x4                    # write or create, append or create folder

    $current = $Path.TrimEnd('\')
    $strict  = $true
    while ($current -and (Split-Path -Parent $current) -and $current -ne $env:ProgramData) {
        try { $acl = Get-Acl -LiteralPath $current -ErrorAction Stop } catch { return "the permissions of $current cannot be read: $($_.Exception.Message)" }
        $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
        if ($trusted -notcontains $owner) {
            try { $owner = $acl.GetOwner([System.Security.Principal.NTAccount]).Value } catch { Write-Verbose "No name for $owner." }
            return "$current belongs to $owner, who can change what is in it"
        }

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
