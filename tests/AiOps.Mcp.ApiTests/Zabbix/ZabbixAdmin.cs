using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiOps.Mcp.ApiTests.Zabbix;

/// <summary>
/// Administrator access for the set-up only. The tests see nothing but the restricted account,
/// and this shares no code with the client under test.
/// </summary>
internal sealed partial class ZabbixAdmin(Uri root) : IDisposable
{
    // Public default of every new Zabbix database, not a credential of anybody.
    private const string DefaultUser = "Admin";
    private const string DefaultPassword = "zabbix";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string? _session;

    public Version Version { get; private set; } = new();

    public string FullVersion { get; private set; } = "";

    public async Task SignInAsync()
    {
        FullVersion = (await CallAsync("apiinfo.version", Array.Empty<object>(), signedIn: false)).GetString() ?? "";
        Version = Version.Parse(MajorMinor().Match(FullVersion).Value);
        _session = (await CallAsync("user.login", new { username = DefaultUser, password = DefaultPassword }, signedIn: false)).GetString();
        ToolResult.Hide(_session!);
    }

    public Task<JsonElement> CallAsync(string method, object parameters) => CallAsync(method, parameters, signedIn: true);

    /// <summary>For the *.create methods, which return the new ids in the order of the objects.</summary>
    public async Task<string> CreateAsync(string method, string idName, object parameters)
        => (await CallAsync(method, parameters)).GetProperty(idName)[0].GetString()!;

    public void Dispose() => _http.Dispose();

    private async Task<JsonElement> CallAsync(string method, object parameters, bool signedIn)
    {
        var body = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters, ["id"] = 1 };
        var headerKnown = Version >= new Version(6, 4);
        if (signedIn && !headerKnown)
            body["auth"] = _session;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api_jsonrpc.php"));
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (signedIn && headerKnown)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session);

        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{method}: HTTP {(int)response.StatusCode} {TextUtil.Truncate(text, 500)}");

        using var answer = JsonDocument.Parse(text);
        return answer.RootElement.TryGetProperty("result", out var result)
            ? result.Clone()
            : throw new InvalidOperationException($"{method}: {TextUtil.Truncate(ToolResult.Masked(text), 1000)}");
    }

    [GeneratedRegex(@"^[0-9]{1,4}\.[0-9]{1,4}", RegexOptions.CultureInvariant)]
    private static partial Regex MajorMinor();
}
