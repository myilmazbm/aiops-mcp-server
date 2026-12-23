using System.Security.Cryptography;
using System.Text;

namespace AiOps.Mcp.Secrets;

public interface ISecretReader
{
    /// <summary>Returns the secret stored in the file. Throws <see cref="SecretUnavailableException"/> when it cannot be read.</summary>
    string Read(string path);
}

/// <summary>The message names the file and the remedy, never the content, so it is safe to log and to return to a client.</summary>
public sealed class SecretUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads an API token written by deploy/Set-AiOpsSecret.ps1.
///
/// Zabbix and Grafana have no integrated authentication for their APIs, so a token has to
/// exist somewhere. It never enters configuration: the config names a file, and the file holds
/// the token encrypted with DPAPI (machine scope) behind an ACL that admits the service
/// account and administrators. The ACL is what stops other local accounts, since any process on
/// the machine may call DPAPI; the encryption is what makes a copied file or a backup useless
/// on another machine.
///
/// The file is read on every use, so replacing a token needs no service restart.
/// </summary>
public sealed class DpapiSecretReader : ISecretReader
{
    /// <summary>First line of the file; a plain-text token dropped in by hand is refused instead of used.</summary>
    public const string Header = "aiops-secret:v1:dpapi-machine";

    /// <summary>Not a secret: binds the blob to this application. Must match Set-AiOpsSecret.ps1.</summary>
    internal static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AiOpsMcp/secret/v1");

    private const int MaxFileBytes = 64 * 1024;

    public string Read(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new SecretUnavailableException("Secret files are protected with DPAPI and can only be read on Windows.");

        string[] lines;
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
                throw new SecretUnavailableException($"Secret file '{path}' is too large to be one written by Set-AiOpsSecret.ps1.");
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new SecretUnavailableException(
                $"Secret file '{path}' could not be read ({ex.GetType().Name}). Create it with deploy/Set-AiOpsSecret.ps1 and grant the service account read access.", ex);
        }

        if (lines.Length < 2 || lines[0].Trim() != Header)
            throw new SecretUnavailableException($"Secret file '{path}' was not written by deploy/Set-AiOpsSecret.ps1; plain-text tokens are not accepted.");

        try
        {
            var clear = ProtectedData.Unprotect(Convert.FromBase64String(lines[1].Trim()), Entropy, DataProtectionScope.LocalMachine);
            var secret = Encoding.UTF8.GetString(clear).Trim();
            // A control character would be rejected by the HTTP header writer with a message
            // that quotes the value, so it is refused here where the message is ours.
            if (secret.Length == 0 || secret.Any(char.IsControl))
                throw new SecretUnavailableException($"Secret file '{path}' does not hold a usable token. Write it again with deploy/Set-AiOpsSecret.ps1.");
            return secret;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new SecretUnavailableException(
                $"Secret file '{path}' could not be decrypted. It only opens on the machine it was written on; write it again here with deploy/Set-AiOpsSecret.ps1.", ex);
        }
    }
}
