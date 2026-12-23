using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AiOps.Mcp.Secrets;

namespace AiOps.Mcp.Tests;

[SupportedOSPlatform("windows")]
public sealed class SecretFileTests : IDisposable
{
    private readonly string _directory = System.IO.Directory.CreateTempSubdirectory("aiops-secret-").FullName;

    public void Dispose() => System.IO.Directory.Delete(_directory, recursive: true);

    private string Write(params string[] lines)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string Protect(string value)
        => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), DpapiSecretReader.Entropy, DataProtectionScope.LocalMachine));

    [Fact]
    public void Reads_a_protected_token()
        => Assert.Equal("sample-value", new DpapiSecretReader().Read(Write(DpapiSecretReader.Header, Protect("sample-value"))));

    [Fact]
    public void Refuses_a_plain_text_token_without_quoting_it()
    {
        var ex = Assert.Throws<SecretUnavailableException>(() => new DpapiSecretReader().Read(Write("plain-sample-value")));

        Assert.Contains("not accepted", ex.Message);
        Assert.DoesNotContain("plain-sample-value", ex.Message);
    }

    [Theory]
    [InlineData("not base64 !")]
    [InlineData("AAAA")]
    public void A_blob_that_does_not_decrypt_points_at_the_script(string blob)
        => Assert.Contains("Set-AiOpsSecret.ps1",
            Assert.Throws<SecretUnavailableException>(() => new DpapiSecretReader().Read(Write(DpapiSecretReader.Header, blob))).Message);

    [Theory]
    [InlineData("")]
    [InlineData("a\nb")]
    public void Unusable_content_is_refused(string value)
        => Assert.Throws<SecretUnavailableException>(() => new DpapiSecretReader().Read(Write(DpapiSecretReader.Header, Protect(value))));

    [Fact]
    public void A_missing_file_names_the_path()
        => Assert.Contains("missing.token",
            Assert.Throws<SecretUnavailableException>(() => new DpapiSecretReader().Read(Path.Combine(_directory, "missing.token"))).Message);

    [Fact]
    public async Task The_deploy_script_writes_what_the_service_reads_behind_a_protected_acl()
    {
        // Contract between two languages: header, entropy and scope live in both files.
        var target = Path.Combine(_directory, "new", "api.token");

        var (exitCode, output) = await StoreAsync(target);

        if (!Elevated)
        {
            Assert.Contains("elevated", output);
            return;
        }

        Assert.True(exitCode == 0, output);
        Assert.DoesNotContain("round-trip-sample", output);
        Assert.DoesNotContain("round-trip-sample", File.ReadAllText(target));
        Assert.Equal("round-trip-sample", new DpapiSecretReader().Read(target));

        AssertProtected(new FileInfo(target).GetAccessControl());
        AssertProtected(new DirectoryInfo(Path.GetDirectoryName(target)!).GetAccessControl());
    }

    [Theory]
    [InlineData("secrets")]
    [InlineData("secrets/below")]
    public async Task The_deploy_script_refuses_a_folder_that_ordinary_users_control(string folder)
    {
        // C:\ProgramData lets any user create AiOpsMcp\secrets before the administrator does.
        var open = System.IO.Directory.CreateDirectory(Path.Combine(_directory, "secrets"));
        var acl = open.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        open.SetAccessControl(acl);
        var target = Path.Combine(_directory, folder, "api.token");

        var (exitCode, output) = await StoreAsync(target);

        Assert.NotEqual(0, exitCode);
        Assert.Contains(Elevated ? "cannot hold secrets" : "elevated", output);
        Assert.False(File.Exists(target));
    }

    private static bool Elevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static void AssertProtected(FileSystemSecurity acl)
    {
        Assert.True(acl.AreAccessRulesProtected);
        var readers = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value).ToHashSet();
        Assert.Subset(new HashSet<string> { "S-1-5-18", "S-1-5-32-544", WindowsIdentity.GetCurrent().User!.Value }, readers);
    }

    private static async Task<(int ExitCode, string Output)> StoreAsync(string target)
    {
        var script = Path.Combine(RepoRoot(), "deploy", "Set-AiOpsSecret.ps1");
        var account = WindowsIdentity.GetCurrent().Name;
        // Written without the console's line wrapping, which would cut a message in two.
        var command = $"$t = ConvertTo-SecureString 'round-trip-sample' -AsPlainText -Force; "
            + $"try {{ & '{script}' -Path '{target}' -ServiceAccount '{account}' -Token $t }} catch {{ [Console]::Out.WriteLine($_.Exception.Message); exit 1 }}";
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
            start.ArgumentList.Add(argument);
        // A PowerShell 7 parent exports its module path, which breaks 5.1's own modules.
        start.Environment.Remove("PSModulePath");

        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout + await stderr);
    }
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AiOps.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }
}
