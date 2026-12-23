using AiOps.Mcp.Http;
using AiOps.Mcp.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiOps.Mcp.ApiTests;

/// <summary>Stands in for the DPAPI file, which only exists on Windows: TokenFile names an environment variable instead.</summary>
internal sealed class EnvironmentSecretReader : ISecretReader
{
    public string Read(string path)
        => Environment.GetEnvironmentVariable(path) is { Length: > 0 } value
            ? value
            : throw new SecretUnavailableException($"Environment variable {path} is not set.");
}

/// <summary>The product's HTTP client, registered the way Program.cs does it.</summary>
internal sealed class MonitoringClient : IDisposable
{
    private readonly ServiceProvider _services;

    public MonitoringClient()
    {
        var services = new ServiceCollection();
        services.AddHttpClient(JsonApiClient.HttpClientName, client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = JsonApiClient.MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        _services = services.BuildServiceProvider();
        Api = new JsonApiClient(_services.GetRequiredService<IHttpClientFactory>(), Secrets, NullLogger<JsonApiClient>.Instance);
    }

    public ISecretReader Secrets { get; } = new EnvironmentSecretReader();

    public IJsonApiClient Api { get; }

    /// <summary>Hands a token to the product under the name its options carry.</summary>
    public static void SetToken(string variable, string token)
    {
        ToolResult.Hide(token);
        Environment.SetEnvironmentVariable(variable, token);
    }

    public void Dispose() => _services.Dispose();
}
