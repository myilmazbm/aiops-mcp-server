using System.Net;
using System.Text;
using AiOps.Mcp.Alerts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace AiOps.Mcp.Tests;

/// <summary>
/// From the request SCOM sends to the bytes the orchestrator receives. The expected texts were
/// recorded before Zabbix and Grafana were added: orchestrators in use parse exactly these.
/// </summary>
public class ScomForwardingContractTests
{
    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri} {request.Content!.Headers.ContentType}\n"
                + await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private readonly IOptions<AlertsOptions> _options = Options.Create(new AlertsOptions
    {
        ForwardUrl = "http://orchestrator.contoso.local:5000/alerts",
        AllowedSourceIps = ["192.0.2.10"],
    });

    /// <summary>An alert that is not queued fails the test instead of keeping it waiting forever.</summary>
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private async Task<(string Answer, AlertQueue Queue)> PostAsync(string body)
    {
        var queue = new AlertQueue(_options, NullLogger<AlertQueue>.Instance);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        var answer = new MemoryStream();
        context.Response.Body = answer;

        var result = await ScomWebhookHandler.HandleAsync(context, queue, _options, NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);

        return ($"{context.Response.StatusCode} {Encoding.UTF8.GetString(answer.ToArray())}", queue);
    }

    [Theory]
    [InlineData(
        """{"AlertId":"6f1b","AlertName":"Disk full","Description":"C: is \"full\"\r\n<1 %>","Severity":2,"Priority":"High","MonitoringObjectDisplayName":"SRV1.contoso.local","TimeRaised":"2026-07-06T09:30:00Z","ResolutionState":0}""",
        """202 {"alertId":"6f1b"}""",
        """{"alertId":"6f1b","name":"Disk full","description":"C: is \u0022full\u0022  \u003C1 %\u003E","severity":"Error","priority":"High","server":"SRV1.contoso.local","timeRaised":"2026-07-06T09:30:00+00:00","receivedAt":"2026-07-06T12:00:00+00:00"}""")]
    [InlineData(
        """{"id":7,"title":"Heartbeat lost","source":"scom","labels":{"a":"b"},"dashboardUid":"x","panelId":"1"}""",
        """202 {"alertId":"7"}""",
        """{"alertId":"7","name":"Heartbeat lost","description":null,"severity":null,"priority":null,"server":null,"timeRaised":null,"receivedAt":"2026-07-06T12:00:00+00:00"}""")]
    public async Task What_the_orchestrator_receives_for_a_scom_alert_is_fixed(string request, string expectedAnswer, string expectedBody)
    {
        var (answer, queue) = await PostAsync(request);
        var alert = await queue.ReadAllAsync(Timeout).FirstAsync();

        var recorder = new Recorder();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(recorder, disposeHandler: false));
        var forwarder = new AlertForwarderService(queue, factory, _options, NullLogger<AlertForwarderService>.Instance);
        await forwarder.TryForwardAsync(
            alert with { ReceivedAt = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero) }, CancellationToken.None);

        Assert.Equal(expectedAnswer, answer);
        Assert.Equal(
            $"POST http://orchestrator.contoso.local:5000/alerts application/json; charset=utf-8\n{expectedBody}",
            Assert.Single(recorder.Requests));
    }

    [Theory]
    [InlineData("{", """400 {"error":"Body is not valid JSON."}""")]
    [InlineData("[]", """400 {"error":"Payload must be a JSON object."}""")]
    [InlineData("{}", """400 {"error":"Alert has no name (expected one of: alertName, name, title)."}""")]
    public async Task What_scom_is_told_about_a_bad_request_is_fixed(string request, string expectedAnswer)
        => Assert.Equal(expectedAnswer, (await PostAsync(request)).Answer);

    private static string Readme()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "deploy", "README.md")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "deploy", "README.md");
    }

    /// <summary>The time SCOM gives is UTC without saying so, and ConvertTo-Json of 5.1 would take it for local time.</summary>
    [Fact]
    public async Task The_documented_time_conversion_works_in_windows_powershell()
    {
        const string Documented = "timeRaised = [datetime]::SpecifyKind($alert.TimeRaised, 'Utc').ToString('o')";
        Assert.Contains($"`{Documented}`", await File.ReadAllTextAsync(Readme()));

        var (_, body, errors) = await WindowsPowerShellProcess.RunAsync(
            "$alert = [pscustomobject]@{ TimeRaised = [datetime]'2026-07-06T09:30:00' }; "
            + $"@{{ alertName = 'x'; {Documented} }} | ConvertTo-Json -Compress");
        Assert.Equal("", errors);
        var (_, queue) = await PostAsync(body);

        Assert.Equal(new DateTimeOffset(2026, 7, 6, 9, 30, 0, TimeSpan.Zero), (await queue.ReadAllAsync(Timeout).FirstAsync()).TimeRaised);
    }

    [Fact]
    public async Task The_example_in_the_documentation_fills_every_field()
    {
        var example = File.ReadLines(Readme())
            .Single(line => line.StartsWith('{') && line.Contains("\"alertName\"", StringComparison.Ordinal));

        var (answer, queue) = await PostAsync(example);
        var alert = await queue.ReadAllAsync(Timeout).FirstAsync();

        Assert.StartsWith("202 ", answer);
        Assert.Equal(
            ("Logical disk free space is low", "Disk C: is nearly full.", "Error", "High", "srv01.contoso.local"),
            (alert.Name, alert.Description, alert.Severity, alert.Priority, alert.Server));
        Assert.Equal(new DateTimeOffset(2026, 7, 6, 9, 30, 0, TimeSpan.Zero), alert.TimeRaised);
        Assert.Contains(alert.AlertId, example);
    }

    [Fact]
    public async Task The_same_scom_alert_is_queued_every_time()
    {
        var queue = new AlertQueue(_options, NullLogger<AlertQueue>.Instance);
        var (_, first) = await PostAsync("""{"id":"a","name":"x"}""");
        var alert = await first.ReadAllAsync(Timeout).FirstAsync();

        queue.Enqueue(alert);
        queue.Enqueue(alert);
        queue.Enqueue(alert with { AlertId = "end" });

        Assert.Equal(["a", "a", "end"], await queue.ReadAllAsync(Timeout).Take(3).Select(a => a.AlertId).ToListAsync());
    }
}
