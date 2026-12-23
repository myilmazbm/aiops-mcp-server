using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AiOps.Mcp.ApiTests.Grafana;

/// <summary>
/// Administrator access for the set-up only. The tests see nothing but the service account, and
/// this shares no code with the client under test.
/// </summary>
internal sealed class GrafanaAdmin : IDisposable
{
    private readonly HttpClient _http;

    public GrafanaAdmin(Uri root, string password)
    {
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = root, Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{password}")));
    }

    public Task<JsonElement> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);

    public Task<JsonElement> PostAsync(string path, object body) => SendAsync(HttpMethod.Post, path, body);

    public async Task<HttpStatusCode> StatusOfAsync(string url)
    {
        using var response = await _http.GetAsync(new Uri(url));
        return response.StatusCode;
    }

    public void Dispose() => _http.Dispose();

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{method} {path}: HTTP {(int)response.StatusCode} {TextUtil.Truncate(ToolResult.Masked(text), 1000)}");
        using var answer = JsonDocument.Parse(text);
        return answer.RootElement.Clone();
    }
}
