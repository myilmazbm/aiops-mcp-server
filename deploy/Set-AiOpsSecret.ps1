<#
.SYNOPSIS
    Stores one API token (Zabbix or Grafana) for the AiOps MCP service. Run elevated ON the MCP host.

.DESCRIPTION
    Asks for the token, encrypts it with DPAPI (machine scope) and writes it to -Path. The
    configuration then only names the file (Zabbix:TokenFile, Grafana:TokenFile); the token
    itself never enters appsettings, a command line, a log or this repository.

    The file and its directory get a protected ACL: SYSTEM and Administrators full control, the
    service account read. The ACL is what keeps other local accounts out, because any process on
    the machine may call machine-scope DPAPI; the encryption makes a copied file useless on
    another machine. Run the script again to replace a token; the service reads the file on
    every request, so no restart is needed.

.PARAMETER Path
    Token file to write. Keep it outside the install directory: an upgrade mirrors that
    directory and would delete the file.

.PARAMETER ServiceAccount
    The account the AiOpsMcp service runs as: 'DOMAIN\gMSA-AIOps$'.

.EXAMPLE
    .\deploy\Set-AiOpsSecret.ps1 -Path C:\ProgramData\AiOpsMcp\secrets\zabbix.token -ServiceAccount 'CONTOSO\gMSA-AIOps$'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string]$Path,
    [Parameter(Mandatory = $true)] [string]$ServiceAccount,
    # For automation: pass a SecureString. Omit it to be prompted. There is no plain-text parameter on purpose.
    [System.Security.SecureString]$Token
)

$ErrorActionPreference = 'Stop'

# Both values must match src/AiOps.Mcp/Secrets/SecretFile.cs.
$header  = 'aiops-secret:v1:dpapi-machine'
$entropy = [System.Text.Encoding]::UTF8.GetBytes('AiOpsMcp/secret/v1')

$fullPath  = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
$directory = Split-Path -Parent $fullPath

# Account and folder come first, so a typo or an untrusted folder stops before the token is asked for.
. (Join-Path $PSScriptRoot 'SecretFolder.ps1')
$serviceSid = Resolve-ServiceAccount $ServiceAccount
Initialize-SecretFolder -Path $directory -ServiceAccount $ServiceAccount

if (-not $Token) { $Token = Read-Host -Prompt 'API token (input is hidden)' -AsSecureString }

Add-Type -AssemblyName System.Security

$fileAcl = New-Object System.Security.AccessControl.FileSecurity
Set-SecretAcl -Acl $fileAcl -ServiceSid $serviceSid

$bstr  = [IntPtr]::Zero
$clear = $null
$temp  = "$fullPath.new"
$file  = $null
try {
    $bstr  = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Token)
    $clear = [System.Text.Encoding]::UTF8.GetBytes([System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr).Trim())
    if ($clear.Length -eq 0) { throw 'The token is empty; nothing was written.' }
    $blob = [System.Security.Cryptography.ProtectedData]::Protect($clear, $entropy, [System.Security.Cryptography.DataProtectionScope]::LocalMachine)

    # A new file that nobody else can open, then the ACL, then the content through the same handle:
    # changing an ACL does not take back a handle that somebody opened before.
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -Confirm:$false }
    $file = New-Object System.IO.FileStream($temp, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    Set-Acl -LiteralPath $temp -AclObject $fileAcl
    $content = [System.Text.Encoding]::ASCII.GetBytes($header + "`n" + [Convert]::ToBase64String($blob) + "`n")
    $file.Write($content, 0, $content.Length)
    $file.Dispose()
    Move-Item -LiteralPath $temp -Destination $fullPath -Force
} finally {
    if ($file) { $file.Dispose() }
    if ($clear) { [Array]::Clear($clear, 0, $clear.Length) }
    if ($bstr -ne [IntPtr]::Zero) { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -Confirm:$false }
}

Write-Host "Token stored in $fullPath (readable by $ServiceAccount, SYSTEM and Administrators)."
