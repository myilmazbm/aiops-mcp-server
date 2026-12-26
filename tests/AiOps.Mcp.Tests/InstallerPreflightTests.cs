using System.Management.Automation.Language;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AiOps.Mcp.Tests;

/// <summary>Runs the real preflight against loopback, with stand-ins for what would leave this machine.</summary>
public sealed class InstallerPreflightTests : IDisposable
{
    private readonly string _sandbox = System.IO.Directory.CreateTempSubdirectory("aiops-preflight-").FullName;

    public void Dispose() => System.IO.Directory.Delete(_sandbox, recursive: true);

    [Theory]
    // For a caller who is no administrator there, WinRM refuses every name, also one that does not exist.
    [InlineData("AccessDenied", "[WARN] 127.0.0.1 AIOpsReader: WinRM refuses")]
    [InlineData("InvalidResourceUri", "[PASS] 127.0.0.1 AIOpsReader: answers")]
    [InlineData("CannotConnect", "[WARN] 127.0.0.1 AIOpsReader: refused")]
    public async Task A_refused_session_shows_the_endpoint_only_when_another_name_is_not_found(string answerToAnyOtherName, string expected)
    {
        using var winRm = new TcpListener(IPAddress.Loopback, 0);
        winRm.Start();

        var output = await RunAsync(
            $$"""
            function New-PSSession {
                [CmdletBinding()] param($ComputerName, $Port, $ConfigurationName, $SessionOption)
                $id = if ($ConfigurationName -eq 'AIOpsReader') { 'AccessDenied' } else { '{{answerToAnyOtherName}}' }
                throw (New-Object System.Management.Automation.ErrorRecord (New-Object Exception 'not today'), "$id,PSSessionOpenFailed", 'OpenError', $null)
            }
            Preflight @{ Servers = '127.0.0.1'; WinRmPort = {{((IPEndPoint)winRm.LocalEndpoint).Port}} }
            """);

        Assert.StartsWith(expected, Assert.Single(output, l => l.Contains("AIOpsReader:")));
    }

    [Theory]
    [InlineData(@"127.0.0.1\PROD,1433", "TCP 127.0.0.1:1433")]
    [InlineData(@"127.0.0.1\PROD", "without a port")]
    public async Task A_named_instance_with_a_port_is_checked(string sqlServer, string expected)
        => Assert.Contains(expected, Assert.Single(await RunAsync($"Preflight @{{ SqlServer = '{sqlServer}' }}"), l => l.Contains("SQL Server:")));

    [Fact]
    public async Task A_folder_the_installer_would_refuse_fails()
    {
        var output = await RunAsync(
            """
            $null = New-Item -ItemType Directory "$sandbox\new", "$sandbox\Apps\Payroll", "$sandbox\AiOpsMcp\publish"
            Set-Content "$sandbox\AiOpsMcp\publish\AiOps.Mcp.exe" ''
            Preflight @{ InstallDir = "$sandbox\new" }
            Preflight @{ InstallDir = "$sandbox\Apps" }
            # As in the quick start: relative to the folder of the package.
            Set-Location "$sandbox\AiOpsMcp"
            Preflight @{ InstallDir = "$sandbox\AiOpsMcp"; PublishDir = '.\publish' }
            """);

        Assert.Collection(output.Where(l => l.Contains("Install directory:")),
            l => Assert.StartsWith("[PASS]", l),
            l => Assert.Matches(@"^\[FAIL\].*holds something else", l),
            l => Assert.Matches(@"^\[FAIL\].*is inside", l));
    }

    [Theory]
    // What the server sends besides its own certificate, and what is missing on this machine then.
    [InlineData(true, "UntrustedRoot", "CN=Test Root")]
    [InlineData(false, "PartialChain", "CN=Test Issuing")]
    public async Task A_certificate_is_judged_with_those_the_server_sends_along(bool sendsIssuers, string status, string missing)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var (leaf, issuers) = CreateCertificates();
        var sent = string.Join(',', (sendsIssuers ? issuers : []).Prepend(leaf).Select(c => $"'{Convert.ToBase64String(c)}'"));

        // No real handshake: on Windows a server sends issuers only after adding them to a certificate store.
        var output = await RunAsync(
            $$"""
            function New-Object($TypeName, $ArgumentList) {
                if ($TypeName -ne 'System.Net.Security.SslStream') { return Microsoft.PowerShell.Utility\New-Object @PSBoundParameters }
                $sent = @({{sent}}) | ForEach-Object { [System.Security.Cryptography.X509Certificates.X509Certificate2][Convert]::FromBase64String($_) }
                $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new()
                $chain.ChainPolicy.ExtraStore.AddRange($sent)
                $validate = $ArgumentList[2]
                [pscustomobject]@{ RemoteCertificate = $sent[0] } |
                    Add-Member -PassThru ScriptMethod Dispose { } |
                    Add-Member -PassThru ScriptMethod AuthenticateAsClient { if ($validate) { $null = $validate.Invoke($this, $sent[0], $chain, 'RemoteCertificateChainErrors') } }.GetNewClosure()
            }
            Preflight @{ GrafanaUrl = 'https://127.0.0.1:{{((IPEndPoint)listener.LocalEndpoint).Port}}/' }
            """);

        var line = Assert.Single(output, l => l.Contains("Grafana certificate:"));
        Assert.StartsWith("[FAIL]", line);
        Assert.Contains(status, line);
        Assert.Contains($"'{missing}'", line);
    }

    private static (byte[] Leaf, byte[][] Issuers) CreateCertificates()
    {
        var (from, to) = (DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var rootKey = RSA.Create(2048);
        using var issuingKey = RSA.Create(2048);
        using var leafKey = RSA.Create(2048);
        using var root = Request("CN=Test Root", rootKey, isAuthority: true).CreateSelfSigned(from, to);
        using var issuing = Request("CN=Test Issuing", issuingKey, isAuthority: true).Create(root, from, to, [1]).CopyWithPrivateKey(issuingKey);
        using var leaf = Request("CN=127.0.0.1", leafKey, isAuthority: false).Create(issuing, from, to, [2]);
        return (leaf.RawData, [issuing.RawData, root.RawData]);

        static CertificateRequest Request(string name, RSA key, bool isAuthority)
        {
            var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isAuthority, false, 0, true));
            return request;
        }
    }

    /// <summary>Runs the steps and returns the lines the preflight prints.</summary>
    private async Task<string[]> RunAsync(string steps)
    {
        var (_, output, errors) = await WindowsPowerShellProcess.RunAsync(
            $$"""
            $ErrorActionPreference = 'Stop'
            $sandbox = '{{CodeGeneration.EscapeSingleQuotedStringContent(_sandbox)}}'
            function Test-ADServiceAccount { $true }
            function Preflight($more) {
                # A named instance without a port is not contacted.
                $parameters = @{ SqlServer = '127.0.0.1\PROD'; InstallDir = "$sandbox\AiOpsMcp" }
                foreach ($name in $more.Keys) { $parameters[$name] = $more[$name] }
                & '{{CodeGeneration.EscapeSingleQuotedStringContent(RepoFile("deploy/Test-AiOpsPrerequisites.ps1"))}}' -ServiceAccount 'CONTOSO\gMSA-AIOps$' -TimeoutSeconds 5 @parameters
            }
            {{steps}}
            """);

        Assert.True(errors.Length == 0, output + errors);
        return output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    }

    private static string RepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
            dir = dir.Parent;
        return Path.GetFullPath(Path.Combine(dir?.FullName ?? throw new FileNotFoundException(relativePath), relativePath));
    }
}
