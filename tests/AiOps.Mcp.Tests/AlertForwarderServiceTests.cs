using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AiOps.Contracts;
using AiOps.Mcp.Alerts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace AiOps.Mcp.Tests;

public class AlertForwarderServiceTests
{
    private sealed class SequenceHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        private int _call;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var status = statuses[Math.Min(_call, statuses.Length - 1)];
            _call++;
            return new HttpResponseMessage(status);
        }
    }

    /// <summary>Takes the alert and starts to work on it instead of answering.</summary>
    private sealed class SilentHandler : HttpMessageHandler
    {
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static MonitoringAlert Alert(string id = "a1") => new()
    {
        AlertId = id,
        Name = "Disk full",
        Severity = "Error",
        ReceivedAt = DateTimeOffset.UtcNow,
    };

    private readonly LogCapture _log = new();

    private (AlertForwarderService Service, AlertQueue Queue) CreateService(
        HttpMessageHandler handler, int retryDelayMs = 0, TimeSpan? timeout = null, string forwardUrl = "http://orchestrator:5000/alerts")
    {
        var options = Options.Create(new AlertsOptions
        {
            ForwardUrl = forwardUrl,
            ForwardAttempts = 3,
            ForwardRetryDelayMs = retryDelayMs,
        });
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false)
        {
            Timeout = timeout ?? AlertForwarderService.AnswerTimeout,
        });

        var queue = new AlertQueue(options, NullLogger<AlertQueue>.Instance);
        var service = new AlertForwarderService(queue, factory, options, _log.CreateLogger<AlertForwarderService>());
        return (service, queue);
    }

    [Fact]
    public async Task Negative_retry_delay_is_clamped_not_thrown()
    {
        // A misconfigured negative delay would make Task.Delay throw outside the try and
        // fault the host; the clamp keeps retries running.
        var handler = new SequenceHandler(HttpStatusCode.InternalServerError, HttpStatusCode.OK);
        var (service, _) = CreateService(handler, retryDelayMs: -5000);

        var forwarded = await service.TryForwardAsync(Alert(), CancellationToken.None);

        Assert.True(forwarded);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task Forwards_the_alert_as_json_on_first_success()
    {
        var handler = new SequenceHandler(HttpStatusCode.OK);
        var (service, _) = CreateService(handler);

        var forwarded = await service.TryForwardAsync(Alert(), CancellationToken.None);

        Assert.True(forwarded);
        var body = Assert.Single(handler.Bodies);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("a1", json.RootElement.GetProperty("alertId").GetString());
        Assert.Equal("Error", json.RootElement.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task A_zabbix_alert_names_its_source_and_nothing_it_does_not_have()
    {
        var handler = new SequenceHandler(HttpStatusCode.OK);
        var (service, _) = CreateService(handler);

        await service.TryForwardAsync(Alert() with { Source = "zabbix" }, CancellationToken.None);

        using var json = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(
            ["alertId", "name", "description", "severity", "priority", "server", "timeRaised", "receivedAt", "source"],
            json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("zabbix", json.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Retries_transient_failures_then_succeeds()
    {
        var handler = new SequenceHandler(HttpStatusCode.InternalServerError, HttpStatusCode.OK);
        var (service, _) = CreateService(handler);

        var forwarded = await service.TryForwardAsync(Alert(), CancellationToken.None);

        Assert.True(forwarded);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task Gives_up_after_the_configured_attempts()
    {
        var handler = new SequenceHandler(HttpStatusCode.InternalServerError);
        var (service, _) = CreateService(handler);

        var forwarded = await service.TryForwardAsync(Alert(), CancellationToken.None);

        Assert.False(forwarded);
        Assert.Equal(3, handler.Bodies.Count);
    }

    /// <summary>
    /// An address that has moved, for example to https. The new one takes everything, as a sign-in
    /// page does, and records what it gets.
    /// </summary>
    private static async Task<(WebApplication App, ConcurrentQueue<string> Received)> StartMovedOrchestratorAsync(int redirect)
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var received = new ConcurrentQueue<string>();
        app.Run(async context =>
        {
            if (context.Request.Path == "/alerts")
            {
                context.Response.StatusCode = redirect;
                context.Response.Headers.Location = "/moved?state=private";
                return;
            }

            using var reader = new StreamReader(context.Request.Body);
            received.Enqueue($"{context.Request.Method} {context.Request.Path} {await reader.ReadToEndAsync()}");
        });
        await app.StartAsync();
        return (app, received);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    public async Task A_redirect_that_loses_the_alert_is_not_a_delivery(int redirect)
    {
        var (app, received) = await StartMovedOrchestratorAsync(redirect);
        await using var orchestrator = app;
        using var handler = new SocketsHttpHandler { UseProxy = false };
        var (service, _) = CreateService(handler, forwardUrl: app.Urls.Single() + "/alerts");

        Assert.False(await service.TryForwardAsync(Alert(), CancellationToken.None));

        // The HTTP client follows with a GET, and that has no body.
        Assert.Equal(["GET /moved ", "GET /moved ", "GET /moved "], received);
        Assert.Equal(3, _log.Lines.Count);
        Assert.All(_log.Lines, l =>
        {
            Assert.Contains($"a redirect, which leads to {app.Urls.Single()}/moved without the alert", l);
            Assert.Contains("Alerts:ForwardUrl", l);
            Assert.DoesNotContain("private", l);
        });
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task A_redirect_that_keeps_the_alert_is_followed(int redirect)
    {
        var (app, received) = await StartMovedOrchestratorAsync(redirect);
        await using var orchestrator = app;
        using var handler = new SocketsHttpHandler { UseProxy = false };
        var (service, _) = CreateService(handler, forwardUrl: app.Urls.Single() + "/alerts");

        Assert.True(await service.TryForwardAsync(Alert(), CancellationToken.None));

        Assert.StartsWith("""POST /moved {"alertId":"a1",""", Assert.Single(received));
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task An_orchestrator_that_answers_too_late_gets_the_alert_again()
    {
        var handler = new SilentHandler();
        var (service, _) = CreateService(handler, timeout: TimeSpan.FromMilliseconds(50));

        Assert.False(await service.TryForwardAsync(Alert(), CancellationToken.None));

        Assert.Equal(3, handler.Calls);
        Assert.Equal(3, _log.Lines.Count);
        Assert.All(_log.Lines, l => Assert.Contains("the orchestrator may have received it", l));
    }

    [Fact]
    public async Task Alerts_lost_when_the_service_stops_are_counted_in_the_log()
    {
        var handler = new SilentHandler();
        var (service, queue) = CreateService(handler);
        for (var i = 0; i < 5; i++)
            queue.Enqueue(Alert($"{i}"));

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref handler.Calls) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await service.StopAsync(CancellationToken.None);

        Assert.StartsWith("Service stops with 5 accepted alerts", Assert.Single(_log.Lines));
    }

    [Fact]
    public async Task Nothing_is_reported_lost_when_everything_was_delivered()
    {
        var handler = new SequenceHandler(HttpStatusCode.OK);
        var (service, queue) = CreateService(handler);
        queue.Enqueue(Alert());

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (handler.Bodies.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await Task.Delay(200); // the answer is still to be read
        await service.StopAsync(CancellationToken.None);

        Assert.Single(handler.Bodies);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task An_alert_that_could_not_be_delivered_gets_a_second_chance()
    {
        // The orchestrator is down for the first alert only; the second one shows that it was dealt with.
        var handler = new SequenceHandler(
            HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError,
            HttpStatusCode.OK);
        var (service, queue) = CreateService(handler);
        queue.Enqueue(Alert("lost") with { Source = "grafana" });
        queue.Enqueue(Alert("delivered") with { Source = "grafana" });

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (handler.Bodies.Count < 4 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await service.StopAsync(CancellationToken.None);

        Assert.True(queue.Enqueue(Alert("lost") with { Source = "grafana" }));
        Assert.False(queue.Enqueue(Alert("delivered") with { Source = "grafana" }));
    }

    [Fact]
    public async Task A_poisonous_alert_does_not_stall_the_queue()
    {
        // First alert fails all attempts; the second must still be delivered.
        var handler = new SequenceHandler(
            HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError,
            HttpStatusCode.OK);
        var (service, queue) = CreateService(handler);

        queue.Enqueue(Alert("poison"));
        queue.Enqueue(Alert("healthy"));

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (handler.Bodies.Count < 4 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(4, handler.Bodies.Count);
        Assert.Contains("healthy", handler.Bodies[^1]);
    }

    [Fact]
    public async Task Queue_overflow_drops_the_oldest_alert()
    {
        var options = Options.Create(new AlertsOptions { QueueCapacity = 2 });
        var queue = new AlertQueue(options, NullLogger<AlertQueue>.Instance);

        queue.Enqueue(Alert("first"));
        queue.Enqueue(Alert("second"));
        queue.Enqueue(Alert("third")); // capacity 2: "first" is dropped

        Assert.Equal(1, queue.DroppedCount);
        var remaining = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var alert in queue.ReadAllAsync(cts.Token))
        {
            remaining.Add(alert.AlertId);
            if (remaining.Count == 2)
                break;
        }

        Assert.Equal(["second", "third"], remaining);
    }
}
