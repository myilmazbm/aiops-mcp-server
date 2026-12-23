using System.Text.RegularExpressions;

namespace AiOps.Mcp.Tools.Linux;

public sealed partial class LinuxOptions
{
    public const string SectionName = "Linux";

    /// <summary>
    /// The Linux servers the tools may reach and the nightly inventory sweep reads, by the name
    /// used in the known-hosts file. Doubles as an allow-list: a server name from a tool call is
    /// only ever matched against this list, so caller text never becomes an argument of ssh.exe.
    /// Empty disables both.
    /// </summary>
    public string[] Servers { get; set; } = [];

    /// <summary>Unprivileged account created by deploy/linux/install-aiops-reader.sh.</summary>
    public string User { get; set; } = "aiops-reader";

    public int Port { get; set; } = 22;

    /// <summary>Private key file readable only by the service account. Empty = Kerberos with the service identity (gMSA).</summary>
    public string? IdentityFile { get; set; }

    /// <summary>Host keys of the servers. Mandatory: an unknown or changed host key is refused, never learned.</summary>
    public string? KnownHostsFile { get; set; }

    /// <summary>Absolute, so that the client cannot be replaced through PATH.</summary>
    public string SshPath { get; set; } = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");

    public int MaxConcurrency { get => _maxConcurrency; set => _maxConcurrency = Math.Max(1, value); }
    private int _maxConcurrency = 10;

    public int PerServerTimeoutSeconds { get => _perServerTimeoutSeconds; set => _perServerTimeoutSeconds = Math.Max(1, value); }
    private int _perServerTimeoutSeconds = 30;

    public int ConnectTimeoutSeconds { get => _connectTimeoutSeconds; set => _connectTimeoutSeconds = Math.Max(1, value); }
    private int _connectTimeoutSeconds = 10;

    public bool Configured => Servers is { Length: > 0 };

    /// <summary>
    /// The first mistake in the section, or null. These values become arguments of ssh.exe,
    /// where a name with a leading '-' would be read as an option.
    /// </summary>
    public string? Problem()
    {
        if (!Configured)
            return "Linux:Servers is empty.";
        if (Servers.FirstOrDefault(s => s is null || !HostName().IsMatch(s)) is { } name)
            return $"Linux:Servers contains '{name}', which is not a host name.";
        if (!AccountName().IsMatch(User))
            return "Linux:User is not a Linux account name.";
        if (string.IsNullOrWhiteSpace(KnownHostsFile))
            return "Linux:KnownHostsFile is not set. It must list the host keys of the servers.";
        // ssh expands % and ${} in file names and has no way to write them literally in every version.
        if ((KnownHostsFile + IdentityFile).AsSpan().ContainsAny('"', '%', '$'))
            return "Linux:KnownHostsFile and Linux:IdentityFile must not contain \", % or $.";
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z")]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[a-z_][a-z0-9_-]{0,31}\z")]
    private static partial Regex AccountName();
}
