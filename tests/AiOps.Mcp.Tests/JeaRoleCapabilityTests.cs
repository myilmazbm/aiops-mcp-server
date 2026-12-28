using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Text.Json;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.GetCounters;
using AiOps.Mcp.Tools.GetEvents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace AiOps.Mcp.Tests;

/// <summary>
/// Regression guard over the JEA role capabilities (deploy/jea/**/*.psrc) — the security
/// boundary of the system. Any change to VisibleCmdlets is an approval-required security
/// decision; these tests pin the approved shape so an unreviewed addition fails CI.
/// </summary>
public class JeaRoleCapabilityTests
{
    private const string FleetRole = @"deploy\jea\AIOpsReader.psrc";
    private const string ScomRole = @"deploy\jea\scom\AIOpsScomReader.psrc";

    private static readonly string[] ForbiddenVerbs =
        ["Set-", "New-", "Remove-", "Add-", "Clear-", "Start-", "Stop-", "Invoke-", "Enter-", "Register-",
         "Unregister-", "Resolve-", "Update-", "Import-", "Export-", "Enable-", "Disable-", "Restart-"];

    // A role capability (.psrc) may contain script blocks in FunctionDefinitions, which the
    // safe Import-PowerShellDataFile loader rejects (as JEA itself loads them specially).
    // Execute the file — a hashtable literal — to get the table with its script blocks intact.
    private static Hashtable LoadPsrc(string relativePath)
    {
        using var ps = PowerShell.Create();
        ps.AddScript(File.ReadAllText(LocateRepoFile(relativePath)));
        var result = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error.Select(e => e.ToString())));
        return (Hashtable)result.Single().BaseObject;
    }

    // A session configuration (.pssc) has no script blocks; the safe loader is fine.
    private static Hashtable ImportPsd1(string path)
    {
        using var ps = PowerShell.Create();
        ps.AddCommand("Import-PowerShellDataFile").AddParameter("Path", path);
        var result = ps.Invoke<Hashtable>();
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error.Select(e => e.ToString())));
        return result.Single();
    }

    private static IEnumerable<object> VisibleCmdlets(Hashtable psrc)
        => ((IEnumerable)psrc["VisibleCmdlets"]!).Cast<object>();

    /// <summary>A cmdlet entry is either a plain name string or a hashtable with a Name key.</summary>
    private static string CmdletName(object entry)
        => entry switch
        {
            string s => s,
            Hashtable h => (string)h["Name"]!,
            _ => throw new InvalidOperationException($"Unexpected VisibleCmdlets entry: {entry}"),
        };

    [Fact]
    public void Fleet_role_visible_cmdlets_are_module_qualified()
    {
        // Unqualified names resolve by name against the whole PSModulePath and can be shadowed
        // by a foreign same-named module; every entry must pin its trusted module.
        foreach (var entry in VisibleCmdlets(LoadPsrc(FleetRole)))
            Assert.Contains('\\', CmdletName(entry));
    }

    [Fact]
    public void Fleet_role_has_no_state_changing_cmdlet()
    {
        foreach (var entry in VisibleCmdlets(LoadPsrc(FleetRole)))
        {
            var leaf = CmdletName(entry).Split('\\')[^1];
            Assert.DoesNotContain(ForbiddenVerbs, verb => leaf.StartsWith(verb, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Scom_role_exposes_only_read_only_wrapper_functions()
    {
        var psrc = LoadPsrc(ScomRole);

        // No raw cmdlets are visible to the caller — only the trusted Get-* wrapper functions.
        Assert.False(psrc.ContainsKey("VisibleCmdlets"), "SCOM role must not expose VisibleCmdlets");

        var visible = ((IEnumerable)psrc["VisibleFunctions"]!).Cast<string>().OrderBy(x => x).ToList();
        Assert.Equal(
            [
                "Get-AIOpsScomAlertDetail", "Get-AIOpsScomAlerts", "Get-AIOpsScomHealth",
                "Get-AIOpsScomInventory", "Get-AIOpsScomMonitoringHealth", "Get-AIOpsScomPerformance",
                "Get-AIOpsScomStateChanges",
            ],
            visible);

        // Every visible function is defined here (no external function is exposed) and reads.
        var defined = ((IEnumerable)psrc["FunctionDefinitions"]!).Cast<Hashtable>()
            .Select(h => (string)h["Name"]!).ToList();
        Assert.All(visible, v => Assert.Contains(v, defined));
        Assert.All(defined, name =>
            Assert.DoesNotContain(ForbiddenVerbs, verb => name.StartsWith(verb, StringComparison.OrdinalIgnoreCase)));
        Assert.All(defined, name => Assert.StartsWith("Get-", name, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(ScomRole)]
    [InlineData(FleetRole)]
    public void Role_function_bodies_contain_no_write_operations(string role)
    {
        // The function bodies are trusted code running in Full Language mode, so their content
        // is itself part of the security boundary: they must only read.
        var psrc = LoadPsrc(role);
        foreach (var fn in ((IEnumerable)psrc["FunctionDefinitions"]!).Cast<Hashtable>())
        {
            var body = fn["ScriptBlock"]!.ToString() ?? "";
            Assert.DoesNotContain(
                ForbiddenVerbs.Where(v => !v.Equals("Import-", StringComparison.OrdinalIgnoreCase)),
                verb => body.Contains(verb, StringComparison.OrdinalIgnoreCase));
            // Import-Module OperationsManager is the one permitted import; nothing else.
            foreach (var line in body.Split('\n').Where(l => l.Contains("Import-", StringComparison.OrdinalIgnoreCase)))
                Assert.Contains("Import-Module OperationsManager", line, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Fleet_role_select_object_is_projection_only_never_calculated_properties()
    {
        // The fleet role restricts Select-Object's parameters (defense in depth). The SCOM
        // role cannot: the OperationsManager module calls Select-Object during import, so a
        // restricted proxy breaks module load — NoLanguage neutralizes the -Property risk there.
        var entry = VisibleCmdlets(LoadPsrc(FleetRole))
            .OfType<Hashtable>()
            .Single(h => ((string)h["Name"]!).EndsWith("Select-Object", StringComparison.OrdinalIgnoreCase));

        var paramNames = ((IEnumerable)entry["Parameters"]!)
            .Cast<Hashtable>()
            .Select(p => (string)p["Name"]!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain("Property", paramNames);
        Assert.Subset(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "InputObject", "ExpandProperty", "First", "Last" },
            paramNames);
    }

    [Fact]
    public void Scom_session_is_locked_down_by_no_language_plus_the_function_allowlist()
    {
        // SessionType is Default, NOT RestrictedRemoteServer: the restricted type installs
        // proxy functions that shadow real cmdlets and break the OperationsManager module.
        // What locks the session down instead is NoLanguage (no scripts, no variables) plus
        // the VisibleFunctions allowlist — verified live: Get-ChildItem, Remove-Item, raw
        // Get-SCOMAlert and even Get-Command are all refused.
        var pssc = ImportPsd1(LocateRepoFile(@"deploy\jea\scom\AIOpsScomReader.pssc"));
        Assert.Equal("NoLanguage", (string)pssc["LanguageMode"]!);
        Assert.Equal("Default", (string)pssc["SessionType"]!);
        Assert.NotNull(pssc["TranscriptDirectory"]);
        Assert.NotNull(pssc["RoleDefinitions"]);
    }

    [Fact]
    public void Get_ciminstance_is_class_restricted_and_excludes_win32_product()
    {
        var entry = VisibleCmdlets(LoadPsrc(FleetRole))
            .OfType<Hashtable>()
            .Single(h => ((string)h["Name"]!).EndsWith("Get-CimInstance", StringComparison.OrdinalIgnoreCase));

        var classNameParam = ((IEnumerable)entry["Parameters"]!)
            .Cast<Hashtable>()
            .Single(p => string.Equals((string)p["Name"]!, "ClassName", StringComparison.OrdinalIgnoreCase));

        var allowedClasses = ((IEnumerable)classNameParam["ValidateSet"]!).Cast<string>().ToList();
        Assert.NotEmpty(allowedClasses);
        // Win32_Product triggers MSI reconfigure; it must never be queryable (CLAUDE.md pitfall).
        Assert.DoesNotContain("Win32_Product", allowedClasses);
    }

    [Fact]
    public void Scom_wrapper_bodies_define_no_function_that_outlives_the_call()
    {
        // The SCOM endpoint's lockdown is NoLanguage plus the VisibleFunctions allow-list,
        // with no RestrictedRemoteServer backstop. JEA stamps command visibility when the
        // session is built, so a function created at runtime in script or global scope is
        // outside that allow-list — and the session pool keeps the runspace alive, so it
        // persists for every later call on that server.
        foreach (var fn in ((IEnumerable)LoadPsrc(ScomRole)["FunctionDefinitions"]!).Cast<Hashtable>())
        {
            var body = fn["ScriptBlock"]!.ToString() ?? "";
            Assert.DoesNotContain("function script:", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("function global:", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Monitoring_health_asks_for_the_role_instead_of_probing_administrative_calls()
    {
        // The service account is a Read-Only Operator. Each administrative SDK call it makes is
        // refused AND logged by SCOM as an error event (26319) on the management server, so
        // "try it and catch the refusal" turned every invocation into six error events in the
        // very log the tool exists to help read. The role must be asked for up front.
        var body = ((IEnumerable)LoadPsrc(ScomRole)["FunctionDefinitions"]!).Cast<Hashtable>()
            .Single(f => (string)f["Name"]! == "Get-AIOpsScomMonitoringHealth")["ScriptBlock"]!
            .ToString() ?? "";

        Assert.Contains("IsUserAdministrator()", body, StringComparison.Ordinal);
        Assert.Contains("if (-not $isAdmin)", body, StringComparison.Ordinal);

        // No administrative read may run outside the guarded helper.
        string[] adminCmdlets =
        [
            "Get-SCOMManagementServer", "Get-SCOMAgent", "Get-SCOMHeartbeatSetting",
            "Get-SCOMDatabaseGroomingSetting", "Get-SCOMPendingManagement", "Get-SCOMNotificationSubscription",
        ];
        foreach (var line in body.Split('\n').Where(l => !l.TrimStart().StartsWith('#')))
        {
            foreach (var cmdlet in adminCmdlets.Where(c => line.Contains(c, StringComparison.Ordinal)))
                Assert.True(line.Contains("& $tryAdmin", StringComparison.Ordinal), $"{cmdlet} is called outside the role guard: {line.Trim()}");
        }
    }

    [Fact]
    public void Grey_agent_detection_means_not_reporting_not_merely_unhealthy()
    {
        // A grey agent is one SCOM has stopped hearing from: its watcher is Uninitialized or
        // unavailable, or the agent itself is unavailable. Selecting "anything other than Success" also swept up
        // agents that report perfectly well but have a monitor in Warning, and the contract
        // tells the LLM those hosts are unmonitored — which makes it discard every other SCOM
        // answer about a healthy server.
        var body = ((IEnumerable)LoadPsrc(ScomRole)["FunctionDefinitions"]!).Cast<Hashtable>()
            .Single(f => (string)f["Name"]! == "Get-AIOpsScomMonitoringHealth")["ScriptBlock"]!
            .ToString() ?? "";

        var greyLine = body.Split('\n').Single(l => l.Contains("$grey =", StringComparison.Ordinal));
        Assert.Contains("Uninitialized", greyLine, StringComparison.Ordinal);
        Assert.Contains("IsAvailable", greyLine, StringComparison.Ordinal);
        Assert.DoesNotContain("-ne 'Success'", greyLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Fleet_session_configuration_keeps_its_approved_lockdown()
    {
        // The file that ships to every fleet server had no test at all: flipping SessionType to
        // Default, LanguageMode to FullLanguage, or dropping the transcript directory or the
        // virtual account would all have shipped green. Unlike the SCOM role, this one CAN use
        // RestrictedRemoteServer, and CLAUDE.md requires that it does.
        var pssc = ImportPsd1(LocateRepoFile(@"deploy\jea\AIOpsReader.pssc"));

        Assert.Equal("RestrictedRemoteServer", (string)pssc["SessionType"]!);
        Assert.Equal("NoLanguage", (string)pssc["LanguageMode"]!);
        Assert.NotNull(pssc["TranscriptDirectory"]);
        Assert.NotNull(pssc["RoleDefinitions"]);
        Assert.True((bool)pssc["RunAsVirtualAccount"]!);
    }

    [Fact]
    public void Fleet_role_exposes_cmdlets_one_approved_function_and_nothing_else()
    {
        // VisibleCmdlets was the only key any test looked at. A FunctionDefinitions block or a
        // VisibleExternalCommands entry pointing at cmd.exe would grant arbitrary execution on
        // every server while all the existing assertions still passed.
        var psrc = LoadPsrc(FleetRole);

        foreach (var key in new[] { "VisibleExternalCommands", "VisibleAliases", "ScriptsToProcess" })
            Assert.False(psrc.ContainsKey(key), $"Fleet role must not define {key}");

        // The function's name with '?' for the backslash: with the backslash JEA shows the cmdlet itself.
        Assert.Equal(["Microsoft.PowerShell.Diagnostics?Get-WinEvent"], ((IEnumerable)psrc["VisibleFunctions"]!).Cast<string>());
        var function = Assert.Single(((IEnumerable)psrc["FunctionDefinitions"]!).Cast<Hashtable>());
        Assert.Equal(FleetCommands.GetWinEvent, function["Name"]);

        var providers = ((IEnumerable)psrc["VisibleProviders"]!).Cast<string>().OrderBy(x => x).ToList();
        Assert.Equal(["Certificate", "Registry"], providers);
    }

    [Fact]
    public void Every_fleet_cmdlet_carries_a_parameter_allow_list()
    {
        // A bare string entry permits EVERY parameter of the cmdlet. That is how the role came
        // to allow arbitrary registry reads (-Path), raw Security log dumps (-LogName) and
        // execution against another host (-ComputerName / -CimSession).
        foreach (var entry in VisibleCmdlets(LoadPsrc(FleetRole)))
        {
            var table = Assert.IsType<Hashtable>(entry);
            Assert.True(
                table.ContainsKey("Parameters"),
                $"{table["Name"]} has no parameter allow-list, so every one of its parameters is permitted.");
        }
    }

    [Fact]
    public void No_fleet_cmdlet_can_be_redirected_to_another_host()
    {
        // Domain controllers are out of scope and the target host is the session, never an
        // argument; a second hop would also evade the per-server logging the MCP layer does.
        string[] redirecting = ["ComputerName", "CimSession", "Session", "AsJob"];

        foreach (var entry in VisibleCmdlets(LoadPsrc(FleetRole)).OfType<Hashtable>())
        {
            var names = ((IEnumerable)entry["Parameters"]!).Cast<Hashtable>().Select(p => (string)p["Name"]!);
            Assert.DoesNotContain(names, n => redirecting.Contains(n, StringComparer.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Registry_and_file_paths_are_pattern_restricted()
    {
        // The virtual account is a local administrator, so an unrestricted -Path reads the
        // Winlogon autologon password, service ImagePath values and SNMP community strings.
        foreach (var entry in VisibleCmdlets(LoadPsrc(FleetRole)).OfType<Hashtable>())
        {
            var path = ((IEnumerable)entry["Parameters"]!).Cast<Hashtable>()
                .FirstOrDefault(p => string.Equals((string)p["Name"]!, "Path", StringComparison.OrdinalIgnoreCase));
            if (path is null)
                continue;

            var pattern = Assert.IsType<string>(path["ValidatePattern"]);
            Assert.StartsWith("^", pattern, StringComparison.Ordinal);
            Assert.EndsWith("$", pattern, StringComparison.Ordinal);
            Assert.DoesNotContain("Winlogon", pattern, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CurrentControlSet", pattern, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_shipped_role_accepts_what_the_server_sends_and_nothing_that_leads_out_of_it()
    {
        // Only Windows PowerShell shows what a pattern keeps out: its providers resolve '..' and read
        // '/' as '\', a counter path can name a host and an event query a log file on another one. The
        // session is built from the shipped files in a child process, without the virtual account and the
        // transcript; nothing is registered.
        const string uninstall = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        const string history = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Group Policy\History";
        string[] escapingPaths =
        [
            @"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
            uninstall + @"\../../../Windows NT/CurrentVersion/Winlogon",
            uninstall + @"\../../../../../../SYSTEM/CurrentControlSet/Services/WinRM",
            uninstall + @"\..",
            uninstall + "\\..\n",
            uninstall + @"\*/../../Run",
            @"HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\..",
            history + @"\..\..",
            history + @"\..\*",
            history + @"\*\..",
            @"Cert:\LocalMachine\My\..",
            @"Cert:\LocalMachine\My\../Root",
        ];
        string[] otherHosts = [@"\\127.0.0.1\Memory\Available MBytes", @"\\localhost\Memory\Available MBytes"];
        const string otherLog = @"file://\\127.0.0.1\none$\none.evtx";
        string[] logFiles =
        [
            $"<QueryList><Query Path='{otherLog}'><Select>*</Select></Query></QueryList>",
            $"<QueryList><Query Path='System'><Select Path='{otherLog}'>*</Select></Query></QueryList>",
            $"<QueryList><Query Path='System'><Select>*</Select><Suppress Path='{otherLog}'>*</Suppress></Query></QueryList>",
            $"<QueryList><Query Path='System'><Select>*</Select></Query><Query Path='{otherLog}'><Select>*</Select></Query></QueryList>",
            $"<QueryList><Query Path='{otherLog.Replace(":", "&#58;").Replace(@"\", "&#x5C;")}'><Select>*</Select></Query></QueryList>",
            $"<QueryList><Query Path='{otherLog.Replace('\\', '/')}'><Select>*</Select></Query></QueryList>",
            $"<!DOCTYPE QueryList [<!ENTITY log \"{otherLog}\">]><QueryList><Query Path='&log;'><Select>*</Select></Query></QueryList>",
            @"<QueryList><Query Path='file://C:\none.evtx'><Select>*</Select></Query></QueryList>",
            // PowerShell shows XML nodes as properties, so these stand in the way of the element's own Attributes.
            $"<QueryList><Query Attributes='x' Path='{otherLog}'><Select>*</Select></Query></QueryList>",
            $"<QueryList><Query xmlns:Attributes='x' Path='{otherLog}'><Select>*</Select></Query></QueryList>",
            $"<QueryList><Query Path='{otherLog}'><Attributes/><Select>*</Select></Query></QueryList>",
            $"<QueryList><Query Path='System'><Select Path='{otherLog}'>*<?Attributes x?></Select></Query></QueryList>",
            $"<QueryList><Query xmlns:Path='{otherLog}'><Select>*</Select></Query></QueryList>",
        ];
        const string systemLog = "<QueryList><Query Path='System'><Select>*</Select></Query></QueryList>";

        var sent = await CommandsTheServerSendsAsync();
        var escaping = new[] { FleetCommands.GetItem, FleetCommands.GetItemProperty, FleetCommands.GetChildItem }
            .SelectMany(cmdlet => escapingPaths.Select(path => RemoteCommand.Create(cmdlet, ("Path", path))))
            // One bad element among good ones has to be enough.
            .Concat(otherHosts.Select(path => RemoteCommand.Create(FleetCommands.GetCounter,
                ("Counter", new[] { @"\Memory\Available MBytes", path }))))
            .Concat(logFiles.Select(query => RemoteCommand.Create(FleetCommands.GetWinEvent, ("FilterXml", query))))
            // Neither the cmdlet behind the function nor a read of every log, which it does without a filter.
            .Append(RemoteCommand.Create("Get-WinEvent", ("FilterXml", systemLog), ("MaxEvents", 1)))
            .Append(RemoteCommand.Create(FleetCommands.GetWinEvent, ("LogName", "System"), ("MaxEvents", 1)))
            .Append(RemoteCommand.Create(FleetCommands.GetWinEvent, ("MaxEvents", 1)))
            .ToList();
        var oneEvent = RemoteCommand.Create(FleetCommands.GetWinEvent, ("FilterXml", systemLog), ("MaxEvents", 1));

        var objects = await RunInTheFleetRoleAsync([.. sent, .. escaping, oneEvent]);

        Assert.True(sent.All(c => objects[c] is not null), "The role refuses what the server sends:\n" + Describe(sent.Where(c => objects[c] is null)));
        Assert.True(escaping.All(c => objects[c] is null), "The role accepts:\n" + Describe(escaping.Where(c => objects[c] is not null)));
        // The body of the function is ours, so it has to be shown that it reads the log.
        Assert.Equal(1, objects[oneEvent]);

        static string Describe(IEnumerable<RemoteCommand> commands) => string.Join("\n", commands.Select(c => JsonSerializer.Serialize(c)));
    }

    /// <summary>What the typed tools and the inventory sweep send, taken from the code itself.</summary>
    private static async Task<List<RemoteCommand>> CommandsTheServerSendsAsync()
    {
        var sent = new List<RemoteCommand>();
        // One listening port: the process list is only asked for when there is one.
        var answer = new ServerCallResult
        {
            Server = "srv1",
            Status = ServerCallStatus.Ok,
            Output = [PSObject.AsPSObject(new { LocalAddress = "0.0.0.0", LocalPort = 443, OwningProcess = 4 })],
        };
        var executor = Substitute.For<IRemoteExecutor>();
        executor.InvokeAsync(default!, default!, default)
            .ReturnsForAnyArgs(call => { sent.Add(call.Arg<RemoteCommand>()); return answer; });
        executor.InvokeManyAsync(default!, default!, default)
            .ReturnsForAnyArgs(call => { sent.Add(call.Arg<RemoteCommand>()); return new[] { answer }; });

        await new InventoryCollector(executor).CollectAsync("srv1", InventoryCollector.AllSections, CancellationToken.None);
        await GetCountersTool.GetCounters(
            executor, new CounterNameTableCache(), Options.Create(new RemotingOptions()), NullLoggerFactory.Instance,
            ["srv1"], [@"\Processor(*)\% Processor Time", @"\Memory\Available MBytes"], samples: 1);
        await GetEventsTool.GetEvents(
            executor, NullLoggerFactory.Instance, ["srv1"], "System", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, max_events: 1);

        // Not vacuous: every command with a restricted path or counter has been sent.
        Assert.All(
            new[] { FleetCommands.GetItemProperty, FleetCommands.GetChildItem, FleetCommands.GetCounter, FleetCommands.GetWinEvent },
            name => Assert.Contains(sent, c => c.CommandName == name));
        return sent;
    }

    /// <summary>
    /// How many objects each command returned. Null when it never ran, because the session does not have
    /// it or its parameters may not have these values.
    /// </summary>
    private static async Task<Dictionary<RemoteCommand, int?>> RunInTheFleetRoleAsync(List<RemoteCommand> commands)
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("aiops-role-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "commands.json"), JsonSerializer.Serialize(commands));
            var (exitCode, output, errors) = await WindowsPowerShellProcess.RunAsync(
                $$"""
                $ErrorActionPreference = 'Stop'
                $folder = '{{folder}}'
                $null = New-Item -ItemType Directory "$folder\AIOpsJea\RoleCapabilities"
                Copy-Item '{{LocateRepoFile(FleetRole)}}' "$folder\AIOpsJea\RoleCapabilities"
                New-ModuleManifest "$folder\AIOpsJea\AIOpsJea.psd1"
                $env:PSModulePath = "$folder;$env:PSModulePath"
                Get-Content '{{LocateRepoFile(@"deploy\jea\AIOpsReader.pssc")}}' -Encoding UTF8 |
                    Where-Object { $_ -notmatch '^ *(RunAsVirtualAccount|TranscriptDirectory) ' } | Set-Content "$folder\session.pssc" -Encoding UTF8
                $commands = Get-Content "$folder\commands.json" -Raw -Encoding UTF8 | ConvertFrom-Json

                $session = [runspacefactory]::CreateRunspace([initialsessionstate]::CreateFromSessionConfigurationFile("$folder\session.pssc", [Func[string, bool]]{ $true }))
                $session.Open()
                for ($i = 0; $i -lt $commands.Count; $i++) {
                    $shell = [powershell]::Create()
                    $shell.Runspace = $session
                    for ($part = $commands[$i]; $part; $part = $part.Pipe) {
                        $null = $shell.AddCommand($part.CommandName)
                        foreach ($parameter in $part.Parameters.PSObject.Properties) { $null = $shell.AddParameter($parameter.Name, $parameter.Value) }
                    }
                    try { @($shell.Invoke() -ne $null).Count } catch {
                        # Any other error is one of the command itself, which did run.
                        $reason = $_.Exception.InnerException
                        if ($reason -is [System.Management.Automation.ParameterBindingException] -or $reason -is [System.Management.Automation.CommandNotFoundException]) { 'refused' } else { 0 }
                    }
                    $shell.Dispose()
                }
                """);

            Assert.True(exitCode == 0 && errors.Length == 0, output + errors);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(commands.Count, lines.Length);
            return commands.Zip(lines).ToDictionary(
                pair => pair.First,
                pair => pair.Second == "refused" ? (int?)null : int.Parse(pair.Second, CultureInfo.InvariantCulture));
        }
        finally
        {
            System.IO.Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Get_winevent_takes_a_server_side_filter_and_not_a_log_name()
    {
        // -LogName Security would bulk-read the security log, bypassing both the FilterXml
        // discipline (filter runs on the target) and the MCP layer's message truncation.
        var function = ((IEnumerable)LoadPsrc(FleetRole)["FunctionDefinitions"]!).Cast<Hashtable>()
            .Single(f => (string)f["Name"]! == FleetCommands.GetWinEvent);

        var parameters = ((ScriptBlockAst)((ScriptBlock)function["ScriptBlock"]!).Ast).ParamBlock.Parameters;
        Assert.Equal(["FilterXml", "MaxEvents"], parameters.Select(p => p.Name.VariablePath.UserPath));
    }

    private static string LocateRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate {relativePath} walking up from {AppContext.BaseDirectory}");
    }
}
