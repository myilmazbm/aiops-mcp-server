using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AiOps.Mcp.Remoting;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Tools.Linux;

/// <summary>
/// Runs one ssh.exe per request. Its settings come only from the arguments below: no
/// configuration file is read, no host key is learned, nothing is forwarded and nothing asks.
/// </summary>
public sealed class SshLinuxExecutor(IOptions<LinuxOptions> options, ILogger<SshLinuxExecutor> logger) : ILinuxExecutor
{
    /// <summary>Twice what the role sends at most. More means that something else is answering.</summary>
    internal const int MaxAnswerBytes = 4 * 1024 * 1024;
    private const int MaxErrorBytes = 16 * 1024;

    private readonly LinuxOptions _options = options.Value;

    public async Task<LinuxCallResult> InvokeAsync(string server, LinuxRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await RunAsync(server, request, cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "ssh {Operation} on {Server}: {Status} in {ElapsedMs} ms {Error}",
            request.Operation, server, result.Status, stopwatch.ElapsedMilliseconds, result.Error);
        return result;
    }

    private async Task<LinuxCallResult> RunAsync(string server, LinuxRequest request, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(_options, server, request) };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return Failure(server, ServerCallStatus.Error, $"Cannot start {_options.SshPath}: {ex.Message}");
        }

        process.StandardInput.Close();
        // Both streams at once: a full stderr pipe would otherwise block ssh while stdout is read.
        var stdout = ReadAsync(process.StandardOutput.BaseStream, MaxAnswerBytes);
        var stderr = ReadAsync(process.StandardError.BaseStream, MaxErrorBytes);
        var finished = Task.WhenAll(stdout, stderr, process.WaitForExitAsync(CancellationToken.None));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.PerServerTimeoutSeconds));
        try
        {
            await finished.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            // The end of the process ends the reads; the limit is for a pipe that something still holds.
            await Task.WhenAny(finished, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(server, ServerCallStatus.Unreachable, $"No answer within {_options.PerServerTimeoutSeconds} s");
        }

        return Interpret(server, process.ExitCode, (await stdout.ConfigureAwait(false)).Text,
            (await stdout.ConfigureAwait(false)).Exceeded, (await stderr.ConfigureAwait(false)).Text);
    }

    internal static ProcessStartInfo CreateStartInfo(LinuxOptions options, string server, LinuxRequest request)
    {
        if (options.Problem() is { } problem || !options.Servers.Contains(server, StringComparer.Ordinal))
            throw new InvalidOperationException(options.Problem() ?? $"'{server}' is not one of Linux:Servers.");

        var start = new ProcessStartInfo(options.SshPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // A file named "none" in the current directory would otherwise count for old clients.
            WorkingDirectory = Path.GetDirectoryName(options.SshPath) ?? string.Empty,
        };

        string[] settings =
        [
            "BatchMode=yes",
            "StrictHostKeyChecking=yes",
            $"UserKnownHostsFile={Quote(options.KnownHostsFile!)}",
            "GlobalKnownHostsFile=none",
            "UpdateHostKeys=no",
            "ClearAllForwardings=yes",
            "ForwardAgent=no",
            "ForwardX11=no",
            "PermitLocalCommand=no",
            "LogLevel=ERROR",
            $"ConnectTimeout={options.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture)}",
            "ConnectionAttempts=1",
            "ServerAliveInterval=5",
            "ServerAliveCountMax=2",
            "PasswordAuthentication=no",
            "KbdInteractiveAuthentication=no",
            .. string.IsNullOrWhiteSpace(options.IdentityFile)
                ? (string[])
                [
                    "PreferredAuthentications=gssapi-with-mic",
                    "GSSAPIAuthentication=yes",
                    // The target only reads itself; it must not be able to act as the service elsewhere.
                    "GSSAPIDelegateCredentials=no",
                    "PubkeyAuthentication=no",
                ]
                :
                [
                    "PreferredAuthentications=publickey",
                    "GSSAPIAuthentication=no",
                    "IdentitiesOnly=yes",
                    "IdentityAgent=none",
                    $"IdentityFile={Quote(options.IdentityFile)}",
                ],
        ];

        string[] arguments =
        [
            "-F", "none", "-T",
            .. settings.SelectMany(s => new[] { "-o", s }),
            "-p", options.Port.ToString(CultureInfo.InvariantCulture),
            "-l", options.User,
            "--", server, request.Encode(),
        ];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>
    /// ssh splits these settings at spaces unless quoted, and inside quotes a backslash can
    /// start an escape sequence. Windows accepts forward slashes everywhere.
    /// </summary>
    private static string Quote(string path) => $"\"{path.Replace('\\', '/')}\"";

    /// <summary>
    /// Keeps at most <paramref name="limit"/> bytes and discards the rest, so that the process
    /// never blocks on a full pipe. On a thread of its own because the pipes of a child process
    /// only support blocking reads, and a fan-out would take that many threads from the pool.
    /// </summary>
    private static Task<(string Text, bool Exceeded)> ReadAsync(Stream source, int limit)
        => Task.Factory.StartNew(() =>
        {
            using var kept = new MemoryStream();
            var buffer = new byte[32 * 1024];
            var exceeded = false;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                var room = Math.Min(read, limit - (int)kept.Length);
                kept.Write(buffer, 0, room);
                exceeded |= room < read;
            }

            return (Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length), exceeded);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>255 is ssh itself; every other exit code comes from the target.</summary>
    internal static LinuxCallResult Interpret(string server, int exitCode, string stdout, bool exceeded, string stderr)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var reason = TextUtil.Truncate(lines.Length > 0 ? lines[^1] : "no message", 300);

        if (exitCode == 255)
            return Failure(server, ServerCallStatus.Unreachable, Explain(stderr, lines, reason));
        if (exitCode == 64)
            return Failure(server, ServerCallStatus.Error, $"The aiops-reader role did not accept the request: {reason}");
        if (exitCode != 0)
            return Failure(server, ServerCallStatus.Error,
                $"The aiops-reader role is not installed correctly on this server (exit code {exitCode}: {reason})");
        if (exceeded)
            return Failure(server, ServerCallStatus.Error, "The answer is larger than the aiops-reader role can send.");

        return LinuxAnswer.Parse(stdout) is { } answer
            ? new LinuxCallResult { Server = server, Status = ServerCallStatus.Ok, Answer = answer }
            : Failure(server, ServerCallStatus.Error, "The answer does not come from the aiops-reader role.");
    }

    private static string Explain(string stderr, string[] lines, string reason)
    {
        // A changed key can be an attack and must not read like an ordinary connection problem.
        if (stderr.Contains("HOST IDENTIFICATION HAS CHANGED", StringComparison.Ordinal))
            return "Host key mismatch: the server presents a different key than Linux:KnownHostsFile. It was reinstalled, or something else answers at its address.";
        if (stderr.Contains("host key is known for", StringComparison.Ordinal))
            return "Host key unknown: Linux:KnownHostsFile has no key for this server.";
        if (stderr.Contains("Host key verification failed", StringComparison.Ordinal))
            return $"Host key verification failed: {reason}";
        if (stderr.Contains("UNPROTECTED PRIVATE KEY FILE", StringComparison.Ordinal))
            return "Authentication failed: ssh ignores Linux:IdentityFile because other accounts can read it. Allow only the service account, SYSTEM and Administrators.";
        // The refusal by the server, which is what reason holds, is only the consequence.
        if (lines.FirstOrDefault(l => l.StartsWith("Load key ", StringComparison.Ordinal)) is { } unusable)
        {
            var cause = TextUtil.Truncate(unusable[(unusable.LastIndexOf('"') + 1)..].TrimStart(':', ' '), 300);
            return $"Authentication failed: ssh cannot use Linux:IdentityFile on the MCP host ({cause}). Check that the service account can read it.";
        }

        if (stderr.Contains("Permission denied", StringComparison.Ordinal))
            return $"Authentication failed: {reason}";
        // The Windows client is silent at this log level when the port is closed.
        return lines.Length == 0
            ? "Connection failed without a message, usually because nothing accepts connections on the ssh port."
            : $"Connection failed: {reason}";
    }

    private static LinuxCallResult Failure(string server, ServerCallStatus status, string error)
        => new() { Server = server, Status = status, Error = error };
}
