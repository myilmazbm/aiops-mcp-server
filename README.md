# AIOps MCP Server (agentless)

An [MCP](https://modelcontextprotocol.io) server that lets an LLM run live, read-only
diagnostics against a server fleet: Windows, and optionally Linux, Zabbix, Grafana and SCOM.
No agent runs on the fleet: every call to a Windows server goes over WinRM to a locked-down
[JEA](https://learn.microsoft.com/powershell/scripting/security/remoting/jea/overview)
endpoint, every call to a Linux server over SSH to a forced command, and that role on the
target — not the server's code — decides what may run.

```
User or alert → LLM → MCP server (this repo) → JEA over WinRM → Windows fleet
                             │               → forced command over SSH → Linux servers
                             │               → SCOM, Zabbix API, Grafana API (read-only accounts)
                             ↘ SQL Server (inventory snapshot) + Qdrant (fleet search)
```

## What it gives the LLM

| Tool | Purpose |
|---|---|
| `resolve_servers` | Find servers in Active Directory by name pattern or OU (domain controllers and disabled accounts excluded) |
| `get_events` | Windows event logs, filtered on the target with `Get-WinEvent -FilterXml` |
| `get_counters` | Performance counters as min/max/avg/last, locale-independent |
| `get_inventory` | Services, software, listening TCP ports, GPOs, hotfixes, certificates, scheduled tasks |
| `search_inventory` | Semantic search across the fleet's inventory snapshots (optional: Qdrant + embeddings). With Linux servers configured it covers them too, and finds a quoted name such as `"openssl 1.1.1"` literally in the stored snapshots |
| `run_readonly` | One allow-listed cmdlet on a server's JEA endpoint |
| `get_scom_*` (7 tools) | Alerts, health, performance history, discovered inventory, alert root cause, monitor state changes and the health of monitoring itself, read from System Center Operations Manager (optional) |
| `get_linux_*` (4 tools) | Linux servers: journal search, CPU/memory/disk and top processes, inventory (services, packages, ports, disks, network, timers) (optional) |
| `get_zabbix_*` (4 tools) | Zabbix 6.0 or later: open problems and their cause, host reachability, item history as min/avg/max/last (optional) |
| `get_grafana_alerts`, `search_grafana_dashboards`, `get_grafana_dashboard`, `get_grafana_panel_data` | Grafana 10 or later: current alerts, dashboards, and the data behind a panel, using only the queries stored in it (optional) |

Linux, Zabbix and Grafana tools are offered to the LLM only when that integration is configured.
The SCOM tools and `search_inventory` are always listed, and say so when they are not configured.

It can also take alerts from SCOM, Zabbix and Grafana and pass each new one, in one common shape, to
the service that starts the LLM (optional, see
[`deploy/README.md`, section 12](deploy/README.md#12-alerts-to-an-orchestrator-optional)).

## Design rules

- **Read-only and agentless.** A Windows server needs one thing, the `AIOpsReader` JEA
  endpoint; a Linux server one unprivileged account with one script (`deploy/linux/`).
- **The security boundary is on the target.** The server never filters command text. On
  Windows every visible cmdlet carries an explicit parameter allow-list in
  `deploy/jea/AIOpsReader.psrc`; on Linux sshd runs `deploy/linux/aiops-reader` whatever is
  asked for, without sudo, and it knows three operations. In Zabbix and Grafana it is the
  role of the read-only account.
- **No secrets in configuration, code or logs.** The service runs as a gMSA and uses
  integrated authentication for WinRM, LDAP and SQL, and can for SSH. Zabbix and Grafana only
  accept API tokens: those are kept in DPAPI-encrypted files, and the configuration names the file.
- **No central log store.** The only persisted data is one inventory snapshot per server.
- **Bounded output.** Every tool caps and truncates what it returns to protect the LLM context.
- **Windows Firewall is never touched.** Required network flows are documented for the
  network team instead.
- **Domain controllers are out of scope** for the fleet endpoint; they are read through SCOM.

## Deploy

Everything needed to stand this up in a new environment is in [`deploy/`](deploy/README.md).
The short version:

```powershell
.\build.ps1                                   # test, publish, and zip a self-contained package
.\deploy\Test-AiOpsPrerequisites.ps1 ...      # read-only preflight on the MCP host
.\deploy\Install-AiOpsMcp.ps1 ...             # install or upgrade the Windows service
```

The JEA endpoint is rolled out to the fleet either by an SCCM configuration baseline
(`deploy/sccm/`) or, for a handful of servers, with `deploy/jea/Install-JeaEndpoint.ps1`.
Linux, Zabbix and Grafana are optional and can be added later.
Start with the quick start in [`deploy/README.md`](deploy/README.md).

## Develop

Requires the .NET 10 SDK on Windows.

```powershell
dotnet build
dotnet test tests/AiOps.Mcp.Tests            # fast, mocked; runs in CI
dotnet run --project src/AiOps.Mcp            # stdio transport, for local debugging
dotnet run --project src/AiOps.Mcp -- --http  # streamable HTTP transport
```

The Linux role has a suite of its own, which also runs in Git Bash:
`bash deploy/linux/tests/run-tests.sh`.

**`NU1901`–`NU1904` during a build** means that a package version has a published
vulnerability. Those advisories appear without any change here, so outside CI they are
warnings and the build continues; CI treats them as errors. `Directory.Build.props` says how
to fix one.

`tests/AiOps.Mcp.LabTests` runs against real servers and is skipped unless its
`AIOPS_*` environment variables are set; it never runs in CI.

`tests/AiOps.Mcp.ApiTests` runs the Zabbix and Grafana tools against the official container
images of several versions, in `.github/workflows/monitoring-apis.yml` only. It creates users,
silences and problems, so it refuses any address but loopback; without its `AIOPS_*` variables
the tests that need a server are skipped.

| Path | Contents |
|---|---|
| `src/AiOps.Mcp` | MCP host, tools, session pool, inventory collection |
| `src/AiOps.Contracts` | Tool input/output contracts |
| `deploy/` | JEA role and session configuration, Linux role, Zabbix media type, SCCM baseline scripts, installer, SQL |
| `tests/` | Unit tests, Zabbix and Grafana API tests, lab integration tests |

## Security notes

The MCP endpoint itself has no authentication by design, so reaching its port is equivalent
to read access on every server it can reach. Restrict it at the network layer and set
`Mcp:AllowedClientIps`. The alert webhooks on the same port have a list of their own,
`Alerts:AllowedSourceIps`. Changing `AIOpsReader.psrc`, `AIOpsReader.pssc` or
`Register-AIOpsReader.ps1` in `deploy/jea` changes the security boundary: review such changes
accordingly, and regenerate the hash in `deploy/sccm/Detect-AIOpsReader.ps1` (a unit test fails
until you do). `deploy/jea/scom/*` and `deploy/linux/aiops-reader` need the same review, but no
baseline distributes them: install them again by hand.

A Grafana Viewer token can run any query on the data sources it sees, and a Zabbix token can
do whatever its role allows. The tools restrict themselves; the tokens do not. Protect the
token files like the logins they stand for.

## License

[MIT](LICENSE)
