using System.Buffers.Text;
using System.Text;
using AiOps.Mcp.Remoting;

namespace AiOps.Mcp.Tools.Linux;

/// <summary>
/// One request to the aiops-reader role. What it may contain is decided by the role on the
/// target (deploy/linux/aiops-reader), not here; the encoding only keeps values intact on
/// their way through the ssh client and the login shell.
/// </summary>
public sealed record LinuxRequest(string Operation, params (string Key, string Value)[] Values)
{
    public string Encode()
        => string.Join(' ', Values
            .Select(v => $"{v.Key}={Base64Url.EncodeToString(Encoding.UTF8.GetBytes(v.Value))}")
            .Prepend($"v1 {Operation}"));
}

public sealed record LinuxCallResult
{
    public required string Server { get; init; }
    public required ServerCallStatus Status { get; init; }

    /// <summary>Present exactly when Status is Ok.</summary>
    public LinuxAnswer? Answer { get; init; }
    public string? Error { get; init; }
}

public interface ILinuxExecutor
{
    /// <summary>
    /// Sends the request to one server, given by its configured name. Every failure of the
    /// server or the connection is returned, not thrown.
    /// </summary>
    Task<LinuxCallResult> InvokeAsync(string server, LinuxRequest request, CancellationToken cancellationToken);
}
