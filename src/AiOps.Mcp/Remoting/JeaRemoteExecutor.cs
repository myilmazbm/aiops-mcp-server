using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Remoting;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Remoting;

public sealed class JeaRemoteExecutor(
    PsSessionPool pool,
    IOptions<RemotingOptions> options,
    ILogger<JeaRemoteExecutor> logger) : IRemoteExecutor
{
    private readonly RemotingOptions _options = options.Value;

    public async Task<ServerCallResult> InvokeAsync(string server, RemoteCommand command, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        // The pool arms the per-server timeout only after the session is acquired and passes
        // it as workToken, so queue time doesn't count against it.
        var endpoint = command.Endpoint ?? _options.JeaEndpointName;
        var started = false;
        try
        {
            var result = await pool.UseSessionAsync(server, endpoint, async (runspace, workToken) =>
            {
                started = true;
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;
                for (var stage = command; stage is not null; stage = stage.Pipe)
                {
                    ps.AddCommand(stage.CommandName);
                    foreach (var (name, value) in stage.Parameters)
                    {
                        if (value is not null)
                            ps.AddParameter(name, value);
                    }
                }

                // Only a request: neither a frozen server nor every cmdlet reacts to it. The pool
                // ends the wait at the limit, whatever becomes of this.
                await using var registration = workToken.Register(() => ps.BeginStop(null, null));
                var output = (await ps.InvokeAsync().ConfigureAwait(false)).ToList();

                if (ps.HadErrors && ps.Streams.Error.Count > 0)
                {
                    var first = ps.Streams.Error[0];
                    return new ServerCallResult
                    {
                        Server = server,
                        Status = ServerCallStatus.Error,
                        Output = output,
                        Error = first.ToString(),
                        ErrorId = first.FullyQualifiedErrorId,
                    };
                }

                return new ServerCallResult { Server = server, Status = ServerCallStatus.Ok, Output = output };
            }, TimeSpan.FromSeconds(_options.PerServerTimeoutSeconds), cancellationToken).ConfigureAwait(false);

            LogCall(server, command, stopwatch, result);
            return result;
        }
        catch (Exception ex)
        {
            // Whatever a cancelled command failed with, a stopped pipeline for example, is no
            // result of the server.
            cancellationToken.ThrowIfCancellationRequested();

            var result = Classify(server, ex);
            if (ex is OperationCanceledException)
            {
                // Not by the caller, so one of the two limits of the pool.
                result = result with
                {
                    Error = started ? $"No response within {_options.PerServerTimeoutSeconds} s" : $"No session within {_options.OpenTimeoutSeconds} s",
                    TimedOut = started,
                };
            }

            LogCall(server, command, stopwatch, result);
            return result;
        }
    }

    public Task<IReadOnlyList<ServerCallResult>> InvokeManyAsync(
        IReadOnlyList<string> servers, RemoteCommand command, CancellationToken cancellationToken)
        => FanOut.RunAsync(
            servers, _options.MaxConcurrency,
            server => InvokeAsync(server, command, cancellationToken),
            cancellationToken);

    private static ServerCallResult Classify(string server, Exception ex)
    {
        var unreachable = ex is TimeoutException or PSRemotingTransportException or OperationCanceledException;

        return new ServerCallResult
        {
            Server = server,
            Status = unreachable ? ServerCallStatus.Unreachable : ServerCallStatus.Error,
            Error = ex.Message,
            ErrorId = (ex as RuntimeException)?.ErrorRecord?.FullyQualifiedErrorId,
        };
    }

    private void LogCall(string server, RemoteCommand command, Stopwatch stopwatch, ServerCallResult result)
    {
        logger.LogInformation(
            "Remote call {Command} on {Server}: {Status} in {ElapsedMs} ms, {OutputCount} objects",
            command.CommandName, server, result.Status, stopwatch.ElapsedMilliseconds, result.Output.Count);
    }
}
