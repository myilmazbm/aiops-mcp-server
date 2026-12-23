<#
.SYNOPSIS
    Creates the SSH key with which the AiOps MCP service signs in to Linux servers. Run elevated
    ON the MCP host.

.DESCRIPTION
    Writes an ed25519 key pair and prints the public key for install-aiops-reader.sh. The private
    key never leaves this host and is in no configuration file: Linux:IdentityFile only names it.

    The key has no passphrase, because a service cannot type one. What protects it is its ACL
    (SYSTEM and Administrators full control, the service account read) and, on the Linux side,
    the forced command and the --from address of install-aiops-reader.sh.

    ssh.exe silently skips a private key that is owned by, or readable for, anybody else than the
    account it runs as, SYSTEM and Administrators. ssh-keygen gives the key to the person who
    runs it, so owner and ACL are replaced here.

    An existing key is never overwritten. To replace one, create the new key under another name,
    install it on the servers, then change Linux:IdentityFile.

.PARAMETER Path
    Private key file to write. Keep it outside the install directory: an upgrade mirrors that
    directory and would delete the file.

.PARAMETER ServiceAccount
    The account the AiOpsMcp service runs as: 'DOMAIN\gMSA-AIOps$'.

.EXAMPLE
    .\deploy\New-AiOpsSshKey.ps1 -Path C:\ProgramData\AiOpsMcp\secrets\linux_id_ed25519 -ServiceAccount 'CONTOSO\gMSA-AIOps$'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string]$Path,
    [Parameter(Mandatory = $true)] [string]$ServiceAccount
)

$ErrorActionPreference = 'Stop'

$keygen    = Join-Path $env:SystemRoot 'System32\OpenSSH\ssh-keygen.exe'
$fullPath  = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
$directory = Split-Path -Parent $fullPath

if (-not (Test-Path -LiteralPath $keygen)) { throw 'ssh-keygen.exe is missing; add the Windows capability OpenSSH.Client.' }
foreach ($file in @($fullPath, "$fullPath.pub")) {
    if (Test-Path -LiteralPath $file) { throw "$file already exists; choose another name (see the help of this script)." }
}

. (Join-Path $PSScriptRoot 'SecretFolder.ps1')
$serviceSid = Resolve-ServiceAccount $ServiceAccount
Initialize-SecretFolder -Path $directory -ServiceAccount $ServiceAccount

# One argument string: Windows PowerShell 5.1 drops an empty argument and PowerShell 7 would pass
# quotes literally, which would silently become the passphrase.
$process = Start-Process -FilePath $keygen -NoNewWindow -Wait -PassThru `
    -ArgumentList "-q -t ed25519 -N `"`" -C aiops-mcp -f `"$fullPath`""
if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $fullPath)) { throw "ssh-keygen failed with exit code $($process.ExitCode)." }

try {
    $acl = New-Object System.Security.AccessControl.FileSecurity
    Set-SecretAcl -Acl $acl -ServiceSid $serviceSid
    Set-Acl -LiteralPath $fullPath -AclObject $acl
} catch {
    Remove-Item -LiteralPath $fullPath, "$fullPath.pub" -Force -ErrorAction SilentlyContinue
    throw "The key could not be protected and was deleted again: $($_.Exception.Message)"
}

Write-Host "Private key: $fullPath (readable by $ServiceAccount, SYSTEM and Administrators)"
Write-Host 'Public key, for install-aiops-reader.sh --public-key-file:'
Get-Content -LiteralPath "$fullPath.pub"
