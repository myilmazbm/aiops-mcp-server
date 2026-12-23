using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Mcp.Http;
using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace AiOps.Mcp.Tools.Grafana;

/// <summary>Request and JSON helpers shared by the Grafana tools.</summary>
internal static partial class GrafanaApi
{
    public const int MaxErrorLength = 500;
    public const int MaxNameLength = 200;
    private const int MaxLabels = 30;

    public static GrafanaOptions RequireConfigured(IOptions<GrafanaOptions> options)
        => options.Value.Configured
            ? options.Value
            : throw new McpException("Grafana tools are not configured: set Grafana:Url and Grafana:TokenFile.");

    public static Task<JsonApiResult> GetAsync(IJsonApiClient client, GrafanaOptions options, string path, CancellationToken cancellationToken)
        => client.SendAsync(options, HttpMethod.Get, path, body: null, authenticate: true, cancellationToken);

    /// <summary>Turns a failed call into a message that says what to do about it.</summary>
    public static string Describe(JsonApiResult reply)
    {
        var text = reply.Error ?? "Grafana gave no reason.";
        // Grafana wraps the reason in JSON ("message", or "error" per query), and the client
        // hands over only the first part of the body, so it cannot be parsed as a document.
        if (ReasonPattern().Match(text) is { Success: true } reason)
            text = $"HTTP {(int?)reply.HttpStatus}: {Unescape(reason.Groups[1].Value)}";
        else if (text.Contains("""{"results":""", StringComparison.Ordinal))
            text = $"HTTP {(int?)reply.HttpStatus}: a query of the request failed, but the reason was cut off."; // the rest is data of another query

        text = TextUtil.Truncate(Credential().Replace(text, "***"), MaxErrorLength);
        return reply.HttpStatus switch
        {
            HttpStatusCode.Unauthorized => $"Grafana rejected the API token ({text}). It may be expired or revoked.",
            HttpStatusCode.Forbidden => $"The Grafana service account is not permitted to do this ({text}).",
            _ => text,
        };
    }

    private static string Unescape(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string>($"\"{json}\"") ?? json;
        }
        catch (JsonException)
        {
            return json; // cut in the middle of an escape sequence
        }
    }

    [GeneratedRegex("""
        "(?:error|message)"\s*:\s*"((?:[^"\\]|\\.)+)
        """, RegexOptions.CultureInvariant)]
    private static partial Regex ReasonPattern();

    /// <summary>
    /// A Grafana token (glsa_... or the older base64 key) or a Bearer header, also when cut short or
    /// JSON-escaped. The client removes the token only in the exact form in which it was sent.
    /// </summary>
    [GeneratedRegex(@"(?:(?i:Bearer)\s+|glsa_|eyJ)(?:[A-Za-z0-9_+/=.~-]|\\/|\\u[0-9A-Fa-f]{0,4})+", RegexOptions.CultureInvariant)]
    private static partial Regex Credential();

    /// <summary>Caller text for a log line: with a line break in it the caller could forge a second entry.</summary>
    public static string? ForLog(string? text)
        => text is null ? null : string.Concat(TextUtil.Truncate(text, MaxNameLength).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));

    public static JsonElement? Prop(this JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value
            : null;

    public static string? Str(this JsonElement element, string name) => element.Prop(name)?.Text();

    /// <summary>A scalar as text; null for objects and arrays.</summary>
    public static string? Text(this JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null,
    };

    public static bool Flag(this JsonElement element, string name) => element.Prop(name)?.ValueKind == JsonValueKind.True;

    public static IEnumerable<JsonElement> Items(this JsonElement element, string name)
        => element.Prop(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    /// <summary>The labels of a series or alert, without Grafana's internal ones.</summary>
    public static Dictionary<string, string> Labels(this JsonElement element, string name, ref bool truncated)
        => element.Prop(name) is { ValueKind: JsonValueKind.Object } labels
            ? Labels(labels.EnumerateObject().Where(l => !l.Name.StartsWith("__", StringComparison.Ordinal)).Select(l => (l.Name, l.Value)), ref truncated)
            : [];

    /// <summary>Label sets come from monitored systems, so their number and length are not ours to trust; names included.</summary>
    public static Dictionary<string, string> Labels(IEnumerable<(string Name, JsonElement Value)> labels, ref bool truncated)
    {
        var all = labels.ToList();
        truncated |= all.Count > MaxLabels || all.Exists(l => l.Name.Length > MaxNameLength);
        return all.Take(MaxLabels)
            .DistinctBy(l => TextUtil.Truncate(l.Name, MaxNameLength), StringComparer.Ordinal)
            .ToDictionary(l => TextUtil.Truncate(l.Name, MaxNameLength), l => TextUtil.Truncate(l.Value.Text() ?? "", MaxNameLength), StringComparer.Ordinal);
    }
}
