using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AiOps.Mcp.ApiTests;

/// <summary>Results as text, for searching them and for the message of a failed check.</summary>
internal static class ToolResult
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ConcurrentDictionary<string, byte> Secrets = new(StringComparer.Ordinal);

    /// <summary>The log of a public repository is public, and so is every message of a failed check.</summary>
    public static void Hide(string secret) => Secrets.TryAdd(secret, 0);

    public static string Text(object? result)
        => Masked(result as string ?? JsonSerializer.Serialize(result, result?.GetType() ?? typeof(object), Json));

    public static string Masked(string text)
        => Secrets.Keys.Aggregate(text, (current, secret) => current.Replace(secret, "***", StringComparison.Ordinal));
}

/// <summary>
/// Assertions that print the whole result. Nobody can look at the server after a run, so the
/// message is all there is to work with.
/// </summary>
internal static class Check
{
    public static void That(bool condition, object? result, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        if (!condition)
            Assert.Fail($"Expected: {ToolResult.Masked(what)}\n{ToolResult.Text(result)}");
    }

    public static void Equal<T>(T expected, T actual, object? result, [CallerArgumentExpression(nameof(actual))] string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            Assert.Fail($"{what}: expected {ToolResult.Text(expected)}, got {ToolResult.Text(actual)}\n{ToolResult.Text(result)}");
    }

    /// <summary>Not an overload of Equal: the compiler prefers the generic one, which compares lists by reference.</summary>
    public static void List(IEnumerable<string> expected, IEnumerable<string> actual, object? result, [CallerArgumentExpression(nameof(actual))] string what = "")
        => Equal(string.Join(" | ", expected), string.Join(" | ", actual), result, what);

    public static void Near(double expected, double? actual, object? result, [CallerArgumentExpression(nameof(actual))] string what = "")
    {
        if (actual is null || Math.Abs(expected - actual.Value) > 0.001)
            Assert.Fail($"{what}: expected {expected}, got {ToolResult.Text(actual)}\n{ToolResult.Text(result)}");
    }

    /// <summary>The one element that fits.</summary>
    public static T One<T>(IEnumerable<T> rows, Func<T, bool> fits, object? result, [CallerArgumentExpression(nameof(fits))] string what = "")
    {
        var found = rows.Where(fits).ToList();
        if (found.Count != 1)
            Assert.Fail($"Expected one row with {what}, found {found.Count}\n{ToolResult.Text(result)}");
        return found[0];
    }
}
