using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;

namespace AiOps.Mcp.LabTests;

/// <summary>Answers like deploy/linux/aiops-reader, for tests whose subject is what happens to the answer.</summary>
internal sealed class FakeLinuxRole(Func<string, LinuxCallResult> answer) : ILinuxExecutor
{
    public Task<LinuxCallResult> InvokeAsync(string server, LinuxRequest request, CancellationToken cancellationToken)
        => Task.FromResult(answer(server));

    /// <param name="packages">Name and version, separated by a tab.</param>
    public static LinuxCallResult Healthy(string server, params string[] packages) => new()
    {
        Server = server,
        Status = ServerCallStatus.Ok,
        Answer = LinuxAnswer.Parse(string.Join('\n',
        [
            "aiops-reader 1",
            "#os", " PRETTY_NAME=\"Oracle Linux Server 9.6\"",
            "#software", .. packages.Select(p => $" {p}\tx86_64\tContoso Türkiye A.Ş.\t1700000000\t"),
            "#ports", " tcp LISTEN 0 128 0.0.0.0:22 0.0.0.0:* ino:1 sk:1 <->",
            "#services.units", " sshd.service loaded active running OpenSSH server daemon",
            "#services.files", " sshd.service enabled",
            "#timers", "#disks",
            "#network.links", " 2: eth0: <UP> mtu 1500 state UP",
            "#network.addresses", " 2: eth0    inet 192.0.2.10/24 scope global eth0",
            "#network.routes", "#network.dns",
            ".", "",
        ])),
    };

    public static LinuxCallResult Unreachable(string server) => new() { Server = server, Status = ServerCallStatus.Unreachable, Error = "timed out" };
}
