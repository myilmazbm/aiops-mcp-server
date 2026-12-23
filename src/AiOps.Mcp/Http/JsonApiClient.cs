using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Secrets;

namespace AiOps.Mcp.Http;

/// <summary>Connection settings shared by the token-authenticated monitoring APIs (Zabbix, Grafana).</summary>
public abstract class JsonApiOptions
{
    /// <summary>Root URL. Empty disables the integration and hides its tools.</summary>
    public string? Url { get; set; }

    /// <summary>Path of the DPAPI-protected token file written by deploy/Set-AiOpsSecret.ps1. Never the token itself.</summary>
    public string? TokenFile { get; set; }

    /// <summary>
    /// http:// sends the token in clear text on every request, so it has to be asked for. Meant
    /// for labs. For an internal CA, trust the CA on the MCP host instead of using this.
    /// </summary>
    public bool AllowInsecureHttp { get; set; }

    public int TimeoutSeconds { get => _timeoutSeconds; set => _timeoutSeconds = Math.Clamp(value, 1, 300); }
    private int _timeoutSeconds = 30;

    public bool Configured => !string.IsNullOrWhiteSpace(Url);
}

public sealed record JsonApiResult
{
    public required ServerCallStatus Status { get; init; }

    /// <summary>Safe to return to a client: never contains the token.</summary>
    public string? Error { get; init; }

    public HttpStatusCode? HttpStatus { get; init; }

    /// <summary>Parsed body; present only when Status is Ok. Detached from any pooled buffer.</summary>
    public JsonElement Json { get; init; }
}

public interface IJsonApiClient
{
    /// <summary>
    /// Sends one request. <paramref name="relativePath"/> is appended to the configured root
    /// (which may itself have a path, e.g. https://host/zabbix). Transport failures and non-2xx
    /// answers come back as a result, not as an exception; only caller cancellation throws.
    /// </summary>
    Task<JsonApiResult> SendAsync(
        JsonApiOptions options, HttpMethod method, string relativePath, object? body,
        bool authenticate, CancellationToken cancellationToken);
}

public sealed class JsonApiClient(
    IHttpClientFactory httpClientFactory, ISecretReader secrets, ILogger<JsonApiClient> logger) : IJsonApiClient
{
    public const string HttpClientName = "monitoring-api";
    public const int MaxResponseBytes = 32 * 1024 * 1024;
    private const int MaxErrorBodyLength = 300;
    private const int MaxRedactedLength = 64 * 1024;

    public async Task<JsonApiResult> SendAsync(
        JsonApiOptions options, HttpMethod method, string relativePath, object? body,
        bool authenticate, CancellationToken cancellationToken)
    {
        if (!TryBuildUri(options, relativePath, out var uri, out var configError))
            return Fail(ServerCallStatus.Error, configError);

        string? token = null;
        if (authenticate)
        {
            if (string.IsNullOrWhiteSpace(options.TokenFile))
                return Fail(ServerCallStatus.Error, "TokenFile is not configured.");
            try
            {
                token = secrets.Read(options.TokenFile);
            }
            catch (SecretUnavailableException ex)
            {
                return Fail(ServerCallStatus.Error, ex.Message);
            }
        }

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");

        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        JsonApiResult result;
        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            result = await ReadAsync(response, token, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result = Fail(ServerCallStatus.Unreachable, $"No response within {options.TimeoutSeconds} s");
        }
        catch (HttpRequestException ex)
        {
            result = Fail(ServerCallStatus.Unreachable, Redact(Innermost(ex).Message, token));
        }

        // Path only: a query string can carry names the caller asked about, and it is long.
        logger.LogInformation("API call {Method} {Host}{Path}: {Status} {HttpStatus} in {ElapsedMs} ms",
            method.Method, uri.Authority, uri.AbsolutePath, result.Status, (int?)result.HttpStatus, stopwatch.ElapsedMilliseconds);
        return result;
    }

    private static async Task<JsonApiResult> ReadAsync(HttpResponseMessage response, string? token, CancellationToken cancellationToken)
    {
        // JSON is UTF-8. ReadAsStringAsync would throw on a charset that .NET does not know, and
        // "utf8" is one. The body is already in memory here, bounded by the client.
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), Encoding.UTF8);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Redacted before it is cut: a token lying across the cut would no longer match and
            // leak in part. The first cut only bounds the work on a body of up to 32 MB.
            var redacted = Redact(TextUtil.Truncate(text, MaxRedactedLength), token);
            return Fail(ServerCallStatus.Error,
                $"HTTP {(int)response.StatusCode}: {TextUtil.Truncate(redacted, MaxErrorBodyLength)}", response.StatusCode);
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return new JsonApiResult { Status = ServerCallStatus.Ok, HttpStatus = response.StatusCode, Json = document.RootElement.Clone() };
        }
        catch (JsonException)
        {
            // Typically a login or proxy page answered with 200.
            return Fail(ServerCallStatus.Error, "The endpoint did not answer with JSON; check the configured URL.", response.StatusCode);
        }
    }

    internal static bool TryBuildUri(JsonApiOptions options, string relativePath, out Uri uri, out string error)
    {
        uri = null!;
        error = "";
        if (!Uri.TryCreate(options.Url?.TrimEnd('/') + "/", UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttps && root.Scheme != Uri.UriSchemeHttp))
        {
            error = "Url is not an absolute http(s) URL.";
            return false;
        }

        if (root.UserInfo.Length > 0 || root.Query.Length > 0)
        {
            error = "Url must not contain credentials or a query string.";
            return false;
        }

        if (root.Scheme == Uri.UriSchemeHttp && !options.AllowInsecureHttp)
        {
            error = "Url uses http://, which would send the API token in clear text. Use https://, or set AllowInsecureHttp to true for a lab.";
            return false;
        }

        // Concatenated, not combined: Uri resolution would let a path starting with '/' or
        // '//host' leave the configured root, and the token would follow it.
        if (!Uri.TryCreate(root.AbsoluteUri + relativePath.TrimStart('/'), UriKind.Absolute, out var built)
            || built.Authority != root.Authority
            || !built.AbsolutePath.StartsWith(root.AbsolutePath, StringComparison.Ordinal))
        {
            error = "The request path leaves the configured root URL.";
            return false;
        }

        uri = built;
        return true;
    }

    /// <summary>Removes the token, also where the server wrote some of its characters as JSON escapes.</summary>
    private static string Redact(string text, string? token)
        => string.IsNullOrEmpty(token)
            ? text
            : Regex.Replace(text, string.Concat(token.Select(c => $@"(?:\\?{Regex.Escape(c.ToString())}|\\u(?i:{(int)c:x4}))")),
                "***", RegexOptions.CultureInvariant);

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null)
            ex = ex.InnerException;
        return ex;
    }

    private static JsonApiResult Fail(ServerCallStatus status, string error, HttpStatusCode? httpStatus = null)
        => new() { Status = status, Error = error, HttpStatus = httpStatus };
}
