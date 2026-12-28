# Deployment

Agentless: no service or daemon is installed on the fleet. The MCP server is one Windows
Service on one host; every fleet server only gets a read-only JEA session configuration
(`AIOpsReader`), and a Linux server one unprivileged account with one script (§10).
One gMSA does everything — WinRM/JEA, SQL, LDAP — so there is no password anywhere. The
optional Zabbix and Grafana integrations need an API token each, kept encrypted in a file (§11).
Windows Firewall is never configured by any script here; the flows the network team must
open on the firewall appliances are listed in [§6](#6-network-flows-for-the-firewall-appliances).

## Quick start (new environment)

Replace every `<placeholder>`. Steps 1–8 in order; step 5 is optional.

**Prerequisites**

- An Active Directory domain with a KDS root key (`Get-KdsRootKey` returns one) — gMSAs need it.
- **MCP host**: a domain-joined Windows Server (not a domain controller), 64-bit. No .NET
  runtime or SDK is needed on it; the package is self-contained.
- **SQL Server** reachable from the MCP host, and a DBA for step 3.
- **Fleet servers**: WinRM already enabled (HTTP 5985), Windows PowerShell 5.1.
- **Network**: the flows in [§6](#6-network-flows-for-the-firewall-appliances) are open on the firewall appliances.
- **Build machine** (any Windows machine, only for step 1): .NET 10 SDK and a NuGet feed.
- Optional: SCOM management server (step 5); an embedding service and Qdrant (`search_inventory`);
  Linux servers ([§10](#10-linux-servers-optional)); Zabbix or Grafana ([§11](#11-zabbix-and-grafana-optional));
  alerts sent on to an orchestrator ([§12](#12-alerts-to-an-orchestrator-optional)).
  Each of these can also be added later.

### Step 1 — Build the package (build machine)

```powershell
.\build.ps1          # unit tests, publish, zip  ->  .\artifacts\AiOpsMcp-<version>.zip
```

Copy the zip to the MCP host and extract it, but not into `C:\AiOpsMcp`: that is the folder it is
installed into. It contains `publish\` (the application) and
`deploy\` (this folder). All later commands are run from the extracted folder.

### Step 2 — Create the gMSA (domain admin)

```powershell
# Once per forest, if no gMSA has ever been created in it. Wait 10 hours before the next
# command so the key replicates (in a single-DC lab: -EffectiveTime (Get-Date).AddHours(-10)).
Add-KdsRootKey -EffectiveImmediately

# A group of the computers allowed to run the service: adding another MCP host later is
# a group-membership change, not a change to the account.
New-ADGroup -Name 'AIOps-MCP-Hosts' -GroupScope Global -GroupCategory Security
Add-ADGroupMember -Identity 'AIOps-MCP-Hosts' -Members '<mcp-host>$'
New-ADServiceAccount -Name 'gMSA-AIOps' -DNSHostName 'gmsa-aiops.<domain-fqdn>' `
    -PrincipalsAllowedToRetrieveManagedPassword 'AIOps-MCP-Hosts'
```

A computer's new group membership takes effect only when it renews its Kerberos ticket.
On the MCP host, elevated, either reboot or run:

```powershell
klist -li 0x3e7 purge
```

Without this the service fails to start with error 1069 (logon failure) even though
everything in AD is correct. Optionally confirm with the ActiveDirectory module
(`Install-WindowsFeature RSAT-AD-PowerShell`): `Test-ADServiceAccount 'gMSA-AIOps'` must
print True. The module is not required: the installer in Step 7 works without it.

### Step 3 — Create the database (DBA)

```powershell
sqlcmd -S <sql-server> -E -i deploy\sql\CreateDatabase.sql
sqlcmd -S <sql-server> -E -d AiOpsInventory -Q 'CREATE LOGIN [<DOMAIN>\gMSA-AIOps$] FROM WINDOWS; CREATE USER [<DOMAIN>\gMSA-AIOps$] FOR LOGIN [<DOMAIN>\gMSA-AIOps$]; ALTER ROLE db_datareader ADD MEMBER [<DOMAIN>\gMSA-AIOps$]; ALTER ROLE db_datawriter ADD MEMBER [<DOMAIN>\gMSA-AIOps$]; ALTER ROLE db_ddladmin ADD MEMBER [<DOMAIN>\gMSA-AIOps$];'
```

The collation is pinned by the script; `db_ddladmin` is for the application's own schema migrations.

### Step 4 — Roll out the JEA endpoint to the fleet

Domain controllers never get the endpoint; both options refuse them. Leave the SCOM management
server out of the collection too: it gets an endpoint of its own in step 5, and registering this one
there afterwards takes away the gMSA's right to the transcript folder, so that every `get_scom_*` tool
fails until step 5 is repeated. Registering restarts
WinRM once on each server (its remote sessions drop at that moment). Pick one option.

**Option A — SCCM Configuration Baseline (a fleet).** Keeps every server in sync afterwards.

```powershell
# 1. content source: readable by "Domain Computers", writable by administrators only
Copy-Item deploy\jea\AIOpsReader.psrc, deploy\jea\AIOpsReader.pssc, deploy\jea\Register-AIOpsReader.ps1 '<\\fileserver\share\AIOpsJea>'
# 2. set $source and $principal in the block at the top (the script refuses to run with placeholders)
notepad deploy\sccm\Remediate-AIOpsReader.ps1
```

Then create a Configuration Item with these settings, add it to a baseline, and deploy the
baseline to the server collection with remediation enabled (details in [§3](#3-fleet-jea-endpoint)):

| Setting | Value |
|---|---|
| Setting type / data type | Script / String |
| Discovery script | `deploy\sccm\Detect-AIOpsReader.ps1` (unchanged) |
| Remediation script | `deploy\sccm\Remediate-AIOpsReader.ps1` (edited in 2.) |
| Run scripts by using the logged on user credentials | **unchecked** (runs as SYSTEM) |
| Compliance rule | value equals `Compliant`; run the remediation script when noncompliant |

**Option B — `Install-JeaEndpoint.ps1` (a handful of servers, labs).** Run from any admin
workstation as an administrator of the target servers:

```powershell
.\deploy\jea\Install-JeaEndpoint.ps1 -ComputerName <server1-fqdn>,<server2-fqdn> -Principal '<DOMAIN>\gMSA-AIOps$'
```

It prints one line per server: `Registered`, `Skipped-DomainController` or `Failed` with the
reason. Add `-WhatIf` for a dry run that only connects and checks.

### Step 5 — SCOM endpoint (optional, on the SCOM management server)

```powershell
# 1. Operations Console -> Administration -> User Roles -> "Read-Only Operators" -> add the gMSA
# 2. copy deploy\jea\scom\ to the management server and run there, elevated:
.\Register-AIOpsScomReader.ps1 -Principal '<DOMAIN>\gMSA-AIOps$'
```

Enables the seven `get_scom_*` tools. Add `ScomServer = '<scom-server-fqdn>'` to the
parameters in step 6.

### Step 6 — Preflight (MCP host, elevated)

```powershell
$p = @{
    PublishDir       = '.\publish'
    ServiceAccount   = '<DOMAIN>\gMSA-AIOps$'
    SqlServer        = '<sql-server>'
    Servers          = '<server1-fqdn>', '<server2-fqdn>'      # the fleet servers of the nightly inventory sweep
    AllowedClientIps = '<llm-client-ip>'                       # who may call the MCP endpoint
    # optional:
    # ScomServer        = '<scom-server-fqdn>'
    # AlertSourceIps    = '<scom-server-ip>', '<zabbix-server-ip>', '<grafana-ip>'   # who may send alerts, §12
    # EmbeddingEndpoint = 'http://<embedding-host>:8000'
    # QdrantEndpoint    = 'http://<qdrant-host>:6334'
    # LinuxServers        = '<linux1-fqdn>', '<linux2-fqdn>'                          # §10
    # LinuxKnownHostsFile = 'C:\ProgramData\AiOpsMcp\secrets\linux_known_hosts'
    # LinuxIdentityFile   = 'C:\ProgramData\AiOpsMcp\secrets\linux_id_ed25519'
    # ZabbixUrl           = 'https://<zabbix-host>'                                   # §11
    # ZabbixTokenFile     = 'C:\ProgramData\AiOpsMcp\secrets\zabbix.token'
    # GrafanaUrl          = 'https://<grafana-host>'                                  # §11
    # GrafanaTokenFile    = 'C:\ProgramData\AiOpsMcp\secrets\grafana.token'
}
.\deploy\Test-AiOpsPrerequisites.ps1 @p
```

Read-only. One `PASS` / `WARN` / `FAIL` line per check; fix every `FAIL` before continuing.
The network checks run as you, not as the gMSA: they show that a port is open and that the
endpoint exists, not that the gMSA is let in — step 8 shows that.
Whether the endpoint exists is only shown to an administrator of that server; anyone else gets a `WARN`.

### Step 7 — Install (MCP host, elevated, same PowerShell window)

```powershell
.\deploy\Install-AiOpsMcp.ps1 @p
```

Copies the files to `C:\AiOpsMcp`, writes `appsettings.Production.json`, registers and starts
the `AiOpsMcp` service under the gMSA, and checks that the endpoint answers on port 5100.

### Step 8 — Verify (MCP host, elevated)

```powershell
Get-Service AiOpsMcp                                                   # Running
Get-ChildItem C:\AiOpsMcp\logs | Sort-Object LastWriteTime | Select-Object -Last 1 | Get-Content -Tail 30
```

Then connect a client from one of the `AllowedClientIps` hosts ([§9](#9-clients)) and ask for
something that needs the fleet, for example the services of one server (`get_inventory`).
A result means the whole chain works as the gMSA: Kerberos, WinRM, the JEA endpoint.
`unreachable` or an access error: see [§8](#8-troubleshooting).

---

# Reference

## 1. Package contents

```
build.ps1                       (repo root) builds artifacts\AiOpsMcp-<version>.zip
deploy/
  README.md                     this file
  Test-AiOpsPrerequisites.ps1   read-only preflight for the MCP host
  Install-AiOpsMcp.ps1          MCP host: install or upgrade the Windows Service (gMSA)
  Uninstall-AiOpsMcp.ps1        MCP host: remove the Windows Service
  Set-AiOpsSecret.ps1           MCP host: store a Zabbix or Grafana API token, encrypted (§11)
  New-AiOpsSshKey.ps1           MCP host: create the SSH key of the service (§10)
  SecretFolder.ps1              shared by those two, the installer and the preflight: who may write to their folders
  appsettings.Production.example.json   every setting, for reference (§2)
  jea/                          the fleet endpoint
    AIOpsReader.psrc              read-only role capability - THE security boundary
    AIOpsReader.pssc              session configuration (RestrictedRemoteServer, NoLanguage, transcripts)
    Register-AIOpsReader.ps1      idempotent registration, run locally on a server as SYSTEM/admin
    Install-JeaEndpoint.ps1       pushes the three files above to named servers without SCCM
    scom/                         the SCOM management server endpoint (one host, optional)
  linux/                        Linux servers (§10)
    aiops-reader                  read-only role - THE security boundary on Linux
    install-aiops-reader.sh       Linux server, root: account, role, sshd settings
    uninstall-aiops-reader.sh     Linux server, root: removes all of it
    tests/                        test suites of these scripts
  zabbix/
    media_aiops.yaml              Zabbix: media type that sends problems to the MCP host (§12)
  sccm/                         Configuration Baseline scripts
    Detect-AIOpsReader.ps1        discovery: prints Compliant / NonCompliant
    Remediate-AIOpsReader.ps1     remediation: stages jea/* and runs the register script
  sql/
    CreateDatabase.sql          one-time database bootstrap (collation pinned)
```

| Script | Runs on / as | Changes |
|---|---|---|
| `build.ps1` | build machine | writes only under `artifacts\` |
| `Test-AiOpsPrerequisites.ps1` | MCP host, operator, elevated | nothing |
| `Install-AiOpsMcp.ps1` | MCP host, elevated | install directory, config, the `AiOpsMcp` service |
| `Uninstall-AiOpsMcp.ps1` | MCP host, elevated | removes the service; the directory only with `-RemoveFiles` |
| `Register-AIOpsReader.ps1` | fleet server, SYSTEM or admin | `AIOpsJea` module, transcript directory, `AIOpsReader` session configuration; restarts WinRM, and Windows moves that service to `LocalSystem` (§7) |
| `Install-JeaEndpoint.ps1` | admin workstation, operator | stages into `C:\ProgramData\AIOps\Deploy` on each target and runs the register script there |
| `Detect-` / `Remediate-AIOpsReader.ps1` | fleet server, SYSTEM (SCCM) | detect: nothing; remediate: as `Install-JeaEndpoint.ps1`, from the content source |
| `Register-AIOpsScomReader.ps1` | SCOM management server, admin | `AIOpsScomReader` session configuration; restarts WinRM |
| `Set-AiOpsSecret.ps1` | MCP host, elevated | the token file, and its directory when it does not exist |
| `New-AiOpsSshKey.ps1` | MCP host, elevated | the key pair, and its directory when it does not exist |
| `install-aiops-reader.sh` | Linux server, root | account `aiops-reader`, `/opt/aiops-reader`, `/etc/aiops-reader`, its key file and its block in the sshd configuration; reloads sshd |

## 2. Configuration (`appsettings.Production.json`)

The installer writes this file next to the executable from its parameters; you normally never
create it by hand. Settings without an installer parameter are edited in the file afterwards,
followed by `Restart-Service AiOpsMcp`. They survive upgrades: a re-run only merges the
parameters that were actually passed (`-SqlServer` and `-Servers` are mandatory and therefore
always rewritten). `appsettings.Production.example.json` lists every setting with its default;
JSON cannot carry comments, so the explanation is here. The file never contains a credential:
the settings ending in `File` name a file that holds one.

| Setting | Installer parameter | Meaning |
|---|---|---|
| `Urls` | `-Port` | Listen address, `http://0.0.0.0:5100`. |
| `Mcp:AllowedClientIps` | `-AllowedClientIps` | Exact IPs allowed to call the MCP endpoint. Empty = any source (see §5). No ranges, no host names. |
| `Alerts:AllowedSourceIps` | `-AlertSourceIps` | Exact IPs allowed to post alerts to `/webhooks/*`, one list for SCOM, Zabbix and Grafana. Empty = any source. |
| `Alerts:ForwardUrl` | — | Orchestrator URL that receives normalized alerts. Empty = alerts are accepted and logged, not forwarded. See §12. |
| `Alerts:QueueCapacity`, `ForwardAttempts`, `ForwardRetryDelayMs` | — | In-memory alert queue size, forward retries and delay. |
| `Alerts:MaxBodyBytes` | — | Request size limit, 1 MB (1048576); larger is rejected with 413. If your file sets the earlier 65536, raise it before you connect Grafana. |
| `Scom:ManagementServer` | `-ScomServer` | FQDN of the SCOM management server. Empty disables the `get_scom_*` tools. |
| `Scom:JeaEndpointName` | — | `AIOpsScomReader`. |
| `Linux:Servers` | `-LinuxServers` | Linux servers the tools may reach, by FQDN. Also the allow-list: no other name is ever contacted. With `Inventory:SqlConnectionString` set, the nightly sweep reads them too (§10). Empty hides the `get_linux_*` tools. |
| `Linux:KnownHostsFile` | `-LinuxKnownHostsFile` | Host keys of those servers, mandatory. An unknown or changed key is refused, never learned. |
| `Linux:IdentityFile` | `-LinuxIdentityFile` | SSH private key. Empty = Kerberos as the service account. |
| `Linux:User`, `Port`, `SshPath` | — | `aiops-reader`, `22`, and the OpenSSH client of Windows (`System32\OpenSSH\ssh.exe`). For another port see §10. |
| `Linux:MaxConcurrency`, `PerServerTimeoutSeconds`, `ConnectTimeoutSeconds` | — | Fan-out tuning (10 / 30 / 10). Keep the server timeout at 30 or more: the role gives itself 25 seconds, and connecting comes on top. |
| `Zabbix:Url`, `Grafana:Url` | `-ZabbixUrl`, `-GrafanaUrl` | Root URL, with its sub-path if there is one, for Zabbix without `api_jsonrpc.php`. Empty hides the tools. |
| `Zabbix:TokenFile`, `Grafana:TokenFile` | `-ZabbixTokenFile`, `-GrafanaTokenFile` | File written by `Set-AiOpsSecret.ps1`. |
| `Zabbix:AllowInsecureHttp`, `Grafana:AllowInsecureHttp` | `-AllowInsecureHttp` | Accept `http://`, which sends the token in clear text. Labs only. The parameter sets both and survives upgrades; `-AllowInsecureHttp:$false` turns it off again. |
| `Zabbix:TimeoutSeconds`, `Grafana:TimeoutSeconds` | — | Time for one API request (30, at most 300). |
| `Directory:LdapServer` | — | DC or domain DNS name for `resolve_servers`. Empty = the host's own domain. |
| `Directory:DefaultSearchBase` | — | Search base DN. Empty = the domain's default naming context. |
| `Directory:PageSize`, `TimeoutSeconds` | — | LDAP paging and bind/search timeout. |
| `Inventory:SqlConnectionString` | `-SqlServer` | Integrated security only. Empty disables persistence (`get_inventory` still works live). |
| `Inventory:Servers` | `-Servers` | Fleet (Windows) servers of the nightly inventory sweep, by DNS name. A server that is no longer in the list is not found by `search_inventory` any more, and the sweep deletes its stored inventory once that is a week old. MCP hosts with different lists can therefore share a database, but each also deletes the servers that another one has not reached for a week. |
| `Inventory:NightlyHourLocal` | — | Local hour (0–23) at which the sweep starts. |
| `Inventory:EmbeddingEndpoint` | `-EmbeddingEndpoint` | OpenAI-compatible embedding service, e.g. `http://<embedding-host>:8000`. |
| `Inventory:QdrantEndpoint` | `-QdrantEndpoint` | e.g. `http://<qdrant-host>:6334`. `search_inventory` needs both endpoints; with either empty it is disabled. With `Linux:Servers` set, its literal search works on SQL alone (§10). |
| `Inventory:EmbeddingModel`, `EmbeddingDimensions`, `QdrantCollection` | — | `bge-m3`, `1024`, `aiops-inventory`. A vector of another length is rejected. |
| `Remoting:JeaEndpointName`, `WinRmPort` | — | `AIOpsReader`, `5985`. |
| `Remoting:MaxConcurrency`, `PerServerTimeoutSeconds`, `MaxSessions`, `OpenTimeoutSeconds` | — | Fan-out tuning (20 / 30 / 100 / 15). Do not raise concurrency past the fleet's WinRM quotas. |

## 3. Fleet JEA endpoint

**Domain controllers are out of scope** (a JEA virtual account on a DC has DC privileges).
Keep them out of the collection; as a safety net the discovery script reports DCs as
Compliant, the remediation script exits on a DC, `Install-JeaEndpoint.ps1` skips them, and
the register script — which every rollout path ends in — refuses a DC unless
`-AllowDomainController` is passed. `resolve_servers` never returns DCs either.

**The scripts do not reconfigure WinRM**: no listener, quota or start type changes, the register
script only adds a session configuration beside the existing ones. Windows itself, however, moves
the WinRM service into a process of its own under `LocalSystem` when it registers an endpoint
with a virtual account (§7). `-EnsureWinRm` exists for hosts without managed WinRM and is not
used by either rollout option.

**Do not edit `AIOpsReader.psrc` per environment** — only the principal differs, and it is a
parameter. Any change to the role's cmdlets, their parameters or its function is a security decision.

**The baseline compares content, not just existence.** `Detect-AIOpsReader.ps1` embeds the
SHA256 of the three files in `deploy/jea` and reports NonCompliant when a server has another
version of one of them, so a change of any of them redeploys:

| File | What is compared on the server |
|---|---|
| `AIOpsReader.psrc` | the deployed copy below `Program Files\WindowsPowerShell\Modules\AIOpsJea` |
| `AIOpsReader.pssc` | the file WinRM uses for the registered endpoint. One that was registered by hand or edited afterwards is noticed too |
| `Register-AIOpsReader.ps1` | the stamp `AIOpsReader.registered` in the module folder, which the script leaves as its last step |

Whenever one of them changes, in the same commit:

```powershell
Get-FileHash deploy\jea\AIOpsReader.ps*, deploy\jea\Register-AIOpsReader.ps1 | Format-List Path, Hash    # -> $expected...Hash in Detect-AIOpsReader.ps1
```

A unit test fails the build while they disagree. Servers set up with `Install-JeaEndpoint.ps1`
are re-pushed by running it again; it always registers the files next to it.

**Every redeployment restarts WinRM on the server.** That includes the first one after an update
from a version whose baseline compared only `AIOpsReader.psrc`: the servers have no stamp yet, so
each of them becomes NonCompliant once and is registered again. A changed Configuration Item
reaches every collection its baseline is deployed to, so with SCCM the order matters:

1. Limit the deployment of the baseline to a pilot collection. The other servers keep the endpoint
   they have.
2. Copy all three files to the content source.
3. Paste the new discovery script into the Configuration Item. If this came before the copy, servers
   would register the old files again, stay NonCompliant and restart WinRM at every evaluation.
4. When the pilot is still Compliant after its second evaluation, deploy the baseline to the other
   servers again, in a maintenance window.

**If you sign the scripts**, sign `Register-AIOpsReader.ps1` before anything else: the signature
changes its hash. Put the hash of the signed file into `$expectedRegisterHash`, then sign the
discovery script and paste it. With the hash of the unsigned file no server ever becomes Compliant,
and each restarts WinRM at every evaluation. Leave the `.psrc` and the `.pssc` as they are.

**The principal is not compared**, because the discovery script does not know it. After changing
`$principal` in the remediation script, wait until the clients have received the new Configuration
Item, then delete the stamp on the servers. A client that still has the old one would register the
old principal again and report Compliant. The next evaluation registers the new principal; the
second command shows which one a server has:

```powershell
Remove-Item "$env:ProgramFiles\WindowsPowerShell\Modules\AIOpsJea\AIOpsReader.registered"
```

```powershell
(Get-PSSessionConfiguration -Name AIOpsReader).RoleDefinitions.Keys
```

**Staging.** Both rollout options stage the three files in `C:\ProgramData\AIOps\Deploy` and
run the register script from there with administrative rights. That directory and its parent
are therefore given a protected DACL (SYSTEM + Administrators, inheritance off; the parent
additionally keeps read/traverse for Authenticated Users on that folder alone), and a
directory that already exists with any other owner than SYSTEM or Administrators is refused
rather than trusted (`Install-JeaEndpoint.ps1` also accepts the operator as owner). The
generated session configuration file is written under `Program Files`, not `%TEMP%`.

**Transcripts** land in `C:\ProgramData\AIOps\Transcripts`, locked by the register script to
SYSTEM + Administrators with inheritance disabled (the inherited ProgramData ACL would let
any local user read full command output). The script refuses the folder or its parent, and leaves
a registered endpoint as it is, when one of them is a link or belongs to anybody but SYSTEM,
Administrators, the account that runs the script, or the owner of the `AIOpsJea` module folder:
any local user can create folders in `C:\ProgramData`, and their owner could open them again.

**How `Install-JeaEndpoint.ps1` survives the WinRM restart.** Registering restarts WinRM and
kills the session that started it, so the registration runs as a one-shot scheduled task under
SYSTEM (`AIOps-InstallJeaEndpoint`) — the same identity the SCCM baseline uses, and the full
local token the `WSMan:` provider requires. The task writes its result to a status file; the
script reconnects until that file appears or `-TimeoutSeconds` (default 180) passes, deletes
the task, then probes the endpoint from the workstation.
Log on the target: `C:\ProgramData\AIOps\Deploy\Install-JeaEndpoint.log`.

## 4. SCOM endpoint

Enables the seven `get_scom_*` tools — alerts, health, historical performance, discovered
inventory, alert root cause, monitor state changes and the health of monitoring itself.
Everything SCOM monitors, including domain controllers (otherwise out of scope), becomes
readable through the SDK. Not part of the fleet baseline: one host, registered by hand, and again
when an upgrade brings changed files in `deploy\jea\scom` (§5).

This role runs as the caller (not a virtual account) because SCOM authorizes by SCOM user
role; hence the gMSA must be in "Read-Only Operators". No raw cmdlet is visible: the caller
only sees seven `Get-AIOps*` wrapper functions and the session is `NoLanguage`. Because the
session runs as the caller, the gMSA also gets Modify on the transcript directory there
(SYSTEM + Administrators otherwise); without it JEA cannot start the mandatory transcript
and the session fails to open.

The management server is **not** in the fleet collection, so the WinRM flow to it is a
separate row in §6 — row 1 does not cover it.

## 5. MCP host: install, upgrade, rollback

`Install-AiOpsMcp.ps1` stops the service, copies the files, writes or merges
`appsettings.Production.json`, closes the install directory to everyone but SYSTEM and Administrators
(what you granted on the folder itself stays), grants the gMSA read access to it and modify rights on its
`logs` folder only,
registers the `AiOpsMcp` service (automatic start, restart on failure), starts it and sends
one MCP `initialize` request to the loopback address, or to the IP address in `Urls`.

**The install directory** has to be new, empty or an earlier installation: everything in it except `logs`
and `appsettings.Production.json` is replaced by the package. Any other folder is refused before anything
is changed, and so is one that belongs to somebody other than SYSTEM, Administrators or you, because its
owner could still exchange the program.

**Upgrade**: build a new package, extract it on the host, re-run the installer with the same
parameters. Configuration and logs are kept. The previous installation is copied aside before
the files are replaced; a failed copy is rolled back from it and the service is restarted.
An `appsettings.Production.json` that is not JSON in UTF-8 is refused before anything is changed; Windows
PowerShell 5.1 also refuses comments and trailing commas in it, which the service itself accepts.
Also refused is `Mcp:AllowedClientIps` or `Alerts:AllowedSourceIps` written as text instead of a list, unless
the run sets that list anew.
A new version can bring a change of the database schema, so the gMSA needs `db_ddladmin` (Quick start,
step 3) at every upgrade, not only at the first start. Without it no inventory is stored, neither of
Windows nor of Linux servers, and the log says *Inventory schema migration failed*.

**The roles on the other servers are not upgraded by this.** Upgrade the MCP host first, then compare
these files with those of the previous package and distribute what has changed:

| Changed | To do |
|---|---|
| `deploy\jea\AIOpsReader.*`, `Register-AIOpsReader.ps1` | the rollout of [§3](#3-fleet-jea-endpoint) |
| `deploy\jea\scom\*` | copy the folder to the SCOM management server and run `Register-AIOpsScomReader.ps1` again (step 5); it restarts WinRM there |
| `deploy/linux/aiops-reader` | run `install-aiops-reader.sh` again on each Linux server, with all its parameters (§10) |

Until then the corrections in them are missing, and a tool can be refused a command that only the new
role allows.

**Rollback to an earlier version**: re-run the installer with `-PublishDir` pointing at the
`publish\` folder of the earlier package (keep the previous zip). The database schema is
migrated forward by the application and is not rolled back by this. Going back to a version without
Linux servers in the inventory, its `search_inventory` still finds the Linux servers in
Qdrant: delete the collection `aiops-inventory` and restart the service, and the next nightly sweep
fills a new one.

**`-AllowedClientIps` (`Mcp:AllowedClientIps`) is the only application-level access control
on this endpoint.** The MCP endpoint has no authentication by design (no credential may live
in config), and reaching port 5100 means read access to every server in the fleet, so list
the LLM client hosts explicitly. An empty list means *any* source may call every tool; the
service logs a warning at startup in that case and so does the installer. The alert webhooks
have their own separate list (`-AlertSourceIps` → `Alerts:AllowedSourceIps`; the earlier name
`-ScomSourceIps` still works). When the list of clients is set, the installer's own request
is answered with HTTP 403 — that is a healthy endpoint and the script reports it as such; add
`127.0.0.1` (or the IP address in `Urls`) only if you want it to reach the MCP handler itself.

## 6. Network flows (for the firewall appliances)

TCP unless the row says otherwise; scope every rule to the named source, never "any".
Nothing connects from the fleet toward the MCP host.

| # | Source → Destination | Port | Purpose |
|---|---|---|---|
| 1 | MCP host → every fleet server | 5985/TCP | WinRM/JEA (Kerberos, encrypted) |
| 2 | MCP host → SCOM management server | 5985/TCP | WinRM/JEA to `AIOpsScomReader` (§4; this host is not in the fleet collection, so row 1 does not cover it) |
| 3 | MCP host → domain controllers | 88/UDP + 88/TCP, 389/UDP + 389/TCP | Kerberos (starts on UDP, falls back to TCP for large tickets) and LDAP: the serverless bind locates a DC with CLDAP over UDP 389, then binds over TCP 389 |
| 4 | MCP host → SQL Server | 1433/TCP | inventory snapshots |
| 5 | LLM client host(s) → MCP host | 5100/TCP | MCP endpoint (no authentication by design; keep it to these hosts and to `Mcp:AllowedClientIps`) |
| 6 | SCOM management server(s), Zabbix server(s), Grafana → MCP host | 5100/TCP | alert webhooks, `/webhooks/*` (only with §12) |
| 7 | MCP host → embedding host | 8000/TCP | embeddings (only with `search_inventory`) |
| 8 | MCP host → Qdrant host | 6334/TCP | vector index (only with `search_inventory`) |
| 9 | MCP host → every Linux server | 22/TCP, or `Linux:Port` | SSH to the read-only role, for the tools and once a night for the inventory (only with §10) |
| 10 | MCP host → Zabbix frontend | 443/TCP, or the port in `Zabbix:Url` | Zabbix API (only with §11). Not 10050 or 10051: no agent or Zabbix server is contacted |
| 11 | MCP host → Grafana | 443/TCP, or the port in `Grafana:Url` | Grafana API (only with §11). Grafana itself queries its data sources |
| 12 | MCP host → orchestrator | the port in `Alerts:ForwardUrl` | forwarded alerts (only with §12) |

LDAPS (636) and the global catalog (3268/3269) were **dropped** from the DC row: the code
binds over plain LDAP on the default port 389 and never queries the global catalog. Add them
only if `Directory:LdapServer` is later pointed at a GC or switched to LDAPS.

Rollout-time only, not needed by the running system: `Install-JeaEndpoint.ps1` connects from
the admin workstation to the target servers on 5985/TCP; the SCCM remediation reads the
content source share from each server (SMB, 445/TCP).

## 7. Uninstall

**MCP host** (elevated):

```powershell
.\deploy\Uninstall-AiOpsMcp.ps1                 # stops and deletes the service; keeps C:\AiOpsMcp
.\deploy\Uninstall-AiOpsMcp.ps1 -RemoveFiles    # also deletes the install directory (config and logs)
```

The equivalent by hand: `Stop-Service AiOpsMcp; sc.exe delete AiOpsMcp; Remove-Item C:\AiOpsMcp -Recurse -Force`.

**JEA endpoint on a fleet server** (elevated, locally on the server — unregistering restarts
WinRM and drops remote sessions). With SCCM, remove the baseline deployment first, otherwise
the next evaluation registers the endpoint again.

```powershell
Unregister-PSSessionConfiguration -Name AIOpsReader -Force
Remove-Item "$env:ProgramFiles\WindowsPowerShell\Modules\AIOpsJea" -Recurse -Force
Remove-Item 'C:\ProgramData\AIOps' -Recurse -Force      # transcripts and staging - archive the transcripts first if they must be retained
```

One thing stays behind. When an endpoint with a virtual account is registered, Windows moves the
WinRM service into a process of its own and changes its account from `NetworkService` to
`LocalSystem`; unregistering does not undo that. WinRM works either way. To put the service back,
first make sure that no other endpoint on the server runs under a virtual account, a gMSA or
stored credentials (the first command must return nothing), then run the rest in Windows
PowerShell at the server itself, not over a remote session. The values are the defaults of Windows
Server 2025; for another version, read them with `sc.exe qc WinRM` and `sc.exe qprivs WinRM` on a
server that never had such an endpoint.

```powershell
Get-PSSessionConfiguration | Where-Object { "$($_.RunAsVirtualAccount)" -eq 'True' -or $_.GroupManagedServiceAccount -or $_.RunAsUser }
```

```powershell
Stop-Service WinRM -Force
sc.exe config WinRM type= share obj= 'NT AUTHORITY\NetworkService' password= '""'
sc.exe privs WinRM 'SeAssignPrimaryTokenPrivilege/SeAuditPrivilege/SeChangeNotifyPrivilege/SeCreateGlobalPrivilege/SeImpersonatePrivilege'
Start-Service WinRM
```

**SCOM management server**: the same three commands with `-Name AIOpsScomReader`, and remove
the gMSA from the "Read-Only Operators" user role.

**Linux server** (root, from a copy of `deploy/linux`): `bash uninstall-aiops-reader.sh`. It
removes the account, the role and its sshd settings, and reloads sshd.

**Stored inventory**: take a retired server out of `Inventory:Servers` or `Linux:Servers`.
`search_inventory` then leaves it out, and the nightly sweep deletes what is stored of it a week after
its last run, but nothing of Windows servers in a night that reached none of them. When one of the
lists becomes empty there is no such sweep for it any more, and its rows stay until you delete them.
The entries in Qdrant stay too, but `search_inventory` leaves them out. To remove them, delete the
collection (`aiops-inventory`): the next sweep of the other list fills a new one.

```powershell
sqlcmd -S <sql-server> -E -d AiOpsInventory -Q 'DELETE FROM dbo.LinuxInventory'     # when Linux:Servers is empty
sqlcmd -S <sql-server> -E -d AiOpsInventory -Q 'DELETE FROM dbo.ServerInventory'    # when Inventory:Servers is empty
```

**Zabbix, Grafana**: revoke the API token there and delete the read-only account.

**Alerts** (§12): delete the subscription and the command channel in SCOM, the action and the media
type in Zabbix, the notification policy and the contact point in Grafana.

**Keys and tokens on the MCP host**, which the uninstaller leaves alone:
`Remove-Item C:\ProgramData\AiOpsMcp\secrets -Recurse`.

**The rest**, when the environment is retired:

```powershell
sqlcmd -S <sql-server> -E -Q 'DROP DATABASE AiOpsInventory; DROP LOGIN [<DOMAIN>\gMSA-AIOps$];'
Uninstall-ADServiceAccount 'gMSA-AIOps'         # on the MCP host
Remove-ADServiceAccount 'gMSA-AIOps'            # domain admin
```

plus the Qdrant collection (`aiops-inventory`) if `search_inventory` was used, and the
firewall rules of §6.

## 8. Troubleshooting

**A tool reports a server as `unreachable`, or access is denied.** Run the preflight with
that server in `-Servers`. `WinRM: FAIL` → flow 1 of §6 is not open from the MCP host, or
WinRM is not running there. `AIOpsReader: FAIL` → the endpoint is not registered on that
server (step 4; a domain controller never gets it). `AIOpsReader: WARN` → run the preflight as an
administrator of that server, otherwise it cannot tell. Both `PASS` but the service is still
refused → the endpoint was registered for a different principal: re-run step 4 with the
exact account the service runs as (`sc.exe qc AiOpsMcp`). The SCCM baseline does not notice a
wrong principal, so there correct `$principal` and delete the stamp (§3). Or check that the
server is listed by DNS name, not IP (Kerberos). The server's own view is in
`C:\ProgramData\AIOps\Transcripts` and the Microsoft-Windows-WinRM/Operational event log.

**The service does not start, or the installer ends with "MCP endpoint did not answer".**
Look at the newest file in `C:\AiOpsMcp\logs` first (elevated), then the System event log (source
Service Control Manager). Usual causes: the host may not retrieve the gMSA password
(`Test-ADServiceAccount` prints False — fix the gMSA's
`PrincipalsAllowedToRetrieveManagedPassword`; a new group membership of the host needs a
reboot); the account lacks the "Log on as a service" right (event 7041 — grant it by policy);
the gMSA has no login or roles on the database (step 3); the port is taken by another process
(preflight `Port` line). A client that gets HTTP 403 from a running service is not in
`Mcp:AllowedClientIps` — the rejected address is in the log.

**The SCCM baseline stays NonCompliant or the remediation reports an error.** The
remediation's error text says which: *"has not been configured"* → the placeholders at the
top of `Remediate-AIOpsReader.ps1` were not replaced before pasting; *"Content source … is
unreachable"* → the share or NTFS ACL does not grant read to the computer accounts; *"already
exists and is owned by …"* or *"is not a real folder owned by …"* → `C:\ProgramData\AIOps`, or the
`Deploy` or `Transcripts` folder in it, was created by someone other than SYSTEM/Administrators —
inspect it, then remove it with everything in it; *"does not resolve on this server"* → a typing error
in `$principal`, or no domain controller answered. Remediation succeeds but the server is
NonCompliant again at the next evaluation → a file in the content source is not the version
whose hash is embedded in the discovery script: copy all three again, or embed the hash of the
signed file if you sign them (§3).
If scripts are blocked outright, check the PowerShell execution policy the configuration item runs
under (Client Settings → Computer Agent). Under All Signed, `Register-AIOpsReader.ps1` has to be
signed as well as the two scripts in the Configuration Item.

**The build stops with `NU190x`.** `NU1901`–`NU1904` name a package version with a published
vulnerability. They are warnings, except where the environment variable `CI` is `true`; how to
fix one is in `Directory.Build.props`. `NU1900` and `NU1905` only say that the NuGet source has
no vulnerability data, as is usual for an internal feed.

**`get_linux_*`, Zabbix or Grafana tools are missing in the client.** Tools of an integration
without `Linux:Servers`, `Zabbix:Url` or `Grafana:Url` are not offered. After a change restart
the service, then reconnect the client.

**A Linux server is `unreachable`.** The error says why. *Host key* → the line of that server in
the known-hosts file is missing or is written with another name than `Linux:Servers`; if the key
changed, find out why before you replace it. *cannot use Linux:IdentityFile* → the key file on the
MCP host: the service account cannot read it, or it is damaged.
*Permission denied* → the key was not installed
there, or `--from` names another address than the one the MCP host connects from. On the server:
`journalctl -u sshd` (`-u ssh` on Debian and Ubuntu) and `journalctl -t aiops-reader`.

**`search_inventory` does not find a server or something installed on it.** The nightly sweep fills
the inventory, so a new server appears after the next run. Search for the name in double quotes: the
`notes` of the answer then name up to ten servers without a snapshot, with an incomplete one, and
with one older than two days. (Without `Linux:Servers`, `search_inventory` knows neither quotes nor
`notes`.) The reason is in the newest file in `C:\AiOpsMcp\logs`: look for *Inventory sweep*, *Linux
sweep* and *Inventory of <server> is incomplete*.

**Zabbix answers "Not authorized" although the token is right.** Apache may drop the
`Authorization` header: set `CGIPassAuth On`. Behind an nginx proxy:
`proxy_set_header Authorization $http_authorization;`.

**Zabbix or Grafana finds nothing.** Usually the read-only account may not see the object: Zabbix
needs Read on the host group, Grafana the Viewer role on the folder. A Zabbix host is listed without its
templates → Read on the groups of the templates (§11).

**Zabbix or Grafana alerts do not arrive.** The sender shows the answer of the MCP host: Zabbix under
*Reports → Action log*, Grafana next to the contact point. The log of the service has the other side.
404 → `Zabbix:Url` or `Grafana:Url` is not set, and without it the endpoint does not exist. 403 → the
sender is not in `Alerts:AllowedSourceIps`; its address is in the log. 413 → lower *Max Alerts* of the
contact point, or raise `Alerts:MaxBodyBytes`. 415 → an extra header in Grafana replaces the content type
`application/json`. 400 → a custom payload in Grafana, or a field that SCOM's command did not fill (§12).
The *Test* dialog of a media type in Zabbix does not fill in macros: it ends with the message about
*Send to*, or with 400 when only the address is typed in. Test with a real problem instead.
Accepted but not at the orchestrator → `Alerts:ForwardUrl`, and flow 12 of §6; *answered with a redirect*
in the log → enter the address that takes the alert itself (§12). No line in the log and no error in
Grafana → the rule names its contact point directly and passes the notification policies by (§12, step 3 for Grafana).

## 9. Clients

- **Claude Code**: `claude mcp add --transport http aiops http://<mcp-host>:5100/`
- **Onyx**: Admin Panel → MCP Actions → URL `http://<mcp-host>:5100/`, No Auth.

The full integration suite (the Windows, SCOM and Active Directory tools, including the proof that
JEA rejects write cmdlets, and the collect → SQL round trip) needs the repository and the
SDK, one server that has the endpoint, and — because the tests connect as whoever runs them —
an account that is a principal of that endpoint. A test whose variable is not set is skipped and the
run still passes, so look at the number of skipped tests:

```powershell
$env:AIOPS_LAB_SERVER = '<fleet-server-fqdn>'
$env:AIOPS_SQL_CONNECTION = 'Server=<sql-server>;Database=AiOpsInventory;Integrated Security=true;TrustServerCertificate=true'
$env:AIOPS_AD_FILTER = '<server-name-pattern>'  # from a domain-joined machine
$env:AIOPS_SCOM_SERVER = '<scom-server-fqdn>'  # optional; your account needs what the gMSA got in step 5
dotnet test tests/AiOps.Mcp.LabTests
```

The tests of the inventory storage need no fleet server: only a SQL Server with an account that may
create databases there, and a Qdrant. Each test creates a database or a collection with a name of its
own and removes it again:

```powershell
$env:AIOPS_SQL_SERVER = '<sql-server>'
$env:AIOPS_QDRANT_ENDPOINT = 'http://<qdrant-host>:6334'
dotnet test tests/AiOps.Mcp.LabTests --filter "SqlInventoryRepositoryTests|QdrantVectorIndexTests"
```

## 10. Linux servers (optional)

Enables `get_linux_servers`, `get_linux_logs`, `get_linux_metrics` and `get_linux_inventory` for
servers with systemd and OpenSSH. The MCP host signs in over SSH as the unprivileged account
`aiops-reader`. Whatever it asks for, sshd runs one script (`aiops-reader`, a forced command),
which knows three operations, uses no sudo and writes nothing. There is no shell, no port
forwarding and no file transfer for the account. That script is the security boundary: do not
edit it per environment, and treat every change to it as a security decision.

**Tested distributions.** CI runs the role with the tools of RHEL 7 (as Oracle Linux), 8, 9 and
10, SLES 15 and 16, Debian 12 and 13, and Ubuntu 22.04, 24.04 and 26.04. On all of them but
RHEL 7 it also installs the role, signs in with a key and removes everything again. No systemd
runs in the container of RHEL 7, so reading logs, services and timers is not covered there
either. All but Ubuntu 24.04 are containers with the packages of the vendor, so the kernels of
the distributions and SELinux in enforcing mode are not covered.

The MCP host needs the OpenSSH client, which Windows Server 2019 and later offer as a capability.
If `C:\Windows\System32\OpenSSH\ssh.exe` is missing (elevated; without internet access this needs
a Features on Demand source):

```powershell
Add-WindowsCapability -Online -Name OpenSSH.Client~~~~0.0.1.0
```

**1. Create the key** (MCP host, elevated). It has no passphrase; its ACL protects it. The
script creates the `secrets` folder for SYSTEM, Administrators and the service account only, and
refuses an existing one that ordinary users can write to.

```powershell
.\deploy\New-AiOpsSshKey.ps1 -Path C:\ProgramData\AiOpsMcp\secrets\linux_id_ed25519 -ServiceAccount '<DOMAIN>\gMSA-AIOps$'
```

**2. Install the role** (each Linux server, root). Copy `deploy/linux` and the *public* key
(`linux_id_ed25519.pub`) to the server:

```bash
bash install-aiops-reader.sh --public-key-file linux_id_ed25519.pub --from <mcp-host-ip>
```

- The key is accepted from the `--from` address only.
- The script tests the sshd configuration before it reloads sshd and puts the previous one back
  if the test fails. Keep a second root session open all the same.
- Running it again applies new parameters, or the role of a newer package; its parameters always
  describe the complete state.
- If the sshd configuration has `Match` blocks that depend on the connection, the script stops
  or warns and says what to check.

**3. Collect the host keys** (MCP host, elevated). The script ends by printing them, one line per key.
Copy one line per server from that console (not from `ssh-keyscan`, which would trust the
network), and make sure that it starts with the exact name you use in `LinuxServers`:

```powershell
Add-Content C:\ProgramData\AiOpsMcp\secrets\linux_known_hosts '<linux1-fqdn> ssh-ed25519 AAAA...' -Encoding ascii
```

**4. Configure**: run steps 6 and 7 of the quick start again with `LinuxServers`,
`LinuxKnownHostsFile` and `LinuxIdentityFile`.

**5. Check**: reconnect the LLM client, so that it sees the new tools, and have it call
`get_linux_metrics` for every server. The preflight cannot sign in as the service, so a wrong
`--from` address or a key that was not accepted shows only here. (`get_linux_servers` proves
nothing: it returns the configured list.)

**Another SSH port.** Write the host key line with `[<linux1-fqdn>]:2222` in place of the name,
run the preflight as `.\deploy\Test-AiOpsPrerequisites.ps1 @p -LinuxPort 2222`, and after the
installer set `Linux:Port` in `appsettings.Production.json`. One port applies to all servers.

**Kerberos instead of a key.** For servers that are joined to the domain: install with
`--principal 'gMSA-AIOps$@<DOMAIN-FQDN>' --from <mcp-host-ip>` and leave `LinuxIdentityFile`
out. The server needs its host key in `/etc/krb5.keytab`, and `LinuxServers` must hold the FQDN.
`--from` restricts nothing here. Step 1 is not needed, but the folder for the host keys is
(elevated):

```powershell
. .\deploy\SecretFolder.ps1
Initialize-SecretFolder -Path C:\ProgramData\AiOpsMcp\secrets -ServiceAccount '<DOMAIN>\gMSA-AIOps$'
```

This way has not been tried against a joined server yet.

**What the tools do not show**

- Command-line arguments of processes and of units created by `systemd-run`, because they may
  contain passwords. Log messages are returned as logged, so what a program writes there is visible.
- Log files outside the systemd journal, and the process behind a listening port (only root sees
  it; the tools name the user and the systemd unit).
- Log entries older than the journal, which on many servers is kept in memory and starts at the last
  boot. `get_linux_logs` cannot tell this from a time without entries. `Storage=persistent` in
  `/etc/systemd/journald.conf` keeps the journal across restarts.
- Usage of filesystems below a directory only root can enter. They are named in `error`, and the
  status is `partial`.
- `rebootRequired` when no package on the server keeps track of it.

Every request is logged on the server: `journalctl -t aiops-reader`. `get_linux_logs` leaves
these entries out.

**Nightly inventory.** With `Inventory:SqlConnectionString` set, the nightly sweep also reads every
server in `Linux:Servers`: one request per server at `Inventory:NightlyHourLocal`. There is no
separate switch for it.

- Stored is one row per server in `dbo.LinuxInventory`, without history: system, packages (name and
  version), services, ports, disks, addresses, timers. That is about 40 to 110 KB, at most 400 KB.
  The application creates the table itself; the rights of step 3 are enough.
- An unreachable server keeps its row. A section that could not be read keeps the rows of the last
  good run, with their date and the reason. An incomplete list replaces a complete one only when
  that is more than seven days old.
- What is stored of a server that is no longer in `Linux:Servers` is deleted a week after its last run.

`search_inventory` then searches Windows and Linux servers together. A name in double quotes, such as
`"openssl 1.1.1"` or `"port 8443"`, is looked up literally in the stored packages, services and
ports of all configured servers; this needs SQL only. A question without quotes is answered by
similarity and needs the embedding service and Qdrant. Libraries inside an application, such as a
log4j jar, are not packages and are not found. UDP ports of Windows servers are not stored.

## 11. Zabbix and Grafana (optional)

Both APIs accept only a token. `Set-AiOpsSecret.ps1` encrypts it with DPAPI, so that a copied
file is useless on another machine, and lets only the service account, SYSTEM and
Administrators read it. The service reads the file on every request: to replace a token, run
the script again; no restart is needed. On the MCP host, elevated:

```powershell
.\deploy\Set-AiOpsSecret.ps1 -Path C:\ProgramData\AiOpsMcp\secrets\zabbix.token  -ServiceAccount '<DOMAIN>\gMSA-AIOps$'
.\deploy\Set-AiOpsSecret.ps1 -Path C:\ProgramData\AiOpsMcp\secrets\grafana.token -ServiceAccount '<DOMAIN>\gMSA-AIOps$'
```

Then run steps 6 and 7 of the quick start again with the URL and token file of each. The MCP host
must trust the certificate of the site. For an internal CA import its root certificate for the
machine, not for yourself (elevated):

```powershell
Import-Certificate -FilePath <root-ca.cer> -CertStoreLocation Cert:\LocalMachine\Root
```

To check, reconnect the LLM client and have it call `get_zabbix_hosts` and
`search_grafana_dashboards`. An empty answer without an error means that the account sees nothing:
look at its group or folder permissions.

**What the token may do is decided in Zabbix and Grafana**, so create accounts of their own:

**Zabbix** (6.0 or later)

1. *Users → User roles* (6.0: *Administration → User roles*): new role of type *User*. Clear all
   UI elements but one (Zabbix insists on one, for example *Dashboards*) and all actions, enable API access, and set the API methods to an **allow list** with
   exactly `event.get`, `history.get`, `host.get`, `hostgroup.get`, `item.get`, `problem.get`,
   `trend.get` and `trigger.get`. Up to 7.x an empty list means "no restriction".
2. User group with *Read* (not *Read-write*) on the host groups the LLM may see. To see which templates a
   host uses, the account also needs *Read* on the groups of the templates: tab *Template permissions*, in 6.0
   the host groups that hold them, such as *Templates/Databases*.
3. User with that role, in that group only, and an API token for it with an expiry date.

Parameters of item keys are shown as `[...]` unless they are known to be harmless, because
passwords are often written there. Free text (trigger descriptions, comments, tags, text values)
is returned as it is: use *Secret text* macros instead of literal passwords.

**Grafana** (10 or later)

1. *Administration → Users and access → Service accounts*: new account with the role *Viewer*.
2. Add a token with an expiry date.

A Viewer token can run any query on the data sources of its organization. The tools only run
queries that are stored in a dashboard, with checked variable values, but whoever has the token
is not bound by that. `get_grafana_panel_data` does not apply what Grafana does in the browser
(transformations, ad hoc filters, time shifts) and says so in `notes`. Alerts of an external
Prometheus or Mimir ruler are not included.

## 12. Alerts to an orchestrator (optional)

SCOM, Zabbix and Grafana can send their alerts to the MCP host. It brings them into one shape and
posts each one to `Alerts:ForwardUrl`, the service that starts the LLM (not part of this
repository). Set that URL in `appsettings.Production.json`. Nothing is stored: the queue is in memory.

| Source | Address | Exists |
|---|---|---|
| SCOM | `http://<mcp-host>:5100/webhooks/scom`, as the target of the command channel | always |
| Zabbix | `http://<mcp-host>:5100/webhooks/zabbix` | with `Zabbix:Url` (§11) |
| Grafana | `http://<mcp-host>:5100/webhooks/grafana` | with `Grafana:Url` (§11) |

The endpoints have no authentication: list the senders in `AlertSourceIps` and run steps 6 and 7 of
the quick start again. The parameter replaces the list, so name all of them each time.

**What the orchestrator receives**, one alert per `POST`:

| Field | SCOM | Zabbix | Grafana |
|---|---|---|---|
| `source` | absent | `zabbix` | `grafana` |
| `alertId` | alert id | event id, for `get_zabbix_problem_detail` | one occurrence of the alert |
| `name` | alert name | problem name | rule name, for `get_grafana_alerts` |
| `description` | description | description of the trigger | summary and description of the rule |
| `severity` | `Error`, `Warning`, `Information` | disaster and high: `Error`; average and warning: `Warning`; the others: `Information` | from the label `severity`; `null` without it or for an unusual word |
| `priority` | priority | severity as in the `get_zabbix_*` tools | the label `severity` as written |
| `server` | server of the monitored object | host | from the labels `host`, `hostname`, `server`, `computer`, `nodename` or `instance`; may be `null` |
| `timeRaised` | time raised | time of the problem; `null` before Zabbix 7.2 | time the alert started to fire |
| `receivedAt` | time of arrival | time of arrival | time of arrival |
| `labels` | absent | absent | labels of the alert, at most 30 |
| `dashboardUid`, `panelId` | absent | absent | the panel linked to the rule, for `get_grafana_panel_data` |

```json
{"alertId":"4711","name":"High CPU utilization","description":"CPU utilization is too high.","severity":"Error","priority":"high","server":"lnx01.contoso.local","timeRaised":"2026-07-06T09:30:00+00:00","receivedAt":"2026-07-06T09:30:02+00:00","source":"zabbix"}
```

```json
{"alertId":"c6eadffa33fcdf37-1783330200","name":"High memory usage","description":"Memory is nearly exhausted","severity":"Error","priority":"critical","server":"lnx01.contoso.local","timeRaised":"2026-07-06T09:30:00+00:00","receivedAt":"2026-07-06T09:30:31+00:00","source":"grafana","labels":{"alertname":"High memory usage","instance":"lnx01.contoso.local:9100","severity":"critical"},"dashboardUid":"rYdddlPWk","panelId":"77"}
```

**It must answer with 2xx within 15 seconds**, so before the diagnosis starts. Without that answer the
alert is sent again, by default three times in all (`Alerts:ForwardAttempts`), and the alerts behind it
wait. The same alert can therefore arrive more than once. Recognise it by `source`, `alertId`, `name`
and `server` together: whoever may post to the webhooks can make up an id.

`Alerts:ForwardUrl` must be the address that takes the alert and answers with 2xx itself. A redirect with
301, 302 or 303 is followed without the content of the alert, so it counts as a failed attempt; 307 and
308 repeat the content.

The orchestrator must know `source` before you connect Zabbix or Grafana. The text of an alert comes
from the monitored systems: hand it to the LLM as data, never as an instruction.

**What is not forwarded**

- Recoveries, and in Zabbix updates of a problem (acknowledged, commented, closed). The tools show the
  current state.
- Repeats. Grafana sends all alerts of a group again when one of them changes, and as a
  reminder (every four hours by default); each occurrence is accepted once. SCOM alerts are forwarded
  as they come. A restarted service no longer knows what it accepted, so an alert that is sent again is
  then forwarded again.
- More than 50 new alerts of one Grafana notification, and new ones from Grafana while half of
  `Alerts:QueueCapacity` is waiting: a burst must not push out the alerts of SCOM and Zabbix. The rest
  follows when Grafana sends the group again, at the latest with the reminder; the log has a warning.
- Alerts the orchestrator did not confirm in any attempt, the oldest ones when more than
  `Alerts:QueueCapacity` are waiting, and those still waiting when the service stops, for example for an
  upgrade. The log has a line for each of these cases. Grafana's reminder brings them again, Zabbix and
  SCOM do not.

**SCOM**

A command channel runs a program on the management server; the program has to `POST` a JSON object with
the content type `application/json`. Names are not case-sensitive, and other fields are ignored:

| Field | Accepted names, the first one with a value counts |
|---|---|
| name (required, otherwise 400) | `alertName`, `name`, `title` |
| alert id, for `get_scom_alert_detail` | `alertId`, `id` |
| description | `description` |
| severity | `severity`: 0, 1, 2 or a name |
| priority | `priority` |
| server | `computer`, `server`; without them the computer in `monitoringObjectDisplayName`, `monitoringObjectPath` and `netbiosComputerName`, see below |
| time | `timeRaised`, `timeAdded`, `createdOn`: ISO 8601, UTC without an offset; `d.M.yyyy HH:mm:ss` counts as local time of the MCP host |

```json
{"alertId":"6f1b0c52-3f0e-4a53-9d0e-2b7f7c1f0a11","alertName":"Logical disk free space is low","description":"Disk C: is nearly full.","severity":2,"priority":"High","monitoringObjectDisplayName":"C:","monitoringObjectPath":"srv01.contoso.local","netbiosComputerName":"SRV01","timeRaised":"2026-07-06T09:30:00Z"}
```

Send all three names of the object, as in this example: the display name is the server only when the
object is a computer. For a disk, a web site or a database the path starts with it. A path that starts with
`Microsoft.` names a group that watches the computer, as in heartbeat alerts; then the display name counts.
The NetBIOS name decides when both the display name and the path look like a full host name.

Build the body with a JSON function (`ConvertTo-Json`) and send it as UTF-8: a quotation mark or a line
break in a description breaks a body that is put together from text. `AlertSourceIps`: every management
server that sends notifications.

Windows PowerShell 5.1 writes a time as `/Date(...)/`, which is not read: the alert is forwarded without
it, and the log has a warning. Turn it into text first; SCOM gives UTC but does not mark it as such:
`timeRaised = [datetime]::SpecifyKind($alert.TimeRaised, 'Utc').ToString('o')`

**Zabbix** (6.0 or later)

1. *Alerts → Media types → Import* (6.0: *Administration → Media types*): `deploy/zabbix/media_aiops.yaml`.
2. Add a media to the API user of §11: type *AIOps*, *Send to* `http://<mcp-host>:5100/webhooks/zabbix`.
   Zabbix tells a user only about hosts he may read, so the alerts are about hosts the LLM can look at.
3. *Alerts → Actions → Trigger actions* (6.0: *Configuration → Actions*): new action with the condition
   *Trigger severity is greater than or equals High* and one operation: steps 1 to 1, to that user, only
   through *AIOps*. Add no recovery and no update operation, and leave *Pause operations ...* ticked.
4. `AlertSourceIps`: the Zabbix server, with high availability each node. Not the frontend or a proxy.

**Grafana** (10 or later)

1. *Alerting → Contact points* (newer versions: a tab of *Notification configuration*): new contact point,
   integration *Webhook*, URL `http://<mcp-host>:5100/webhooks/grafana`, method `POST`.
2. In its optional settings set *Max Alerts* to 100 and tick *Disable resolved message*. Leave title,
   message and custom payload alone. When more than 100 alerts of one group fire, Grafana leaves the
   others out, and the log of the service says how many.
3. *Notification policies*: a new child policy for what is worth a diagnosis, such as
   `severity = critical`, with this contact point. Place it first and enable *Continue matching
   subsequent sibling nodes*, or your other notifications for these alerts stop.
   Policies only see rules that use them. Since Grafana 11 a new rule names its contact point directly
   unless you choose *Use notification policy* (newer versions: *Advanced options*). Change such a rule,
   or add the webhook as a further integration to the contact point it names.
4. `AlertSourceIps`: every Grafana instance.
5. *Test* on the contact point sends an alert named `TestAlert`, which is forwarded like a real one.

Neither has been tried with a real server yet: the media type has not been imported into Zabbix, and
no Grafana has sent to this endpoint.
