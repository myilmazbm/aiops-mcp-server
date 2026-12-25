using System.Net.Http.Json;
using System.Text.Json;
using AiOps.Contracts;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Alerts;

/// <summary>
/// Drains the alert queue and POSTs each alert to the separate orchestrator service.
/// Transient failures retry a few times; a permanently failing alert is logged and
/// dropped so the queue keeps moving.
/// </summary>
public sealed class AlertForwarderService(
    AlertQueue queue,
    IHttpClientFactory httpClientFactory,
    IOptions<AlertsOptions> options,
    ILogger<AlertForwarderService> logger) : BackgroundService
{
    public const string HttpClientName = "alert-forwarder";

    /// <summary>Part of the contract with the orchestrator, see deploy/README.md section 12.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(15);

    private readonly AlertsOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(_options.ForwardUrl))
        {
            logger.LogWarning("Alerts:ForwardUrl is not configured; incoming alerts are accepted and logged only");
            // Still drain so the queue never fills with unforwardable alerts.
            await foreach (var alert in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                logger.LogInformation("Alert {AlertId} ({Name}) accepted; no forwarder configured", alert.AlertId, alert.Name);
            return;
        }

        var inHand = 0;
        try
        {
            await foreach (var alert in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                inHand = 1;
                if (!await TryForwardAsync(alert, stoppingToken).ConfigureAwait(false))
                {
                    queue.Forget(alert);
                    logger.LogError("Alert {AlertId} ({Name}) from {Source} given up: the orchestrator did not confirm it in {Attempts} attempts",
                        alert.AlertId, alert.Name, alert.Source ?? "scom", _options.ForwardAttempts);
                }

                inHand = 0;
            }
        }
        finally
        {
            // Only reached when the service stops, and the queue does not outlive it.
            var lost = inHand + queue.WaitingCount;
            if (lost > 0)
                logger.LogWarning("Service stops with {Count} accepted alerts that the orchestrator has not confirmed; they are not kept", lost);
        }
    }

    internal async Task<bool> TryForwardAsync(MonitoringAlert alert, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= Math.Max(1, _options.ForwardAttempts); attempt++)
        {
            try
            {
                using var client = httpClientFactory.CreateClient(HttpClientName);
                using var response = await client.PostAsJsonAsync(_options.ForwardUrl, alert, JsonSerializerOptions.Web, cancellationToken)
                    .ConfigureAwait(false);

                // The client follows a 301, 302 or 303 with a GET, which has no body: a page that answers
                // it with 200 has not seen the alert. 307 and 308 repeat the POST.
                if (response.RequestMessage is { RequestUri: { } address } sent && sent.Method == HttpMethod.Get)
                {
                    // Not as the address to enter: it is where the GETs ended, possibly a sign-in page.
                    // The query is left out because such a page is given its parameters there.
                    logger.LogWarning(
                        "Forwarding alert {AlertId} attempt {Attempt} was answered with a redirect, which leads to {Address} without the alert; Alerts:ForwardUrl must be the address that takes the alert and answers with 2xx itself",
                        alert.AlertId, attempt, $"{address.Scheme}://{address.Authority}{address.AbsolutePath}");
                }
                else if (response.IsSuccessStatusCode)
                {
                    return true;
                }
                else
                {
                    logger.LogWarning("Forwarding alert {AlertId} attempt {Attempt} got HTTP {Status}",
                        alert.AlertId, attempt, (int)response.StatusCode);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning(
                    "Forwarding alert {AlertId} attempt {Attempt}: no answer within {Seconds} s; the orchestrator may have received it",
                    alert.AlertId, attempt, AnswerTimeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Forwarding alert {AlertId} attempt {Attempt} failed", alert.AlertId, attempt);
            }

            if (attempt < _options.ForwardAttempts)
            {
                // Clamp: a negative/overflowing configured delay would make Task.Delay throw
                // ArgumentOutOfRangeException outside the try above and fault the host.
                var delayMs = Math.Clamp((long)_options.ForwardRetryDelayMs * attempt, 0, 300_000);
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }
}
