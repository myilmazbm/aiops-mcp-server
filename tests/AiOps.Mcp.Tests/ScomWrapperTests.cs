using AiOps.Mcp.Tools.Scom;

namespace AiOps.Mcp.Tests;

/// <summary>
/// The wrapper functions in deploy/jea/scom/AIOpsScomReader.psrc against fake SDK cmdlets.
/// ScomToolsTests covers what the MCP host makes of their output.
/// </summary>
public class ScomWrapperTests
{
    [Fact]
    public async Task Alerts_of_a_server_include_those_of_its_disks_and_databases()
    {
        // The parameter sets are those of the real cmdlet: -Criteria excludes the other filters.
        var calls = await ScomWrapperScript.RunAsync(
            """
            function Get-SCOMAlert {
                [CmdletBinding(DefaultParameterSetName = 'Empty')]
                param(
                    [Parameter(ParameterSetName = 'FromCriteria')] [string] $Criteria,
                    [Parameter(ParameterSetName = 'FromAlertDefault')] [int[]] $ResolutionState,
                    [Parameter(ParameterSetName = 'FromAlertDefault')] [string[]] $Severity
                )
                Format-Fake @{ Id = [guid]::Empty; Name = $(if ($Criteria) { $Criteria } else { "state=$ResolutionState severity=$Severity" }) }
            }
            @{
                everyFilter = Read-Wrapper { Get-AIOpsScomAlerts -ObjectName "O'Brien" -ResolutionState 0 -Severity Error }
                wildcard    = Read-Wrapper { Get-AIOpsScomAlerts -ObjectName 'SRV0?.contoso*' }
                noObject    = Read-Wrapper { Get-AIOpsScomAlerts -ResolutionState 0 -Severity Error }
            }
            """);

        Assert.All(calls.Values, call => Assert.Empty(call.Errors));
        Assert.Equal(
            ["(MonitoringObjectDisplayName LIKE '%O''Brien%' OR MonitoringObjectPath LIKE '%O''Brien%') AND Severity = 2 AND ResolutionState = 0"],
            calls["everyFilter"].Values("Name"));
        Assert.Equal(
            ["(MonitoringObjectDisplayName LIKE '%SRV0_.contoso%%' OR MonitoringObjectPath LIKE '%SRV0_.contoso%%')"],
            calls["wildcard"].Values("Name"));
        Assert.Equal(["state=0 severity=Error"], calls["noObject"].Values("Name"));
    }

    [Fact]
    public async Task Performance_covers_nested_objects_and_skips_a_counter_that_cannot_be_read()
    {
        var calls = await ScomWrapperScript.RunAsync(
            """
            function Format-Object($name, $path, $counters) {
                Format-Fake @{ DisplayName = $name; Path = $path; Counters = $counters } @{ GetMonitoringPerformanceData = { $this.Counters } }
            }
            function Format-Counter($name, $value) {
                Format-Fake @{ ObjectName = 'Fake'; CounterName = $name; InstanceName = ''; Value = $value } @{
                    GetValues = {
                        if ($null -eq $this.Value) { throw 'database timeout' }
                        Format-Fake @{ SampleValue = $this.Value; TimeSampled = [datetime]'2026-09-17' }
                    }
                }
            }
            function Get-SCOMMonitoringObject {
                Format-Object 'SQL01.contoso.local' $null @(Format-Counter 'Processor Time' 97)
                Format-Object 'C:' 'SQL01.contoso.local' @((Format-Counter 'Free Space' $null), (Format-Counter 'Disk Queue' 1))
                Format-Object 'SalesDb' 'SQL01.contoso.local;MSSQLSERVER' @(Format-Counter 'DB Free Space' 12)
                Format-Object 'SQL011.contoso.local' $null @(Format-Counter 'Processor Time' 5)
            }
            @{
                server   = Read-Wrapper { Get-AIOpsScomPerformance -ObjectName 'SQL01.contoso.local' }
                database = Read-Wrapper { Get-AIOpsScomPerformance -ObjectName 'SalesDb' }
            }
            """);

        var server = calls["server"];
        Assert.Equal([@"Fake\Processor Time", @"Fake\Disk Queue", @"Fake\DB Free Space"], server.Values("Counter"));
        Assert.Equal(["97", "1", "12"], server.Values("Last"));
        Assert.All(server.Values("Server"), name => Assert.Equal("SQL01.contoso.local", name));
        var error = Assert.Single(server.Errors);
        Assert.Contains(@"Fake\Free Space on C:", error);
        Assert.Contains("database timeout", error);

        Assert.Equal(["SQL01.contoso.local"], calls["database"].Values("Server"));
        Assert.Empty(calls["database"].Errors);
    }

    [Fact]
    public async Task State_changes_cover_nested_objects_and_report_what_was_left_out()
    {
        var calls = await ScomWrapperScript.RunAsync(
            """
            Add-Type -TypeDefinition 'namespace Microsoft.EnterpriseManagement.Configuration { public class ManagementPackMonitor { public System.Guid Id; } }'
            function Format-Object($name, $path, $state) {
                Format-Fake @{ DisplayName = $name; Path = $path; MonitoringClassIds = @([guid]::Empty); State = $state } @{
                    GetMonitoringStates = {
                        if (-not $this.State) { throw 'database timeout' }
                        Format-Fake $this.State @{ GetStateChangeEvents = {
                            Format-Fake @{ TimeGenerated = [datetime]::UtcNow; OldHealthState = 'Success'; NewHealthState = 'Error' }
                        } }
                    }
                }
            }
            function Get-SCOMManagementGroup { Format-Fake @{ EntityTypes = Format-Fake @{} @{ GetClass = { 'class' } } } }
            function Get-SCOMMonitor { New-Object Microsoft.EnterpriseManagement.Configuration.ManagementPackMonitor }
            function Get-SCOMMonitoringObject {
                Format-Object 'SQL01.contoso.local' $null @{ MonitorDisplayName = 'Heartbeat'; MonitorName = 'Vendor.Heartbeat' }
                Format-Object 'C:' 'SQL01.contoso.local' $null
                Format-Object 'D:' 'SQL01.contoso.local' $null
                Format-Object 'SalesDb' 'SQL01.contoso.local;MSSQLSERVER' @{ MonitorName = 'Vendor.DbStatus' }
                Format-Object 'OtherDb' 'SQL01.contoso.local;MSSQLSERVER' @{ MonitorId = [guid]::Empty }
            }
            @{
                server   = Read-Wrapper { Get-AIOpsScomStateChanges -ObjectName 'SQL01.contoso.local' }
                database = Read-Wrapper { Get-AIOpsScomStateChanges -ObjectName 'SalesDb' }
            }
            """);

        var server = calls["server"];
        // A monitor without a display name still has a row.
        Assert.Equal(
            ["00000000-0000-0000-0000-000000000000", "Heartbeat", "Vendor.DbStatus"],
            server.Values("Monitor").Order(StringComparer.Ordinal));
        Assert.All(server.Values("Server"), name => Assert.Equal("SQL01.contoso.local", name));
        var error = Assert.Single(server.Errors);
        Assert.StartsWith("2 ", error);
        Assert.Contains("database timeout", error);

        Assert.Equal(["SQL01.contoso.local"], calls["database"].Values("Server"));
        Assert.Empty(calls["database"].Errors);
    }

    [Fact]
    public async Task Alert_detail_tells_overrides_apart_and_a_missing_alert_from_a_failed_read()
    {
        var calls = await ScomWrapperScript.RunAsync(
            """
            class ObjectNotFoundException : System.Exception { }
            function Format-Override($value, $instance, $pack) {
                Format-Fake @{
                    Parameter = 'Threshold'; Value = $value; Enforced = $false; ContextInstance = $instance; Pack = $pack
                    Context = Format-Fake @{ Identifier = Format-Fake @{ Path = 'Fake.LogicalDisk' } }
                } @{ GetManagementPack = { if (-not $this.Pack) { throw 'pack deleted' }; Format-Fake @{ DisplayName = $this.Pack } } }
            }
            function Get-SCOMOverride {
                Format-Override 10 $null 'Pack A'
                Format-Override 20 ([guid]'11111111-1111-1111-1111-111111111111') 'Pack B'
                Format-Override 30 ([guid]'22222222-2222-2222-2222-222222222222') 'Pack C'
                Format-Override 40 $null $null
            }
            function Get-SCOMClassInstance($Id) { if ("$Id" -like '1*') { Format-Fake @{ DisplayName = 'C: on SRV02' } } }
            function Get-SCOMRule { Format-Fake @{ Name = 'Vendor.Rule' } @{ GetManagementPack = { }; GetKnowledgeArticle = { } } }
            function Get-SCOMAlert {
                [CmdletBinding()] param([guid] $Id)
                switch -Wildcard ("$Id") {
                    '1*' { Format-Fake @{ Id = $Id; Name = 'Disk is full'; MonitoringRuleId = $Id } @{ GetMonitoringAlertHistory = { } } }
                    '2*' { Write-Error -Exception ([ObjectNotFoundException]::new()) }
                    '3*' { Write-Error 'The client has been disconnected from the server.' }
                    '4*' { $PSCmdlet.ThrowTerminatingError((New-TerminatingError 'The client has been disconnected from the server.')) }
                }
            }
            @{
                found  = Read-Wrapper { Get-AIOpsScomAlertDetail -AlertId '11111111-1111-1111-1111-111111111111' }
                gone   = Read-Wrapper { Get-AIOpsScomAlertDetail -AlertId '22222222-2222-2222-2222-222222222222' }
                failed = Read-Wrapper { Get-AIOpsScomAlertDetail -AlertId '33333333-3333-3333-3333-333333333333' }
                ended  = Read-Wrapper { Get-AIOpsScomAlertDetail -AlertId '44444444-4444-4444-4444-444444444444' }
            }
            """);

        var overrides = Assert.Single(calls["found"].Rows).GetProperty("Overrides");
        Assert.Equal(
            [
                "Threshold|10|Fake.LogicalDisk|Pack A|False",
                "Threshold|20|Fake.LogicalDisk (only: C: on SRV02)|Pack B|False",
                "Threshold|30|Fake.LogicalDisk (only: 22222222-2222-2222-2222-222222222222)|Pack C|False",
                // Not "Pack C", the pack of the override before it.
                "Threshold|40|Fake.LogicalDisk||False",
            ],
            overrides.EnumerateArray().Select(o => o.GetString()));

        Assert.Empty(calls["gone"].Rows);
        Assert.Empty(calls["gone"].Errors);
        foreach (var failed in new[] { "failed", "ended" })
        {
            Assert.Empty(calls[failed].Rows);
            Assert.Equal(["The client has been disconnected from the server."], calls[failed].Errors);
        }
    }

    [Fact]
    public async Task Inventory_reports_a_failed_read_but_not_a_class_without_instances()
    {
        var calls = await ScomWrapperScript.RunAsync(
            """
            class ObjectNotFoundException : System.Exception { }
            function Get-SCOMClass($Name) { if ($Name -notlike '*DomainControllerRole') { Format-Fake @{ Name = $Name } } }
            function Get-SCOMClassInstance {
                [CmdletBinding()] param($Class)
                switch -Wildcard ($Class.Name) {
                    '*.Computer'        { Format-Fake @{ DisplayName = 'SRV01.contoso.local' } @{ GetMonitoringProperties = { } } }
                    '*.OperatingSystem' { Write-Error -Exception ([ObjectNotFoundException]::new()) }
                    '*.LogicalDisk'     { if ($diskFails) { Write-Error 'The client has been disconnected from the server.' } }
                    '*.NetworkAdapter'  { if ($nicFails) { $PSCmdlet.ThrowTerminatingError((New-TerminatingError 'The client has been disconnected from the server.')) } }
                }
            }
            $diskFails = $false; $complete = Read-Wrapper { Get-AIOpsScomInventory -ComputerName '*' }
            $diskFails = $true;  $failed = Read-Wrapper { Get-AIOpsScomInventory -ComputerName '*' }
            $diskFails = $false; $nicFails = $true; $ended = Read-Wrapper { Get-AIOpsScomInventory -ComputerName '*' }
            @{ complete = $complete; failed = $failed; ended = $ended }
            """);

        Assert.Equal(["SRV01.contoso.local"], calls["complete"].Values("Computer"));
        Assert.Empty(calls["complete"].Errors);

        Assert.Equal(["SRV01.contoso.local"], calls["failed"].Values("Computer"));
        var error = Assert.Single(calls["failed"].Errors);
        Assert.Contains("LogicalDisk", error);
        Assert.Contains("disconnected", error);
        Assert.Equal(["SRV01.contoso.local"], calls["ended"].Values("Computer"));
        Assert.Equal(["The client has been disconnected from the server."], calls["ended"].Errors);
    }

    [Fact]
    public async Task Monitoring_health_counts_silent_agents_and_never_reports_a_failed_read_as_zero()
    {
        // srv02 is silent as the console shows it: its watcher runs on a management server, turns
        // red and stays available. srv03 has an unavailable watcher. srv04 reports a problem.
        var calls = await ScomWrapperScript.RunAsync(
            """
            class ObjectNotFoundException : System.Exception { }
            function Get-SCOMManagementGroup { Format-Fake @{ Name = 'MG'; IsConnected = $true } @{ IsUserAdministrator = { $false } } }
            function Get-SCOMClass { [CmdletBinding()] param($Name) Format-Fake @{ Name = $Name } }
            function Format-Instance($name, $health, $available, $maintenance) {
                Format-Fake @{ DisplayName = $name; HealthState = $health; IsAvailable = $available; InMaintenanceMode = $maintenance }
            }
            function Get-SCOMMaintenanceMode { }
            function Get-SCOMClassInstance {
                [CmdletBinding()] param($Class)
                if ($Class.Name -eq $failing -and $failing -like '*Agent') { $PSCmdlet.ThrowTerminatingError((New-TerminatingError 'The client has been disconnected from the server.')) }
                if ($Class.Name -eq $failing) { Write-Error 'The client has been disconnected from the server.'; return }
                if ($failing -eq 'Microsoft.SystemCenter.nothing') { Write-Error -Exception ([ObjectNotFoundException]::new()); return }
                switch ($Class.Name) {
                    'Microsoft.SystemCenter.ManagementServer' { Format-Instance 'scom01' 'Success' $true }
                    'Microsoft.SystemCenter.Agent' {
                        Format-Instance 'srv01' 'Success' $true
                        Format-Instance 'srv02' 'Error' $false
                        Format-Instance 'srv03' 'Success' $false
                        Format-Instance 'srv04' 'Warning' $true
                    }
                    'Microsoft.SystemCenter.HealthServiceWatcher' {
                        Format-Instance 'srv01' 'Success' $true
                        Format-Instance 'srv02' 'Error' $true
                        Format-Instance 'srv03' 'Uninitialized' $false
                        Format-Instance 'srv04' 'Warning' $true
                    }
                    'Microsoft.Windows.Computer' {
                        Format-Instance 'srv01' 'Success' $true $true
                        Format-Instance 'srv05' 'Success' $true $false
                    }
                }
            }
            $results = @{}
            foreach ($failing in 'none', 'nothing', 'ManagementServer', 'Agent', 'HealthServiceWatcher', 'Computer') {
                $class = $(if ($failing -eq 'Computer') { 'Microsoft.Windows.Computer' } else { "Microsoft.SystemCenter.$failing" })
                $results[$failing] = & { $failing = $class; Read-Wrapper { Get-AIOpsScomMonitoringHealth } }
            }
            $results
            """);

        // The account is no SCOM administrator, so these are missing in every call.
        string[] refused =
        [
            "management server details", "agent details", "heartbeat settings", "retention settings",
            "pending agents", "notification subscriptions",
        ];
        Assert.All(calls.Values, call => Assert.Empty(call.Errors));

        var complete = Assert.Single(calls["none"].Rows);
        Assert.Equal(refused, Strings("none", "Unavailable"));
        Assert.Equal(4, complete.GetProperty("AgentCount").GetInt32());
        Assert.Equal(2, complete.GetProperty("GreyAgentCount").GetInt32());
        Assert.Equal(["srv03|Uninitialized|False|", "srv02|Error|False|"], Strings("none", "GreyAgents"));
        Assert.Equal(["srv05"], Strings("none", "ComputersWithoutAgent"));
        Assert.Equal(["srv01||||"], Strings("none", "InMaintenanceMode"));

        // A class without instances is an answer, whichever way the cmdlet gives it.
        Assert.Equal(refused, Strings("nothing", "Unavailable"));
        Assert.Equal(0, calls["nothing"].Rows[0].GetProperty("AgentCount").GetInt32());

        AssertUnknown("ManagementServer", "management server list");
        AssertUnknown("Agent", "agent list", "grey agents", "computers without agent");
        AssertUnknown("HealthServiceWatcher", "grey agents");
        AssertUnknown("Computer", "maintenance mode", "computers without agent");
        // What the other class says about srv02 and srv03 stays in the list, without a total.
        Assert.Equal(["srv02|Error|False|", "srv03|Success|False|"], Strings("HealthServiceWatcher", "GreyAgents"));

        string[] Strings(string call, string property)
            => [.. calls[call].Rows[0].GetProperty(property).EnumerateArray().Select(v => v.GetString()!)];

        void AssertUnknown(string failing, params string[] parts)
        {
            Assert.Equal(parts, Strings(failing, "Unavailable").Except(refused));
            Assert.All(parts, part => Assert.Contains(part, ScomTools.FailedReads));
            Assert.Contains("disconnected", calls[failing].Rows[0].GetProperty("ReadError").GetString());

            var known = complete.GetProperty("AgentCount").ToString();
            Assert.Equal(parts.Contains("agent list") ? "" : known, calls[failing].Values("AgentCount")[0]);
            known = complete.GetProperty("GreyAgentCount").ToString();
            Assert.Equal(parts.Contains("grey agents") ? "" : known, calls[failing].Values("GreyAgentCount")[0]);
            Assert.Equal(parts.Contains("computers without agent") ? [] : ["srv05"], Strings(failing, "ComputersWithoutAgent"));
        }
    }
}
