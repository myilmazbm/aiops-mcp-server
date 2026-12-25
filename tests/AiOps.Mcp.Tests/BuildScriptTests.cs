namespace AiOps.Mcp.Tests;

/// <summary>Runs build.ps1 with a stand-in for dotnet that reads the output folder as MSBuild does.</summary>
public sealed class BuildScriptTests : IDisposable
{
    private readonly string _sandbox = System.IO.Directory.CreateTempSubdirectory("aiops-build-").FullName;

    public void Dispose() => System.IO.Directory.Delete(_sandbox, recursive: true);

    [Theory]
    [InlineData("artifacts")]
    // Unescaped, MSBuild takes the apostrophe and "%27" for quoting, and splits at the other two.
    [InlineData("O'Brien; 100%27, [x]")]
    // Windows leaves the dot out, so the paths of the files are shorter than the one given.
    [InlineData("artifacts.")]
    public async Task The_package_is_built_in_the_given_folder(string folder)
    {
        var (exitCode, output, errors) = await WindowsPowerShellProcess.RunAsync(
            $$"""
            $ErrorActionPreference = 'Stop'
            function dotnet {
                $folder = $args[[array]::IndexOf($args, '-o') + 1]
                if ($folder -match "[';,]") { throw "MSBuild cannot use '$folder'" }
                $folder = [regex]::Replace($folder, '%([0-9A-Fa-f]{2})', { param($m) [string][char][convert]::ToInt32($m.Groups[1].Value, 16) })
                $null = [System.IO.Directory]::CreateDirectory($folder)
                [System.IO.File]::WriteAllText("$folder\AiOps.Mcp.exe", '')
                $global:LASTEXITCODE = 0
            }
            & '{{RepoFile("build.ps1")}}' -Version test -SkipTests -OutputDir '{{Path.Combine(_sandbox, folder).Replace("'", "''")}}' *> $null
            """);

        Assert.True(exitCode == 0 && errors.Length == 0, output + errors);
        using var package = System.IO.Compression.ZipFile.OpenRead(Path.Combine(_sandbox, folder, "AiOpsMcp-test.zip"));
        Assert.Contains(package.Entries, e => e.FullName == "publish/AiOps.Mcp.exe");
        Assert.Contains(package.Entries, e => e.FullName == "deploy/Install-AiOpsMcp.ps1");
    }

    [Fact]
    public async Task The_repository_is_never_the_output_folder()
        // Its deploy folder would be deleted. Reached through a junction, only its content tells.
        => Assert.Equal("refused, deploy is still there", (await WindowsPowerShellProcess.RunAsync(
            $$"""
            $null = New-Item -ItemType Directory '{{_sandbox}}\repo\src\AiOps.Mcp', '{{_sandbox}}\repo\tests\AiOps.Mcp.Tests', '{{_sandbox}}\repo\deploy'
            Copy-Item '{{RepoFile("build.ps1")}}' '{{_sandbox}}\repo'
            $null = New-Item -ItemType Junction '{{_sandbox}}\link' -Value '{{_sandbox}}\repo'
            function dotnet { $global:LASTEXITCODE = 1 }
            try { & '{{_sandbox}}\repo\build.ps1' -Version test -SkipTests -OutputDir '{{_sandbox}}\link' *> $null; $answer = 'built' }
            catch { $answer = if ($_ -match 'is the repository root') { 'refused' } else { "$_" } }
            [System.IO.Directory]::Delete('{{_sandbox}}\link')
            "$answer, deploy is $(if (Test-Path '{{_sandbox}}\repo\deploy') { 'still there' } else { 'gone' })"
            """)).Output.TrimEnd());

    private static string RepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
            dir = dir.Parent;
        return Path.GetFullPath(Path.Combine(dir?.FullName ?? throw new FileNotFoundException(relativePath), relativePath));
    }
}
