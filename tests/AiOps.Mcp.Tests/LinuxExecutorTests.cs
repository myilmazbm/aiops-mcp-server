using System.Diagnostics;
using System.Text;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Tests;

/// <summary>
/// The ssh client is the only place where configuration and requests become a command line.
/// These tests pin what it is started with and how its outcome is reported.
/// </summary>
public sealed class LinuxExecutorTests : IDisposable
{
    private const string Server = "lnx01.contoso.local";
    // With a space on purpose: the service is normally installed below "Program Files".
    private readonly DirectoryInfo _directory = System.IO.Directory.CreateTempSubdirectory("aiops linux ");

    public void Dispose() => _directory.Delete(recursive: true);

    private static LinuxOptions Options(Action<LinuxOptions>? change = null)
    {
        var options = new LinuxOptions
        {
            Servers = [Server],
            KnownHostsFile = @"C:\Program Files\AiOpsMcp\known_hosts",
        };
        change?.Invoke(options);
        return options;
    }

    private static List<string> Arguments(LinuxOptions options, LinuxRequest? request = null)
        => [.. SshLinuxExecutor.CreateStartInfo(options, Server, request ?? new LinuxRequest("metrics")).ArgumentList];

    [Fact]
    public void Kerberos_is_used_without_an_identity_file()
    {
        Assert.Equal(
        [
            "-F", "none", "-T",
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=yes",
            "-o", "UserKnownHostsFile=\"C:/Program Files/AiOpsMcp/known_hosts\"",
            "-o", "GlobalKnownHostsFile=none",
            "-o", "UpdateHostKeys=no",
            "-o", "ClearAllForwardings=yes",
            "-o", "ForwardAgent=no",
            "-o", "ForwardX11=no",
            "-o", "PermitLocalCommand=no",
            "-o", "LogLevel=ERROR",
            "-o", "ConnectTimeout=10",
            "-o", "ConnectionAttempts=1",
            "-o", "ServerAliveInterval=5",
            "-o", "ServerAliveCountMax=2",
            "-o", "PasswordAuthentication=no",
            "-o", "KbdInteractiveAuthentication=no",
            "-o", "PreferredAuthentications=gssapi-with-mic",
            "-o", "GSSAPIAuthentication=yes",
            "-o", "GSSAPIDelegateCredentials=no",
            "-o", "PubkeyAuthentication=no",
            "-p", "22", "-l", "aiops-reader", "--", Server, "v1 metrics",
        ], Arguments(Options()));
    }

    [Fact]
    public void An_identity_file_switches_to_that_key_only()
    {
        var arguments = Arguments(Options(o => { o.IdentityFile = @"D:\AIOps keys\id_ed25519"; o.Port = 2222; }));

        Assert.Contains("IdentityFile=\"D:/AIOps keys/id_ed25519\"", arguments);
        Assert.Contains("IdentitiesOnly=yes", arguments);
        Assert.Contains("IdentityAgent=none", arguments);
        Assert.Contains("PreferredAuthentications=publickey", arguments);
        Assert.Contains("GSSAPIAuthentication=no", arguments);
        Assert.DoesNotContain("PubkeyAuthentication=no", arguments);
        Assert.Equal(["-p", "2222", "-l", "aiops-reader", "--", Server, "v1 metrics"], arguments[^7..]);
    }

    [Fact]
    public async Task The_real_client_understands_every_setting()
    {
        var options = Options(o => o.IdentityFile = @"D:\AIOps keys\id_ed25519");
        if (!File.Exists(options.SshPath))
            return; // the OpenSSH client is an optional Windows feature

        // -G prints the effective settings and ends without connecting.
        var start = SshLinuxExecutor.CreateStartInfo(options, Server, new LinuxRequest("metrics"));
        start.ArgumentList.Insert(0, "-G");
        using var ssh = Process.Start(start)!;
        ssh.StandardInput.Close();
        var error = ssh.StandardError.ReadToEndAsync();
        var settings = (await ssh.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.TrimEntries);

        Assert.Equal("", await error);
        Assert.Contains("hostname " + Server, settings);
        Assert.Contains("user aiops-reader", settings);
        Assert.Contains("stricthostkeychecking true", settings);
        Assert.Contains("batchmode yes", settings);
        Assert.Contains("clearallforwardings yes", settings);
        Assert.Contains("identityfile D:/AIOps keys/id_ed25519", settings);
        Assert.Contains("userknownhostsfile C:/Program Files/AiOpsMcp/known_hosts", settings);
        Assert.Contains("gssapiauthentication no", settings);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("lnx01 -v")]
    [InlineData("user@lnx01")]
    [InlineData("lnx01\n")]
    [InlineData("lnx01/x")]
    [InlineData("ssh://lnx01")]
    [InlineData("")]
    public void A_configured_name_that_is_not_a_host_name_is_refused(string name)
    {
        var options = Options(o => o.Servers = [Server, name]);

        Assert.Contains("Linux:Servers", options.Problem(), StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => Arguments(options));
    }

    [Fact]
    public void Other_configuration_mistakes_are_named()
    {
        Assert.Null(Options().Problem());
        Assert.Contains("Linux:Servers", new LinuxOptions().Problem(), StringComparison.Ordinal);
        Assert.Contains("Linux:KnownHostsFile", Options(o => o.KnownHostsFile = " ").Problem(), StringComparison.Ordinal);
        Assert.Contains("Linux:User", Options(o => o.User = "-oX=y").Problem(), StringComparison.Ordinal);
        Assert.Contains("must not contain", Options(o => o.IdentityFile = "C:\\a\" b").Problem(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_that_is_not_configured_never_becomes_an_argument()
        => Assert.Throws<InvalidOperationException>(() =>
            SshLinuxExecutor.CreateStartInfo(Options(), "other.contoso.local", new LinuxRequest("metrics")));

    [Fact]
    public void Values_are_encoded_so_that_no_shell_or_parser_sees_them()
    {
        // The first two requests are also sent to the role in deploy/linux/tests/run-tests.sh.
        Assert.Equal("v1 inventory sections=b3M", new LinuxRequest("inventory", ("sections", "os")).Encode());
        Assert.Equal("v1 logs text=JChyZWJvb3QpOyBgaWRgICc", new LinuxRequest("logs", ("text", "$(reboot); `id` '")).Encode());
        Assert.Equal("v1 logs a=xLE_ b=fn5-", new LinuxRequest("logs", ("a", "ı?"), ("b", "~~~")).Encode());
    }

    [Theory]
    [InlineData("@@@@@@@\r\n@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @\r\nHost key for lnx01 has changed and you have requested strict checking.\r\nHost key verification failed.\r\n", "Host key mismatch")]
    [InlineData("No ED25519 host key is known for lnx01 and you have requested strict checking.\r\nHost key verification failed.\r\n", "Host key unknown")]
    [InlineData("@@@@\r\n@ WARNING: UNPROTECTED PRIVATE KEY FILE! @\r\nThis private key will be ignored.\r\naiops-reader: Permission denied (publickey).\r\n", "Authentication failed: ssh ignores Linux:IdentityFile")]
    [InlineData("@@@@\r\n@ WARNING: UNPROTECTED PRIVATE KEY FILE! @\r\nThis private key will be ignored.\r\nLoad key \"C:/keys/linux_id_ed25519\": bad permissions\r\naiops-reader@lnx01: Permission denied (publickey).\r\n", "Authentication failed: ssh ignores Linux:IdentityFile")]
    [InlineData("Load key \"C:/keys/linux_id_ed25519\": Permission denied\r\naiops-reader@lnx01: Permission denied (publickey).\r\n", "Authentication failed: ssh cannot use Linux:IdentityFile on the MCP host (Permission denied).")]
    [InlineData("Load key \"C:/keys/linux_id_ed25519\": invalid format\r\naiops-reader@lnx01: Permission denied (publickey).\r\n", "Authentication failed: ssh cannot use Linux:IdentityFile on the MCP host (invalid format).")]
    [InlineData("aiops-reader@lnx01: Permission denied (publickey).\r\n", "Authentication failed: aiops-reader@lnx01: Permission denied (publickey).")]
    [InlineData("ssh: connect to host lnx01 port 22: Connection timed out\r\n", "Connection failed: ssh: connect to host lnx01 port 22: Connection timed out")]
    [InlineData("ssh: Could not resolve hostname lnx01: No such host is known. \r\n", "Connection failed: ssh: Could not resolve hostname")]
    [InlineData("", "Connection failed without a message")]
    public void A_failed_connection_says_what_kind_of_failure_it_is(string stderr, string expected)
    {
        var result = SshLinuxExecutor.Interpret(Server, 255, "", false, stderr);

        Assert.Equal(ServerCallStatus.Unreachable, result.Status);
        Assert.StartsWith(expected, result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(64, "", "rejected: the value of unit is not allowed\n", "the value of unit is not allowed")]
    [InlineData(127, "", "sh: 1: v1: not found\n", "not installed correctly")]
    [InlineData(0, "Welcome to lnx01\naiops-reader 1\n.\n", "", "does not come from")]
    [InlineData(0, "", "", "does not come from")]
    [InlineData(0, "aiops-reader 1", "", "does not come from")]
    public void An_answer_that_is_not_from_the_role_is_an_error(int exitCode, string stdout, string stderr, string expected)
    {
        var result = SshLinuxExecutor.Interpret(Server, exitCode, stdout, false, stderr);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
    }

    // ---- with a batch file in the place of ssh.exe ------------------------------------------

    private async Task<(LinuxCallResult Result, TimeSpan Elapsed)> RunAsync(string batch, int timeout = 30, CancellationToken cancellationToken = default)
    {
        var client = Path.Combine(_directory.FullName, "fake ssh.cmd");
        await File.WriteAllTextAsync(client, "@echo off\r\ncd /d \"%~dp0\"\r\n" + batch, Encoding.ASCII);
        var executor = new SshLinuxExecutor(
            Microsoft.Extensions.Options.Options.Create(Options(o => { o.SshPath = client; o.PerServerTimeoutSeconds = timeout; })),
            NullLogger<SshLinuxExecutor>.Instance);
        var stopwatch = Stopwatch.StartNew();
        var result = await executor.InvokeAsync(Server, new LinuxRequest("metrics"), cancellationToken);
        return (result, stopwatch.Elapsed);
    }

    private void File_(string name, string content) => File.WriteAllText(Path.Combine(_directory.FullName, name), content);

    [Fact]
    public async Task A_full_error_stream_does_not_block_the_answer()
    {
        File_("noise.txt", new string('x', 1_000_000));
        File_("answer.txt", "aiops-reader 1\n#host\n uptime 5 5\n şğı\n.\n");

        var (result, _) = await RunAsync("type noise.txt 1>&2\r\ntype answer.txt\r\nexit /b 0\r\n");

        Assert.Equal(ServerCallStatus.Ok, result.Status);
        Assert.Equal(["uptime 5 5", "şğı"], result.Answer!["host"].Rows);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_is_given_up()
    {
        var (result, elapsed) = await RunAsync("ping -n 60 127.0.0.1\r\n", timeout: 1);

        Assert.Equal(ServerCallStatus.Unreachable, result.Status);
        Assert.Equal("No answer within 1 s", result.Error);
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"took {elapsed}");
    }

    [Fact]
    public async Task A_cancelled_call_is_not_reported_as_a_server_problem()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunAsync("ping -n 60 127.0.0.1\r\n", cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task An_endless_answer_is_not_kept()
    {
        File_("big.txt", "aiops-reader 1\n" + new string('x', SshLinuxExecutor.MaxAnswerBytes));

        var (result, _) = await RunAsync("type big.txt\r\n");

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Contains("larger", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_client_is_an_error_and_not_an_exception()
    {
        var executor = new SshLinuxExecutor(
            Microsoft.Extensions.Options.Options.Create(Options(o => o.SshPath = Path.Combine(_directory.FullName, "ssh.exe"))),
            NullLogger<SshLinuxExecutor>.Instance);

        var result = await executor.InvokeAsync(Server, new LinuxRequest("metrics"), CancellationToken.None);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.StartsWith("Cannot start", result.Error, StringComparison.Ordinal);
    }
}
