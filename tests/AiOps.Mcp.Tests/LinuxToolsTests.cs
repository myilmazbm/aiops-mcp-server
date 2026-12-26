using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using NSubstitute;

namespace AiOps.Mcp.Tests;

public class LinuxToolsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1700000000);
    private readonly ILinuxExecutor _executor = Substitute.For<ILinuxExecutor>();
    private readonly List<(string Server, string Request)> _calls = [];

    private readonly IOptions<LinuxOptions> _options = Options.Create(new LinuxOptions
    {
        Servers = ["LNX01.contoso.local", "db02.contoso.local", "db01.contoso.local"],
        KnownHostsFile = @"C:\known_hosts",
    });

    private void Answers(Func<string, LinuxCallResult> answer)
        => _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<LinuxRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            lock (_calls)
                _calls.Add((call.Arg<string>(), call.Arg<LinuxRequest>().Encode()));
            return answer(call.Arg<string>());
        });

    private static LinuxCallResult Ok(string server, params string[] lines) => new()
    {
        Server = server,
        Status = ServerCallStatus.Ok,
        Answer = LinuxAnswer.Parse(string.Join('\n', ["aiops-reader 1", .. lines, ".", ""])),
    };

    private static string Entry(int second, string message = "x")
        => $$""" {"__REALTIME_TIMESTAMP":"{{1700000000 + second}}000000","MESSAGE":"{{message}}"}""";

    [Theory]
    [InlineData(null, "db01.contoso.local,db02.contoso.local,LNX01.contoso.local")]
    [InlineData("lnx", "LNX01.contoso.local")]
    [InlineData("DB*", "db01.contoso.local,db02.contoso.local")]
    [InlineData("db0?.contoso.local", "db01.contoso.local,db02.contoso.local")]
    [InlineData("01*", "")]
    [InlineData("none", "")]
    public void Servers_come_from_the_configuration(string? filter, string expected)
    {
        var result = LinuxTools.GetLinuxServers(_options, NullLoggerFactory.Instance, filter);

        Assert.Equal(expected, string.Join(',', result.Servers));
        Assert.Equal(3, result.Configured);
    }

    [Fact]
    public async Task A_server_is_addressed_by_its_configured_spelling()
    {
        Answers(s => Ok(s, "#entries", Entry(1)));

        var result = await LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance,
            [" lnx01.CONTOSO.local ", "LNX01.contoso.local"], Start, Start.AddHours(1));

        Assert.Equal("LNX01.contoso.local", Assert.Single(_calls).Server);
        Assert.Equal("LNX01.contoso.local", Assert.Single(result.Results).Server);
    }

    [Theory]
    [InlineData("lnx01")]
    [InlineData("other.contoso.local")]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("LNX01.contoso.local -v")]
    [InlineData("")]
    [InlineData(null)]
    public async Task A_server_outside_the_configuration_is_refused(string? server)
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            LinuxTools.GetLinuxMetrics(_executor, _options, NullLoggerFactory.Instance, ["LNX01.contoso.local", server!]));

        Assert.Contains("get_linux_servers", error.Message, StringComparison.Ordinal);
        Assert.Empty(_executor.ReceivedCalls());
    }

    [Fact]
    public async Task Log_filters_run_on_the_target()
    {
        Answers(s => Ok(s, "#entries"));

        await LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance, ["db01.contoso.local"],
            Start.AddMilliseconds(400), Start.AddHours(1).AddMilliseconds(400), unit: " sshd ", priority: "Error", text: "--file=x", max_lines: 50_000);

        Assert.Equal(new LinuxRequest("logs",
            ("since", "1700000000"), ("until", "1700003601"), ("max", "1001"), ("unit", "sshd"), ("priority", "3"), ("text", "--file=x")).Encode(),
            _calls.Single().Request);
    }

    [Fact]
    public void The_unit_example_leads_to_a_result_on_every_distribution()
    {
        var description = typeof(LinuxTools).GetMethod(nameof(LinuxTools.GetLinuxLogs))!.GetParameters().Single(p => p.Name == "unit")
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

        // journalctl does not follow aliases: on Debian and Ubuntu "sshd" finds nothing, without an error.
        Assert.DoesNotContain("e.g. 'sshd'", description, StringComparison.Ordinal);
        Assert.Contains("Debian", description, StringComparison.Ordinal);
    }

    [Fact]
    public void The_logs_description_says_that_an_empty_answer_can_mean_a_lost_journal()
    {
        // The role cannot tell a quiet server from one whose journal starts later.
        var description = typeof(LinuxTools).GetMethod(nameof(LinuxTools.GetLinuxLogs))!
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

        Assert.Contains("older than the server's journal", description, StringComparison.Ordinal);
        Assert.Contains("does not prove", description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("emerg", "0")]
    [InlineData("WARNING", "4")]
    [InlineData("warn", "4")]
    [InlineData("INFO", "6")]
    [InlineData("7", "7")]
    public async Task Priorities_are_names_or_numbers(string priority, string expected)
    {
        Answers(s => Ok(s, "#entries"));
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // "INFO".ToLower() is "ınfo" on the Turkish servers this runs on.
            System.Globalization.CultureInfo.CurrentCulture = new("tr-TR");
            await LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance, ["db01.contoso.local"], Start, Start.AddHours(1), priority: priority);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }

        Assert.EndsWith(new LinuxRequest("", ("priority", expected)).Encode()["v1 ".Length..], _calls.Single().Request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bad_log_parameters_are_explained_before_any_connection()
    {
        Task Call(DateTimeOffset? end = null, string? priority = null, string? text = null, string[]? servers = null)
            => LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance, servers ?? ["db01.contoso.local"], Start, end ?? Start.AddHours(1), priority: priority, text: text);

        await Assert.ThrowsAsync<McpException>(() => Call(end: Start));
        await Assert.ThrowsAsync<McpException>(() => Call(priority: "loud"));
        await Assert.ThrowsAsync<McpException>(() => Call(priority: "8"));
        await Assert.ThrowsAsync<McpException>(() => Call(text: new string('ğ', 128)));
        await Assert.ThrowsAsync<McpException>(() => Call(servers: []));
        Assert.Empty(_executor.ReceivedCalls());
    }

    [Fact]
    public async Task Log_entries_are_capped_and_newest_first()
    {
        Answers(s => Ok(s, ["#entries", .. Enumerable.Range(1, 4).Select(i => Entry(i)), " garbage"]));

        var result = (await LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance,
            ["db01.contoso.local"], Start, Start.AddHours(1), max_lines: 3)).Results.Single();

        Assert.True(result.Truncated);
        Assert.Equal("ok", result.Status);
        Assert.Equal([4, 3, 2], result.Entries.Select(e => (e.Time - Start).TotalSeconds));
    }

    [Fact]
    public async Task One_server_never_takes_the_others_down()
    {
        Answers(s => s switch
        {
            "db01.contoso.local" => new LinuxCallResult { Server = s, Status = ServerCallStatus.Unreachable, Error = "No answer within 30 s" },
            "db02.contoso.local" => throw new InvalidOperationException("boom"),
            _ => Ok(s, "#entries", Entry(1), "!journalctl did not finish within 20 s"),
        });

        var results = (await LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance,
            ["db01.contoso.local", "db02.contoso.local", "LNX01.contoso.local"], Start, Start.AddHours(1))).Results;

        Assert.Equal(["unreachable", "error", "partial"], results.Select(r => r.Status));
        Assert.Equal(["No answer within 30 s", "boom", "journalctl did not finish within 20 s"], results.Select(r => r.Error));
    }

    [Fact]
    public async Task Missing_journal_rights_are_an_error_and_not_an_empty_log()
    {
        Answers(s => Ok(s, "#entries", "!Hint: You are currently not seeing messages from other users and the system."));

        var result = (await LinuxTools.GetLinuxLogs(_executor, _options, NullLoggerFactory.Instance,
            ["db01.contoso.local"], Start, Start.AddHours(1))).Results.Single();

        Assert.Equal("error", result.Status);
        Assert.StartsWith("Hint", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metrics_and_inventory_requests()
    {
        Answers(s => Ok(s));

        await LinuxTools.GetLinuxMetrics(_executor, _options, NullLoggerFactory.Instance, ["db01.contoso.local"]);
        await LinuxTools.GetLinuxInventory(_executor, _options, NullLoggerFactory.Instance, "DB01.contoso.local", [" DISKS", "disks", "timers"], "openssl");

        Assert.Equal(
        [
            ("db01.contoso.local", "v1 metrics"),
            ("db01.contoso.local", new LinuxRequest("inventory", ("sections", "disks,timers"), ("name", "openssl")).Encode()),
        ], _calls);
    }

    [Fact]
    public async Task Unknown_sections_are_named_with_the_valid_ones()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => LinuxTools.GetLinuxInventory(
            _executor, _options, NullLoggerFactory.Instance, "db01.contoso.local", ["os", "gpo"]));

        Assert.Equal("Unknown section(s): gpo. Valid: os|services|software|ports|disks|network|timers", error.Message);
        await Assert.ThrowsAsync<McpException>(() => LinuxTools.GetLinuxInventory(
            _executor, _options, NullLoggerFactory.Instance, "db01.contoso.local", []));
    }

    [Fact]
    public void An_incomplete_configuration_is_reported_with_the_setting()
    {
        var options = Options.Create(new LinuxOptions { Servers = ["lnx01"] });

        var error = Assert.Throws<McpException>(() => LinuxTools.GetLinuxServers(options, NullLoggerFactory.Instance));

        Assert.Contains("Linux:KnownHostsFile", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_scripts_for_the_target_keep_the_rules_of_this_repository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!System.IO.Directory.Exists(Path.Combine(directory!.FullName, "deploy", "linux")))
            directory = directory.Parent;
        var scripts = System.IO.Directory.GetFiles(Path.Combine(directory.FullName, "deploy", "linux")).ToDictionary(f => Path.GetFileName(f), File.ReadAllText);

        Assert.Equal(["aiops-reader", "install-aiops-reader.sh", "uninstall-aiops-reader.sh"], scripts.Keys.Order(StringComparer.Ordinal));
        Assert.All(scripts, script =>
        {
            Assert.DoesNotContain('\r', script.Value);
            var code = script.Value.Split('\n').Where(l => !l.TrimStart().StartsWith('#'));
            // The firewall belongs to the network team, packages to the owner of the server,
            // and the account must stay without privileges.
            Assert.DoesNotContain(code, l => System.Text.RegularExpressions.Regex.IsMatch(l,
                @"(?<![/\w-])(ufw|firewall-cmd|iptables|ip6tables|nft|apt-get|apt|dnf|yum|zypper|sudo|sudoers|setcap|eval)\b"));
        });
    }
}
