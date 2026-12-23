using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Alerts;

/// <summary>
/// POST /webhooks/scom. The orchestration itself lives in a separate service (fed via the
/// forwarder).
/// </summary>
public static class ScomWebhookHandler
{
    public static Task<IResult> HandleAsync(
        HttpContext context,
        AlertQueue queue,
        IOptions<AlertsOptions> optionsAccessor,
        ILoggerFactory loggerFactory)
        // Any content type: channel scripts in use may not set one.
        => AlertWebhook.HandleAsync(context, optionsAccessor.Value, loggerFactory, "SCOM", jsonOnly: false, (payload, logger, sender) =>
        {
            var (alert, error) = ScomAlertNormalizer.Normalize(payload, DateTimeOffset.UtcNow);
            if (alert is null)
                return (null, error);

            queue.Enqueue(alert);
            AlertWebhook.LogAccepted(logger, "SCOM", alert, sender);
            return (Results.Accepted(value: new { alertId = alert.AlertId }), null);
        });
}
