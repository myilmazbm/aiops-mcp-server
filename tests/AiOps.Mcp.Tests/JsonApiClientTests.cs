using System.Net;
using System.Text;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Secrets;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AiOps.Mcp.Tests;

public class JsonApiClientTests
{
    private const string Token = "test-token-value";

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ZabbixOptions Options(string url = "https://zabbix.contoso.local/zabbix", bool insecure = false)
        => new() { Url = url, TokenFile = "token-file", AllowInsecureHttp = insecure, TimeoutSeconds = 1 };

    private static (JsonApiClient Client, Handler Handler) Create(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, ISecretReader? secrets = null)
    {
        var handler = new Handler(respond);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        if (secrets is null)
        {
            secrets = Substitute.For<ISecretReader>();
            secrets.Read("token-file").Returns(Token);
        }

        return (new JsonApiClient(factory, secrets, NullLogger<JsonApiClient>.Instance), handler);
    }

    private static Task<JsonApiResult> Send(JsonApiClient client, JsonApiOptions? options = null, string path = "api", bool authenticate = true, CancellationToken cancellationToken = default)
        => client.SendAsync(options ?? Options(), HttpMethod.Get, path, null, authenticate, cancellationToken);

    [Theory]
    [InlineData("application/json; charset=utf8", HttpStatusCode.OK, ServerCallStatus.Ok)]
    [InlineData("application/json; charset=nonsense", HttpStatusCode.OK, ServerCallStatus.Ok)]
    [InlineData("text/html; charset=utf8", HttpStatusCode.BadGateway, ServerCallStatus.Error)]
    public async Task An_unknown_charset_does_not_throw(string contentType, HttpStatusCode status, ServerCallStatus expected)
    {
        var (client, _) = Create((_, _) =>
        {
            var content = new ByteArrayContent([.. Encoding.UTF8.Preamble, .. "{\"a\":\"ığüş\"}"u8]);
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        });

        var result = await Send(client);

        Assert.Equal(expected, result.Status);
        if (expected == ServerCallStatus.Ok)
            Assert.Equal("ığüş", result.Json.GetProperty("a").GetString());
        else
            Assert.Contains("ığüş", result.Error);
    }

    [Fact]
    public async Task Sends_the_token_as_bearer_below_the_configured_root()
    {
        var (client, handler) = Create((_, _) => Task.FromResult(Text("{\"a\":1}")));

        var result = await Send(client, path: "/api_jsonrpc.php");

        Assert.Equal(ServerCallStatus.Ok, result.Status);
        Assert.Equal(1, result.Json.GetProperty("a").GetInt32());
        Assert.Equal("https://zabbix.contoso.local/zabbix/api_jsonrpc.php", handler.Last!.RequestUri!.ToString());
        Assert.Equal($"Bearer {Token}", handler.Last.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Unauthenticated_calls_carry_no_token()
    {
        var (client, handler) = Create((_, _) => Task.FromResult(Text("{}")));

        await Send(client, authenticate: false);

        Assert.Null(handler.Last!.Headers.Authorization);
    }

    [Theory]
    [InlineData("http://zabbix.contoso.local", "clear text")]
    [InlineData("ftp://zabbix.contoso.local", "http(s)")]
    [InlineData("zabbix.contoso.local", "http(s)")]
    [InlineData("https://user:pw@zabbix.contoso.local", "credentials")]
    [InlineData("https://zabbix.contoso.local/?x=1", "query")]
    public async Task Refuses_unsafe_roots_before_anything_is_sent(string url, string expected)
    {
        var (client, handler) = Create((_, _) => Task.FromResult(Text("{}")));

        var result = await Send(client, Options(url));

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Contains(expected, result.Error);
        Assert.Null(handler.Last);
    }

    [Fact]
    public async Task Plain_http_works_only_when_asked_for()
    {
        var (client, _) = Create((_, _) => Task.FromResult(Text("{}")));

        Assert.Equal(ServerCallStatus.Ok, (await Send(client, Options("http://zabbix.lab", insecure: true))).Status);
    }

    [Theory]
    [InlineData("../../other")]
    [InlineData("..%2f..%2fother/../../../x")]
    public async Task A_path_cannot_leave_the_configured_root(string path)
    {
        var (client, handler) = Create((_, _) => Task.FromResult(Text("{}")));

        var result = await Send(client, path: path);

        Assert.True(result.Status == ServerCallStatus.Error && handler.Last is null
            || handler.Last!.RequestUri!.AbsolutePath.StartsWith("/zabbix/", StringComparison.Ordinal));
        Assert.True(handler.Last is null || handler.Last.RequestUri!.Host == "zabbix.contoso.local");
    }

    [Fact]
    public async Task Error_bodies_are_cut_and_never_echo_the_token()
    {
        var (client, _) = Create((_, _) => Task.FromResult(Text($"bad token {Token} " + new string('x', 5000), HttpStatusCode.Unauthorized)));

        var result = await Send(client);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, result.HttpStatus);
        Assert.DoesNotContain(Token, result.Error);
        Assert.True(result.Error!.Length < 400);
    }

    [Fact]
    public async Task Html_answered_with_200_is_an_error_not_an_exception()
    {
        var (client, _) = Create((_, _) => Task.FromResult(Text("<html>login</html>")));

        var result = await Send(client);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Contains("JSON", result.Error);
    }

    [Fact]
    public async Task Timeout_and_connection_failures_are_unreachable()
    {
        var (slow, _) = Create(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Text("{}"); });
        var (down, _) = Create((_, _) => throw new HttpRequestException("connection refused"));

        Assert.Equal(ServerCallStatus.Unreachable, (await Send(slow)).Status);
        Assert.Equal(ServerCallStatus.Unreachable, (await Send(down)).Status);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        // Cancelled by the request itself: on a busy machine a timer can fire after the client's own time-out.
        var (client, _) = Create(async (_, ct) => { await cts.CancelAsync(); await Task.Delay(Timeout.Infinite, ct); return Text("{}"); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(client, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task An_unreadable_token_file_is_reported_without_a_request()
    {
        var secrets = Substitute.For<ISecretReader>();
        secrets.Read(Arg.Any<string>()).Returns(_ => throw new SecretUnavailableException("Secret file 'x' could not be read"));
        var (client, handler) = Create((_, _) => Task.FromResult(Text("{}")), secrets);

        var result = await Send(client);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Contains("could not be read", result.Error);
        Assert.Null(handler.Last);
    }

    [Theory]
    [InlineData(290, Token)]                                  // lies across the cut
    [InlineData(0, "test\\u002dtoken\\u002Dvalue")]           // escaped by the server's JSON encoder
    [InlineData(0, "test\\-token-value")]
    public async Task A_cut_or_escaped_token_is_removed_as_well(int position, string echoed)
    {
        var (client, _) = Create((_, _) => Task.FromResult(Text(new string('x', position) + echoed + " end", HttpStatusCode.Unauthorized)));

        var result = await Send(client);

        Assert.DoesNotContain("test", result.Error);
        Assert.DoesNotContain("value", result.Error);
        Assert.Contains("***", result.Error);
    }
}
