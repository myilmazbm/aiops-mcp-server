<#
.SYNOPSIS
    Read-only preflight for the AiOps MCP host. Run it elevated ON the MCP host BEFORE
    Install-AiOpsMcp.ps1. Prints one PASS / WARN / FAIL line per check and exits with code 1
    when any check failed. It changes nothing.

.DESCRIPTION
    The parameters carry the same names as Install-AiOpsMcp.ps1, so one hashtable can be
    splatted into both scripts and every value is typed once (see the example).

    Checks:
      - elevated, 64-bit, Windows PowerShell 5.1 or later, host is domain-joined
      - the gMSA is installed and usable on this host (needs the ActiveDirectory module;
        without it the check is a WARN that prints the command to run by hand)
      - TCP reachability of SQL Server
      - per fleet server: TCP 5985 and whether the AIOpsReader session configuration answers
      - optional: the SCOM management server (TCP 5985 and AIOpsScomReader), the embedding
        and Qdrant endpoints
      - optional: Linux servers (TCP port, host key on file, ssh.exe, key file permissions) and the
        Zabbix and Grafana endpoints with their token files
      - the allow-lists contain exact IP addresses (the service compares them as text)
      - the install directory can be created or upgraded, the port is free, the publish folder is usable

    WHAT THE REMOTE CHECKS CAN AND CANNOT PROVE
    Every network check runs as YOU, the operator - not as the gMSA. TCP checks are therefore
    valid for the host (the firewall appliances filter by source address, not by account). The
    session-configuration check shows that the endpoint EXISTS: a server that knows the
    configuration answers "access denied" to anyone but its principal, and that answer is
    reported as PASS. To someone who is not an administrator of that server WinRM gives the same
    answer for every name; then the check is a WARN and shows nothing. Whether the gMSA itself is
    let in (and has its SQL and SCOM roles) is only proven once the service runs - see
    deploy/README.md, Quick start step 8.

.PARAMETER ServiceAccount
    The gMSA the service will run as: 'DOMAIN\gMSA-AIOps$'.

.PARAMETER SqlServer
    SQL Server host name, optionally 'host,port' or 'host\instance'.

.PARAMETER Servers
    Fleet servers to probe (DNS names). Pass the same list as for the installer, or a sample.

.PARAMETER PublishDir
    Optional here (mandatory for the installer): checked for AiOps.Mcp.exe when given.

.PARAMETER WinRmPort
    WinRM HTTP port used by the fleet (Remoting:WinRmPort). Default 5985.

.EXAMPLE
    $p = @{
        PublishDir       = '.\publish'
        ServiceAccount   = 'CONTOSO\gMSA-AIOps$'
        SqlServer        = 'sql01.contoso.local'
        Servers          = 'web01.contoso.local', 'app01.contoso.local'
        AllowedClientIps = '10.10.0.21'
    }
    .\deploy\Test-AiOpsPrerequisites.ps1 @p
    .\deploy\Install-AiOpsMcp.ps1 @p
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string]$ServiceAccount,
    [Parameter(Mandatory = $true)] [string]$SqlServer,
    [string[]]$Servers = @(),
    [string]$PublishDir = '',
    [string]$InstallDir = 'C:\AiOpsMcp',
    [int]$Port = 5100,
    [string[]]$AllowedClientIps = @(),
    [Alias('ScomSourceIps')] [string[]]$AlertSourceIps = @(),
    [string]$ScomServer = '',
    [string]$EmbeddingEndpoint = '',
    [string]$QdrantEndpoint = '',
    [string[]]$LinuxServers = @(),
    [string]$LinuxKnownHostsFile = '',
    [string]$LinuxIdentityFile = '',
    [int]$LinuxPort = 22,
    [string]$ZabbixUrl = '',
    [string]$ZabbixTokenFile = '',
    [string]$GrafanaUrl = '',
    [string]$GrafanaTokenFile = '',
    [switch]$AllowInsecureHttp,
    [int]$WinRmPort = 5985,
    [int]$TimeoutSeconds = 10
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SecretFolder.ps1')
$script:counts = @{ PASS = 0; WARN = 0; FAIL = 0 }

function Write-Check {
    param(
        [ValidateSet('PASS', 'WARN', 'FAIL')] [string]$Status,
        [string]$Name,
        [string]$Detail
    )
    $script:counts[$Status]++
    $color = 'Green'
    if ($Status -eq 'WARN') { $color = 'Yellow' }
    if ($Status -eq 'FAIL') { $color = 'Red' }
    Write-Host ('[{0}] ' -f $Status) -ForegroundColor $color -NoNewline
    if ($Detail) { Write-Host ('{0}: {1}' -f $Name, $Detail) } else { Write-Host $Name }
}

# Plain TCP connect with a timeout. Returns $null on success, otherwise the reason.
function Test-TcpPort {
    param([string]$HostName, [int]$PortNumber)
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $async = $client.BeginConnect($HostName, $PortNumber, $null, $null)
        if (-not $async.AsyncWaitHandle.WaitOne([TimeSpan]::FromSeconds($TimeoutSeconds))) {
            return "no answer within $TimeoutSeconds s (filtered by a firewall, or the host is down)"
        }
        $client.EndConnect($async)
        return $null
    } catch {
        $inner = $_.Exception
        while ($inner.InnerException) { $inner = $inner.InnerException }
        return $inner.Message
    } finally {
        $client.Close()
    }
}

# Opens a session and closes it at once, which changes nothing. Returns the error, or $null.
function Get-SessionError {
    param([string]$Server, [string]$ConfigurationName)
    $session = $null
    try {
        $option  = New-PSSessionOption -OpenTimeout ($TimeoutSeconds * 1000) -OperationTimeout ($TimeoutSeconds * 1000)
        $session = New-PSSession -ComputerName $Server -Port $WinRmPort -ConfigurationName $ConfigurationName -SessionOption $option -ErrorAction Stop
        return $null
    } catch {
        return $_
    } finally {
        if ($session) { Remove-PSSession -Session $session -Confirm:$false -ErrorAction SilentlyContinue }
    }
}

# Does a JEA session configuration answer on the server? Runs as the operator: "access denied"
# means WinRM found the configuration and its ACL refused the caller, which is the expected
# answer for anyone but the principal; a missing configuration is an invalid resource URI. A caller
# who is not an administrator of the server gets "access denied" for a missing one as well, so a
# name that cannot exist tells the two apart. The error IDs are not localized.
function Test-SessionConfiguration {
    param([string]$Server, [string]$ConfigurationName, [string]$CheckName, [string]$HowToFix)
    $failure = Get-SessionError -Server $Server -ConfigurationName $ConfigurationName
    if (-not $failure) {
        Write-Check PASS $CheckName "answers (a session opened for $operatorName; this does not prove the gMSA's access)"
    } elseif ($failure.FullyQualifiedErrorId -like 'InvalidResourceUri*') {
        Write-Check FAIL $CheckName "WinRM answers but has no session configuration named $ConfigurationName. $HowToFix"
    } elseif ($failure.FullyQualifiedErrorId -notlike 'AccessDenied*') {
        Write-Check FAIL $CheckName "probe failed as ${operatorName}: $($failure.Exception.Message)"
    } else {
        $other = Get-SessionError -Server $Server -ConfigurationName "AIOpsProbe-$([guid]::NewGuid())"
        if ($other.FullyQualifiedErrorId -like 'InvalidResourceUri*') {
            Write-Check PASS $CheckName "answers (refused $operatorName, as expected for anyone but the principal; this does not prove the gMSA's access)"
        } elseif ($other.FullyQualifiedErrorId -like 'AccessDenied*') {
            Write-Check WARN $CheckName "WinRM refuses $operatorName for every name, so this does not show whether the endpoint exists. Run the preflight as an administrator of that server"
        } else {
            Write-Check WARN $CheckName "refused $operatorName, and a second probe that would show whether the endpoint exists failed: $($other.Exception.Message)"
        }
    }
}

# Mcp:AllowedClientIps / Alerts:AllowedSourceIps are compared as exact text against the
# canonical form of the caller's address, so a CIDR range, a host name or a non-canonical
# spelling silently never matches.
function Test-IpList {
    param([string]$Name, [string[]]$Values)
    foreach ($value in $Values) {
        $parsed = $null
        if (-not [System.Net.IPAddress]::TryParse($value, [ref]$parsed)) {
            Write-Check FAIL $Name "'$value' is not an IP address (ranges and host names are not supported; list each address)"
        } elseif ($parsed.ToString() -ne $value) {
            Write-Check FAIL $Name "'$value' must be written in its canonical form '$($parsed.ToString())' or it will never match"
        } else {
            Write-Check PASS $Name $value
        }
    }
}

function Test-HttpEndpoint {
    param([string]$Name, [string]$Url)
    $uri = $null
    if (-not [System.Uri]::TryCreate($Url, [System.UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -notmatch '^https?$') {
        Write-Check FAIL $Name "'$Url' is not an absolute http(s) URL"
        return
    }
    $reason = Test-TcpPort -HostName $uri.Host -PortNumber $uri.Port
    if ($reason) { Write-Check FAIL $Name "TCP $($uri.Host):$($uri.Port) - $reason" }
    else         { Write-Check PASS $Name "TCP $($uri.Host):$($uri.Port) reachable" }
}

# A secret file next to its rules: it exists, sits outside InstallDir (an upgrade mirrors that
# directory) and nobody but the service, SYSTEM and Administrators owns it or has access. ssh.exe
# applies the same rule to a private key and silently skips one that breaks it.
function Test-SecretFile {
    param([string]$Name, [string]$FilePath, [string]$ExpectedHeader = '', [switch]$SshKey)
    if (-not [System.IO.Path]::IsPathRooted($FilePath)) { Write-Check FAIL $Name "'$FilePath' is not an absolute path"; return }
    if (([System.IO.Path]::GetFullPath($FilePath) + '\').StartsWith([System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Check FAIL $Name "$FilePath is inside $InstallDir and would be deleted by an upgrade"; return
    }
    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) { Write-Check FAIL $Name "$FilePath does not exist"; return }
    try {
        if ($ExpectedHeader -and (Get-Content -LiteralPath $FilePath -TotalCount 1) -ne $ExpectedHeader) {
            Write-Check FAIL $Name "$FilePath was not written by Set-AiOpsSecret.ps1"; return
        }
        $problem = Get-SecretPathProblem -Path $FilePath
        if ($problem) { Write-Check FAIL $Name $problem; return }
        $acl     = Get-Acl -LiteralPath $FilePath
        $rules   = $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])
        $allowed = @('S-1-5-18', 'S-1-5-32-544', (Resolve-ServiceAccount $ServiceAccount).Value)
        $others  = @($rules | Where-Object { $_.AccessControlType -eq 'Allow' } | ForEach-Object { $_.IdentityReference.Value }) +
                   $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value | Where-Object { $allowed -notcontains $_ } | Select-Object -Unique
        if ($others) {
            $remedy = 'write it again with Set-AiOpsSecret.ps1, and replace the token in case it was read'
            if ($SshKey) { $remedy = 'ssh.exe will not use it; create the key with New-AiOpsSshKey.ps1' }
            Write-Check FAIL $Name "$FilePath is owned by or open to $($others -join ', '): $remedy"; return
        }
        Write-Check PASS $Name "$FilePath (that $ServiceAccount can read it is not checked here)"
    } catch {
        Write-Check FAIL $Name $_.Exception.Message
    }
}

# The certificate as the service will judge it: with the stores of the machine, because a root
# certificate imported for the current user does not help the service, and with the certificates the
# server sends along. The handshake only collects those; nothing is sent over the connection.
function Test-Certificate {
    param([string]$Name, [System.Uri]$Uri)
    $client = New-Object System.Net.Sockets.TcpClient
    $tls    = $null
    # Whatever the system offers; before Windows Server 2019 .NET cannot be asked for that.
    $protocols = [System.Security.Authentication.SslProtocols]::None
    if ([Environment]::OSVersion.Version.Build -lt 17763) { $protocols = [System.Security.Authentication.SslProtocols]::Tls12 }
    $seen    = @{}
    $collect = {
        param($from, $certificate, $sent, $errors)
        $seen.WrongName = [bool]($errors -band [System.Net.Security.SslPolicyErrors]::RemoteCertificateNameMismatch)
        # Copies: the originals do not outlive the handshake.
        $seen.Certificates = @($sent.ChainPolicy.ExtraStore | ForEach-Object { New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (, $_.RawData) })
        return $true
    }
    try {
        $client.Connect($Uri.Host, $Uri.Port)
        $client.ReceiveTimeout = $client.SendTimeout = $TimeoutSeconds * 1000
        $tls = New-Object System.Net.Security.SslStream($client.GetStream(), $false, [System.Net.Security.RemoteCertificateValidationCallback]$collect)
        $tls.AuthenticateAsClient($Uri.Host, $null, $protocols, $false)
        $chain = New-Object System.Security.Cryptography.X509Certificates.X509Chain($true)
        $chain.ChainPolicy.RevocationMode = 'NoCheck'
        [void]$chain.ChainPolicy.ApplicationPolicy.Add((New-Object System.Security.Cryptography.Oid('1.3.6.1.5.5.7.3.1')))   # server authentication
        foreach ($certificate in $seen.Certificates) { [void]$chain.ChainPolicy.ExtraStore.Add($certificate) }
        if ($seen.WrongName) {
            Write-Check FAIL $Name "the certificate is not for the name $($Uri.Host)"
        } elseif ($chain.Build((New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($tls.RemoteCertificate)))) {
            Write-Check PASS $Name "trusted, valid until $([datetime]::Parse($tls.RemoteCertificate.GetExpirationDateString()).ToString('yyyy-MM-dd'))"
        } else {
            $states = @($chain.ChainStatus | ForEach-Object { [string]$_.Status })
            $issuer = $chain.ChainElements[$chain.ChainElements.Count - 1].Certificate.Issuer
            $remedy = ''
            if ($states -contains 'UntrustedRoot') { $remedy = "; import the root certificate '$issuer' into Cert:\LocalMachine\Root" }
            if ($states -contains 'PartialChain')  { $remedy = "; the certificate of '$issuer' is missing. If it is the root, import it into Cert:\LocalMachine\Root, otherwise let the server send it or import it into Cert:\LocalMachine\CA" }
            Write-Check FAIL $Name "not trusted on this machine ($($states -join ', '))$remedy"
        }
    } catch {
        $inner = $_.Exception
        while ($inner.InnerException) { $inner = $inner.InnerException }
        Write-Check FAIL $Name $inner.Message
    } finally {
        if ($tls) { $tls.Dispose() }
        $client.Close()
    }
}

function Test-MonitoringApi {
    param([string]$Name, [string]$Url, [string]$TokenFile)
    $failedBefore = $script:counts.FAIL
    Test-HttpEndpoint -Name "$Name endpoint" -Url $Url
    if ($Url -match '^(?i)https:' -and $script:counts.FAIL -eq $failedBefore) { Test-Certificate -Name "$Name certificate" -Uri $Url }
    if ($Url -match '^(?i)http:' -and -not $AllowInsecureHttp) {
        Write-Check FAIL "$Name endpoint" 'http:// would send the API token in clear text and the service refuses it; use https://, or -AllowInsecureHttp in a lab'
    }
    if ($TokenFile) { Test-SecretFile -Name "$Name token" -FilePath $TokenFile -ExpectedHeader 'aiops-secret:v1:dpapi-machine' }
    else            { Write-Check FAIL "$Name token" 'no token file given; create one with Set-AiOpsSecret.ps1' }
}

$identity     = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$operatorName = $identity.Name
Write-Host "AiOps MCP preflight on $env:COMPUTERNAME, running as $operatorName (not as $ServiceAccount)."
Write-Host ''

# ---- this host --------------------------------------------------------------------------------

$isAdmin = (New-Object System.Security.Principal.WindowsPrincipal($identity)).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
if ($isAdmin) { Write-Check PASS 'Elevated' }
else          { Write-Check FAIL 'Elevated' 'start PowerShell with "Run as administrator"; the installer needs it and some checks below are incomplete without it' }

$psVersion = $PSVersionTable.PSVersion
if ($psVersion -ge [version]'5.1' -and [Environment]::Is64BitProcess) {
    Write-Check PASS 'PowerShell' "$psVersion, 64-bit"
} elseif (-not [Environment]::Is64BitProcess) {
    Write-Check FAIL 'PowerShell' 'this is a 32-bit process; start the 64-bit Windows PowerShell'
} else {
    Write-Check FAIL 'PowerShell' "version $psVersion; Windows PowerShell 5.1 or later is required"
}

$domainJoined = $false
try {
    $computerSystem = Get-CimInstance Win32_ComputerSystem
    $domainJoined   = [bool]$computerSystem.PartOfDomain
    if ($domainJoined) { Write-Check PASS 'Domain-joined' $computerSystem.Domain }
    else               { Write-Check FAIL 'Domain-joined' 'this host is in a workgroup; the gMSA, Kerberos and LDAP all need a domain member' }
} catch {
    Write-Check FAIL 'Domain-joined' "could not be determined: $($_.Exception.Message)"
}

# ---- gMSA -------------------------------------------------------------------------------------

$accountName = ($ServiceAccount -split '\\')[-1]
if ($ServiceAccount -match '[<>]' -or $ServiceAccount -notmatch '^[^\\]+\\[^\\]+\$$') {
    Write-Check FAIL 'gMSA name' "'$ServiceAccount' is not in 'DOMAIN\name`$' form (a gMSA is passed with its domain and the trailing `$)"
} elseif (-not (Get-Command Test-ADServiceAccount -ErrorAction SilentlyContinue)) {
    $manual = "Test-ADServiceAccount '$($accountName.TrimEnd('$'))'"
    Write-Check WARN 'gMSA usable on this host' "the ActiveDirectory module is not installed here, so this was not checked. Check by hand (must print True): Install-WindowsFeature RSAT-AD-PowerShell; $manual"
} else {
    try {
        if (Test-ADServiceAccount -Identity $accountName.TrimEnd('$') -WarningAction SilentlyContinue) {
            Write-Check PASS 'gMSA usable on this host' $ServiceAccount
        } else {
            Write-Check FAIL 'gMSA usable on this host' "Test-ADServiceAccount returned False: this host may not retrieve the managed password. Add '$env:COMPUTERNAME`$' to PrincipalsAllowedToRetrieveManagedPassword (reboot if it came through a new group membership), then run Install-ADServiceAccount '$($accountName.TrimEnd('$'))'"
        }
    } catch {
        Write-Check FAIL 'gMSA usable on this host' $_.Exception.Message
    }
}

# ---- SQL Server -------------------------------------------------------------------------------

$sqlTarget = $SqlServer -replace '^(?i)tcp:', ''
$sqlPort   = 1433
$sqlFixed  = $false
$sqlNamed  = $false
if ($sqlTarget -match '^(?<h>[^,]+),(?<p>\d+)$') {
    $sqlTarget = $Matches['h']; $sqlPort = [int]$Matches['p']; $sqlFixed = $true
}
if ($sqlTarget -match '^(?<h>[^\\]+)\\') {
    $sqlNamed  = -not $sqlFixed
    $sqlTarget = $Matches['h']
}
if ($SqlServer -match '[<>]') {
    Write-Check FAIL 'SQL Server' "'$SqlServer' still contains a placeholder"
} elseif ($sqlNamed) {
    Write-Check WARN 'SQL Server' "'$SqlServer' is a named instance without a port; its TCP port is dynamic and was not checked. Give the instance a fixed port and pass 'host,port' so the firewall rule can be exact"
} else {
    $reason = Test-TcpPort -HostName $sqlTarget -PortNumber $sqlPort
    if ($reason) { Write-Check FAIL 'SQL Server' "TCP ${sqlTarget}:$sqlPort - $reason" }
    else         { Write-Check PASS 'SQL Server' "TCP ${sqlTarget}:$sqlPort reachable (the gMSA's database roles are not checked here)" }
}

# ---- fleet servers ----------------------------------------------------------------------------

if (@($Servers).Count -eq 0) {
    Write-Check WARN 'Fleet servers' 'no -Servers given, so no JEA endpoint was probed'
}
foreach ($server in $Servers) {
    $address = $null
    if ([System.Net.IPAddress]::TryParse($server, [ref]$address)) {
        Write-Check WARN "$server name" 'this is an IP address; Kerberos needs a DNS name, list servers by name'
    }
    $reason = Test-TcpPort -HostName $server -PortNumber $WinRmPort
    if ($reason) {
        Write-Check FAIL "$server WinRM" "TCP $WinRmPort - $reason"
        continue
    }
    Write-Check PASS "$server WinRM" "TCP $WinRmPort reachable"
    Test-SessionConfiguration -Server $server -ConfigurationName 'AIOpsReader' -CheckName "$server AIOpsReader" `
        -HowToFix 'Roll the endpoint out first (deploy/README.md, Quick start step 4); domain controllers never get it'
}

# ---- SCOM management server (optional) --------------------------------------------------------

if ($ScomServer) {
    $reason = Test-TcpPort -HostName $ScomServer -PortNumber $WinRmPort
    if ($reason) {
        Write-Check FAIL "$ScomServer WinRM (SCOM)" "TCP $WinRmPort - $reason"
    } else {
        Write-Check PASS "$ScomServer WinRM (SCOM)" "TCP $WinRmPort reachable"
        Test-SessionConfiguration -Server $ScomServer -ConfigurationName 'AIOpsScomReader' -CheckName "$ScomServer AIOpsScomReader" `
            -HowToFix 'Register it on the management server first (deploy/README.md, Quick start step 5)'
    }
}

# ---- semantic search (optional) ---------------------------------------------------------------

if ([bool]$EmbeddingEndpoint -ne [bool]$QdrantEndpoint) {
    Write-Check WARN 'search_inventory' 'only one of -EmbeddingEndpoint / -QdrantEndpoint was given; the semantic search needs both and stays off'
}
if ($EmbeddingEndpoint) { Test-HttpEndpoint -Name 'Embedding endpoint' -Url $EmbeddingEndpoint }
if ($QdrantEndpoint)    { Test-HttpEndpoint -Name 'Qdrant endpoint' -Url $QdrantEndpoint }

# ---- Linux servers (optional) ------------------------------------------------------------------

if (@($LinuxServers).Count -gt 0) {
    $sshDir = Join-Path $env:SystemRoot 'System32\OpenSSH'
    if (Test-Path -LiteralPath (Join-Path $sshDir 'ssh.exe')) { Write-Check PASS 'OpenSSH client' }
    else { Write-Check FAIL 'OpenSSH client' 'ssh.exe is missing; add the Windows capability OpenSSH.Client' }

    $knownHosts = $LinuxKnownHostsFile -and (Test-Path -LiteralPath $LinuxKnownHostsFile -PathType Leaf)
    if (-not $knownHosts) { Write-Check FAIL 'Linux host keys' "the known-hosts file '$LinuxKnownHostsFile' does not exist; without it every server is refused" }
    else {
        # Whoever can write to it decides which machine passes for the server.
        $problem = Get-SecretPathProblem -Path $LinuxKnownHostsFile
        if ($problem) { Write-Check FAIL 'Linux host keys' $problem } else { Write-Check PASS 'Linux host keys' $LinuxKnownHostsFile }
    }
    if ($LinuxIdentityFile) { Test-SecretFile -Name 'Linux SSH key' -FilePath $LinuxIdentityFile -SshKey }
    else { Write-Check WARN 'Linux SSH key' 'none given: the service logs on with Kerberos, so every Linux server must be joined to the domain' }

    foreach ($server in $LinuxServers) {
        $reason = Test-TcpPort -HostName $server -PortNumber $LinuxPort
        if ($reason) { Write-Check FAIL "$server SSH" "TCP $LinuxPort - $reason" }
        else         { Write-Check PASS "$server SSH" "TCP $LinuxPort reachable" }
        if ($knownHosts -and (Test-Path -LiteralPath (Join-Path $sshDir 'ssh-keygen.exe'))) {
            $entry = $server
            if ($LinuxPort -ne 22) { $entry = "[$server]:$LinuxPort" }
            # Windows PowerShell 5.1 turns a line on stderr into an exception under 'Stop'.
            $ErrorActionPreference = 'Continue'
            $found = & (Join-Path $sshDir 'ssh-keygen.exe') -F $entry -f $LinuxKnownHostsFile 2>$null
            $ErrorActionPreference = 'Stop'
            if ($found) { Write-Check PASS "$server host key" 'on file' }
            else        { Write-Check FAIL "$server host key" "no entry for '$entry' in $LinuxKnownHostsFile (deploy/README.md section 10)" }
        }
    }
}

# ---- Zabbix and Grafana (optional) -------------------------------------------------------------

if ($ZabbixUrl)  { Test-MonitoringApi -Name 'Zabbix' -Url $ZabbixUrl -TokenFile $ZabbixTokenFile }
if ($GrafanaUrl) { Test-MonitoringApi -Name 'Grafana' -Url $GrafanaUrl -TokenFile $GrafanaTokenFile }

# ---- allow-lists ------------------------------------------------------------------------------

if (@($AllowedClientIps).Count -eq 0) {
    Write-Check WARN 'AllowedClientIps' "empty: every host that can reach port $Port may call every tool on the fleet. Pass the LLM client IPs unless the network appliances already restrict the port"
} else {
    Test-IpList -Name 'AllowedClientIps' -Values $AllowedClientIps
}
if (@($AlertSourceIps).Count -gt 0) { Test-IpList -Name 'AlertSourceIps' -Values $AlertSourceIps }

# ---- install location, port, package ----------------------------------------------------------

$installParent = $null
try { $installParent = Split-Path -Parent ([System.IO.Path]::GetFullPath($InstallDir)) } catch { $installParent = $null }
$problem = Get-InstallFolderProblem -InstallDir $InstallDir -PublishDir $PublishDir
if ($problem) {
    Write-Check FAIL 'Install directory' $problem
} elseif (Test-Path -LiteralPath $InstallDir -PathType Container) {
    Write-Check PASS 'Install directory' "$InstallDir exists (the installer will upgrade it and keep appsettings.Production.json and logs)"
} elseif ($installParent -and (Test-Path -LiteralPath $installParent -PathType Container)) {
    Write-Check PASS 'Install directory' "$InstallDir will be created under $installParent"
} else {
    Write-Check FAIL 'Install directory' "the parent of $InstallDir does not exist"
}

$service   = Get-Service -Name 'AiOpsMcp' -ErrorAction SilentlyContinue
$listeners = @([System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
    Where-Object { $_.Port -eq $Port })
if ($listeners.Count -eq 0) {
    Write-Check PASS "Port $Port" 'free'
} else {
    $ownerName = $null
    if (Get-Command Get-NetTCPConnection -ErrorAction SilentlyContinue) {
        $connection = Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($connection) {
            $ownerProcess = Get-Process -Id $connection.OwningProcess -ErrorAction SilentlyContinue
            if ($ownerProcess) { $ownerName = $ownerProcess.ProcessName }
        }
    }
    if ($ownerName -eq 'AiOps.Mcp' -or (-not $ownerName -and $service -and $service.Status -eq 'Running')) {
        Write-Check PASS "Port $Port" 'in use by the existing AiOpsMcp service (upgrade)'
    } else {
        $who = 'another process'
        if ($ownerName) { $who = "process '$ownerName'" }
        Write-Check FAIL "Port $Port" "already in use by $who; free it or choose another -Port"
    }
}

if ($PublishDir) {
    if (Test-Path -LiteralPath (Join-Path $PublishDir 'AiOps.Mcp.exe')) {
        Write-Check PASS 'Publish folder' "$PublishDir contains AiOps.Mcp.exe"
    } else {
        Write-Check FAIL 'Publish folder' "$PublishDir does not contain AiOps.Mcp.exe; pass the 'publish' folder of the extracted package"
    }
}

# ---- summary ----------------------------------------------------------------------------------

Write-Host ''
Write-Host ("{0} passed, {1} warning(s), {2} failed." -f $script:counts.PASS, $script:counts.WARN, $script:counts.FAIL)
if ($script:counts.FAIL -gt 0) {
    Write-Host 'Fix the FAIL lines before running Install-AiOpsMcp.ps1.'
    exit 1
}
exit 0
