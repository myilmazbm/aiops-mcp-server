using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Secrets;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Tools.Zabbix;

/// <summary>
/// The API methods this server can call. An enum rather than a string so that no caller text
/// can become a method name. This is not the security boundary: that is the role of the
/// Zabbix user behind the token, which must allow these methods and nothing else.
/// </summary>
public enum ZabbixMethod
{
    EventGet,
    HistoryGet,
    HostGet,
    HostGroupGet,
    ItemGet,
    ProblemGet,
    TrendGet,
    TriggerGet,
}

public sealed record ZabbixResponse
{
    public required ServerCallStatus Status { get; init; }

    /// <summary>Safe to return to a client: never contains the token.</summary>
    public string? Error { get; init; }

    public JsonElement Result { get; init; }

    public bool Ok => Status == ServerCallStatus.Ok;

    public IEnumerable<JsonElement> Rows => Result.ValueKind == JsonValueKind.Array ? Result.EnumerateArray() : [];
}

/// <summary>JSON-RPC access to one Zabbix frontend, 6.0 LTS and later.</summary>
public sealed partial class ZabbixApi(IJsonApiClient client, ISecretReader secrets, IOptions<ZabbixOptions> options)
{
    private const string Endpoint = "api_jsonrpc.php";
    private const string VersionMethod = "apiinfo.version";
    private const int MaxErrorLength = 300;

    private static readonly Version MinimumVersion = new(6, 0);
    /// <summary>The Authorization header exists since 6.4; the "auth" body property before it was removed in 7.2.</summary>
    private static readonly Version HeaderAuthentication = new(6, 4);

    private readonly ConcurrentDictionary<string, Version> _versions = new(StringComparer.Ordinal);

    public static string WireName(ZabbixMethod method) => method switch
    {
        ZabbixMethod.EventGet => "event.get",
        ZabbixMethod.HistoryGet => "history.get",
        ZabbixMethod.HostGet => "host.get",
        ZabbixMethod.HostGroupGet => "hostgroup.get",
        ZabbixMethod.ItemGet => "item.get",
        ZabbixMethod.ProblemGet => "problem.get",
        ZabbixMethod.TrendGet => "trend.get",
        ZabbixMethod.TriggerGet => "trigger.get",
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    /// <summary>
    /// Calls one method. The parameters are built from the server's version because names moved
    /// between releases and newer ones reject what they do not know. Null values are dropped,
    /// so an optional filter can be written in place.
    /// </summary>
    public async Task<ZabbixResponse> CallAsync(
        ZabbixMethod method, Func<Version, Dictionary<string, object?>> parameters, CancellationToken cancellationToken)
    {
        var zabbix = options.Value;
        var url = zabbix.Url ?? "";
        if (!_versions.TryGetValue(url, out var version))
        {
            // Must go out without a token: before 8.0 Zabbix refuses this method when it is authenticated.
            var answer = await SendAsync(zabbix, VersionMethod, Array.Empty<object>(), bodyToken: null, authenticate: false, cancellationToken).ConfigureAwait(false);
            if (!answer.Ok)
                return answer;
            version = ParseVersion(answer.Result);
            if (version is null)
                return Fail("The answer to apiinfo.version is not a Zabbix version; check Zabbix:Url.");
            if (version < MinimumVersion)
                return Fail($"Zabbix {version} is not supported; 6.0 or later is required.");
            _versions[url] = version;
        }

        string? bodyToken = null;
        var useHeader = version >= HeaderAuthentication;
        if (!useHeader)
        {
            if (string.IsNullOrWhiteSpace(zabbix.TokenFile))
                return Fail("TokenFile is not configured.");
            try
            {
                bodyToken = secrets.Read(zabbix.TokenFile);
            }
            catch (SecretUnavailableException ex)
            {
                return Fail(ex.Message);
            }
        }

        var sent = parameters(version).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value);
        var response = await SendAsync(zabbix, WireName(method), sent, bodyToken, useHeader, cancellationToken).ConfigureAwait(false);

        // A frontend upgraded while this service runs answers with errors until the version is
        // read again.
        if (response.Status == ServerCallStatus.Error)
            _versions.TryRemove(url, out _);
        return response;
    }

    private async Task<ZabbixResponse> SendAsync(
        ZabbixOptions zabbix, string method, object parameters, string? bodyToken, bool authenticate, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters, ["id"] = 1 };
        if (bodyToken is not null)
            body["auth"] = bodyToken;

        var answer = await client.SendAsync(zabbix, HttpMethod.Post, Endpoint, body, authenticate, cancellationToken).ConfigureAwait(false);
        if (answer.Status != ServerCallStatus.Ok)
        {
            // The client redacts only a token it attached itself. An error page that echoes the
            // request could carry this one, possibly cut in half, so its text is not passed on.
            var error = bodyToken is not null && answer.HttpStatus is { } code
                ? string.Create(CultureInfo.InvariantCulture, $"The Zabbix frontend answered with HTTP {(int)code}.")
                : answer.Error;
            return new ZabbixResponse { Status = answer.Status, Error = error };
        }

        if (answer.Json.ValueKind == JsonValueKind.Object)
        {
            // JSON-RPC reports failures with HTTP 200.
            if (answer.Json.TryGetProperty("error", out var rpcError))
                return Fail(Describe(rpcError, zabbix));
            if (answer.Json.TryGetProperty("result", out var result))
                return new ZabbixResponse { Status = ServerCallStatus.Ok, Result = result };
        }

        return Fail("The endpoint did not answer with JSON-RPC; check Zabbix:Url.");
    }

    private string Describe(JsonElement error, ZabbixOptions zabbix)
    {
        var text = $"{error.Text("message", int.MaxValue)} {error.Text("data", int.MaxValue)}".Trim();
        try
        {
            if (!string.IsNullOrWhiteSpace(zabbix.TokenFile) && secrets.Read(zabbix.TokenFile) is { Length: > 0 } token)
                text = text.Replace(token, "***", StringComparison.Ordinal);
        }
        catch (SecretUnavailableException)
        {
            // Without a readable token there was none in the request to echo.
        }

        return "Zabbix API: " + TextUtil.Truncate(text.Length == 0 ? "unspecified error" : text, MaxErrorLength);
    }

    /// <summary>"7.0.5", "8.0.0rc1": only major.minor decides what the API looks like.</summary>
    private static Version? ParseVersion(JsonElement result)
        => result.ValueKind == JsonValueKind.String && VersionPattern().Match(result.GetString()!) is { Success: true } match
            && Version.TryParse(match.Value, out var version)
            ? version
            : null;

    [GeneratedRegex(@"^[0-9]{1,4}\.[0-9]{1,4}", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    private static ZabbixResponse Fail(string error) => new() { Status = ServerCallStatus.Error, Error = error };
}
