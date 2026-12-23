using System.Net;
using System.Text;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Alerts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Tests;

internal delegate Task<IResult> WebhookHandler(
    HttpContext context, AlertQueue queue, IOptions<AlertsOptions> options, ILoggerFactory loggerFactory);

/// <summary>Posts to one webhook handler; the queue stays the same between calls, as it does in the service.</summary>
internal sealed class WebhookTestClient(WebhookHandler handler)
{
    public AlertsOptions Options { get; } = new();

    public AlertQueue Queue => _queue ??= new AlertQueue(Microsoft.Extensions.Options.Options.Create(Options), NullLogger<AlertQueue>.Instance);
    private AlertQueue? _queue;

    public Task<(int Status, JsonElement Answer, List<MonitoringAlert> Queued)> PostAsync(string body, string remoteIp = "192.0.2.10")
        => PostAsync(Encoding.UTF8.GetBytes(body), remoteIp);

    public async Task<(int Status, JsonElement Answer, List<MonitoringAlert> Queued)> PostAsync(byte[] body, string remoteIp = "192.0.2.10")
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        var answer = new MemoryStream();
        context.Response.Body = answer;

        var result = await handler(context, Queue, Microsoft.Extensions.Options.Options.Create(Options), NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);

        return (context.Response.StatusCode,
            answer.Length == 0 ? default : JsonDocument.Parse(answer.ToArray()).RootElement,
            await DrainAsync(Queue));
    }

    /// <summary>What is queued now, without waiting for more: a SCOM alert is never held back, so it marks the end.</summary>
    public static async Task<List<MonitoringAlert>> DrainAsync(AlertQueue queue)
    {
        var end = new MonitoringAlert { AlertId = "end", Name = "end", ReceivedAt = DateTimeOffset.UnixEpoch };
        queue.Enqueue(end);
        return await queue.ReadAllAsync(CancellationToken.None).TakeWhile(a => !ReferenceEquals(a, end)).ToListAsync();
    }
}
