namespace AiOps.Mcp.ApiTests;

/// <summary>
/// The servers under test are named by environment variables, set in
/// .github/workflows/monitoring-apis.yml. Without them the tests are skipped.
/// </summary>
internal static class ApiTestEnvironment
{
    /// <summary>Set where the servers must be there: a misspelt variable then fails instead of skipping everything.</summary>
    private const string RequiredVariable = "AIOPS_API_TESTS_REQUIRED";

    /// <summary>The values in the order of the names, or null when the tests are to be skipped.</summary>
    public static IReadOnlyList<string>? Read(params string[] names)
    {
        var missing = names.Where(name => Value(name) is null).ToList();
        if (missing.Count == 0)
            return names.Select(name => Value(name)!).ToList();
        if (missing.Count == names.Length && !string.Equals(Value(RequiredVariable), "true", StringComparison.OrdinalIgnoreCase))
            return null;
        throw new InvalidOperationException($"Environment variables not set: {string.Join(", ", missing)}.");
    }

    /// <summary>
    /// The fixtures create users, silences and problems. That is only acceptable on a server
    /// started for the tests, so any other address is refused and there is no way around it.
    /// </summary>
    public static Uri Loopback(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsLoopback
            ? uri
            : throw new InvalidOperationException($"'{address}' is not a loopback address. These tests would change a real server.");

    public static string RepositoryFile(params string[] path)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "AiOps.slnx")))
            folder = folder.Parent;
        return Path.Combine([folder?.FullName ?? throw new InvalidOperationException("AiOps.slnx not found above the test output."), .. path]);
    }

    private static string? Value(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
