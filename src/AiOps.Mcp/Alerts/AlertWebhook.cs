using System.Text;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Http;
using AiOps.Mcp.Tools.Grafana;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Alerts;

/// <summary>What the alert webhooks have in common: who may post, how much, and that every refusal is logged.</summary>
internal static class AlertWebhook
{
    /// <summary>
    /// Maps the endpoint of SCOM, and those of other sources only when their tools are offered:
    /// an LLM that gets a Zabbix alert without the Zabbix tools could not go on, and an endpoint
    /// without authentication should not exist unused. Returns the mapped paths.
    /// </summary>
    public static IReadOnlyList<string> MapAlertWebhooks(this IEndpointRouteBuilder app)
    {
        var paths = new List<string>();
        Map("/webhooks/scom", ScomWebhookHandler.HandleAsync);
        if (app.ServiceProvider.GetRequiredService<IOptions<ZabbixOptions>>().Value.Configured)
            Map("/webhooks/zabbix", ZabbixWebhookHandler.HandleAsync);
        if (app.ServiceProvider.GetRequiredService<IOptions<GrafanaOptions>>().Value.Configured)
            Map("/webhooks/grafana", GrafanaWebhookHandler.HandleAsync);
        return paths;

        void Map(string path, Delegate handler)
        {
            app.MapPost(path, handler);
            paths.Add(path);
        }
    }

    /// <summary>
    /// Runs <paramref name="accept"/> on the parsed body. Its error text goes to the sender and to
    /// the log, so it must never quote the body. <paramref name="jsonOnly"/> keeps out web pages that
    /// post through the browser of somebody whose address is allowed: a browser sends text without
    /// asking, but for JSON it needs a permission this server does not give.
    /// </summary>
    public static async Task<IResult> HandleAsync(
        HttpContext context,
        AlertsOptions options,
        ILoggerFactory loggerFactory,
        string source,
        bool jsonOnly,
        Func<JsonElement, ILogger, string, (IResult? Result, string? Error)> accept)
    {
        var logger = loggerFactory.CreateLogger("AiOps.Mcp.Alerts.Webhook");

        var remoteIp = ClientAddress.Of(context.Connection.RemoteIpAddress);
        var sender = remoteIp ?? "(unknown)";
        if (!ClientAddress.IsAllowed(remoteIp, options.AllowedSourceIps))
        {
            logger.LogWarning("Rejected {Source} webhook from disallowed source {RemoteIp}", source, sender);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (jsonOnly && !context.Request.HasJsonContentType())
        {
            logger.LogWarning("Rejected {Source} webhook from {RemoteIp}: Content-Type is not application/json", source, sender);
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        var body = context.Request.ContentLength > options.MaxBodyBytes
            ? null
            : await ReadCappedAsync(context.Request.Body, options.MaxBodyBytes, context.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            logger.LogWarning("Rejected {Source} webhook from {RemoteIp}: larger than Alerts:MaxBodyBytes ({MaxBodyBytes})",
                source, sender, options.MaxBodyBytes);
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        IResult? result = null;
        string? error;
        try
        {
            // Decoded first on purpose: a channel script on Windows PowerShell 5.1 posts Latin-1, and
            // an alert with a replacement character in it is better than a lost one. Files it writes
            // as UTF-8 start with a byte order mark, which the parser does not accept.
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(body).TrimStart('\uFEFF'));
            (result, error) = accept(document.RootElement, logger, sender);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: half of a surrogate pair ("\ud800"), which the parser lets
            // through and reading the string does not.
            error = "Body is not valid JSON.";
        }

        if (result is not null)
            return result;

        logger.LogWarning("Rejected {Source} webhook from {RemoteIp}: {Error}", source, sender, error);
        return Results.BadRequest(new { error });
    }

    public static void LogAccepted(ILogger logger, string source, MonitoringAlert alert, string sender)
        => logger.LogInformation(
            "Accepted {Source} alert {AlertId} ({Name}) severity={Severity} server={Server} from {RemoteIp}",
            source, alert.AlertId, alert.Name, alert.Severity, alert.Server, sender);

    /// <summary>Reads at most maxBytes; returns null when the stream has more (Content-Length can lie).</summary>
    private static async Task<byte[]?> ReadCappedAsync(Stream body, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return buffer.ToArray();

            if (buffer.Length + read > maxBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }
    }
}
