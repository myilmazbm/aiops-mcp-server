using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiOps.Mcp.Http;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Secrets;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace AiOps.Mcp.Tests;

/// <summary>
/// Stands in for one Zabbix frontend: answers by API method and records what was sent. Bodies
/// are serialized with the options the real client uses, so property names are checked as sent.
/// Fields the request did not name in "output" are removed from the answer: Zabbix may do that
/// even to an object's own id (hostgroup.get since 7.0).
/// </summary>
internal sealed class FakeZabbix : IJsonApiClient
{
    public const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public sealed record Request(string Method, JsonElement Params, JsonElement Body, bool Authenticated, string Path);

    private readonly Dictionary<string, Func<JsonElement, JsonApiResult>> _answers = new(StringComparer.Ordinal);

    public FakeZabbix(string version)
    {
        On("apiinfo.version", JsonSerializer.Serialize(version));
        Secrets.Read("token-file").Returns(Token);
        Options = Microsoft.Extensions.Options.Options.Create(new ZabbixOptions { Url = "https://zabbix.contoso.local/zabbix", TokenFile = "token-file" });
        Api = new ZabbixApi(this, Secrets, Options);
    }

    public ISecretReader Secrets { get; } = Substitute.For<ISecretReader>();
    public IOptions<ZabbixOptions> Options { get; }
    public ZabbixApi Api { get; }
    public List<Request> Requests { get; } = [];

    public IEnumerable<Request> To(string method) => Requests.Where(r => r.Method == method);

    public static JsonApiResult Rpc(string member) => new()
    {
        Status = ServerCallStatus.Ok,
        HttpStatus = HttpStatusCode.OK,
        Json = JsonDocument.Parse($$"""{"jsonrpc":"2.0",{{member}},"id":1}""").RootElement,
    };

    public static JsonApiResult RpcError(string data) => Rpc($$"""
        "error":{"code":-32602,"message":"Invalid params.","data":{{JsonSerializer.Serialize(data)}}}
        """);

    public FakeZabbix On(string method, string resultJson) => On(method, _ => Rpc($"\"result\":{resultJson}"));

    public FakeZabbix On(string method, Func<JsonElement, string> resultJson) => On(method, p => Rpc($"\"result\":{resultJson(p)}"));

    public FakeZabbix On(string method, Func<JsonElement, JsonApiResult> answer)
    {
        _answers[method] = answer;
        return this;
    }

    public Task<JsonApiResult> SendAsync(
        JsonApiOptions options, HttpMethod method, string relativePath, object? body, bool authenticate, CancellationToken cancellationToken)
    {
        Assert.Equal(HttpMethod.Post, method);
        var sent = JsonDocument.Parse(JsonSerializer.Serialize(body, JsonSerializerOptions.Web)).RootElement;
        var name = sent.GetProperty("method").GetString()!;
        Requests.Add(new Request(name, sent.GetProperty("params"), sent, authenticate, relativePath));
        var result = _answers.TryGetValue(name, out var answer) ? answer(sent.GetProperty("params")) : Rpc("\"result\":[]");
        // trend.get on Elasticsearch ignores "output".
        return Task.FromResult(name == "trend.get" ? result : OnlyRequested(result, sent.GetProperty("params")));
    }

    /// <summary>Lists stay: they come from the "select..." parameters, not from "output".</summary>
    private static JsonApiResult OnlyRequested(JsonApiResult answer, JsonElement parameters)
    {
        if (answer.Status != ServerCallStatus.Ok || !answer.Json.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array
            || parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("output", out var output))
            return answer;

        var requested = output.EnumerateArray().Select(f => f.GetString()).ToHashSet(StringComparer.Ordinal);
        var rows = JsonNode.Parse(result.GetRawText())!.AsArray();
        foreach (var row in rows.OfType<JsonObject>())
        {
            foreach (var field in row.Where(p => p.Value is not JsonArray && !requested.Contains(p.Key)).Select(p => p.Key).ToList())
                row.Remove(field);
        }

        return Rpc($"\"result\":{rows.ToJsonString()}");
    }
}

public class ZabbixApiTests
{
    private static Task<ZabbixResponse> HostGet(FakeZabbix zabbix, Dictionary<string, object?>? parameters = null)
        => zabbix.Api.CallAsync(ZabbixMethod.HostGet, _ => parameters ?? new() { ["output"] = new[] { "host" } }, CancellationToken.None);

    [Fact]
    public void Only_documented_read_methods_can_be_sent()
    {
        var names = Enum.GetValues<ZabbixMethod>().Select(ZabbixApi.WireName).Order(StringComparer.Ordinal);

        // The list the Zabbix role has to allow; changing it means changing the documentation too.
        Assert.Equal(
            ["event.get", "history.get", "host.get", "hostgroup.get", "item.get", "problem.get", "trend.get", "trigger.get"], names);
        Assert.Throws<ArgumentOutOfRangeException>(() => ZabbixApi.WireName((ZabbixMethod)99));
    }

    [Theory]
    [InlineData("6.4.21")]
    [InlineData("7.0.5")]
    [InlineData("7.4.0")]
    [InlineData("8.0.0rc1")]
    public async Task Current_versions_get_the_token_in_the_header_and_never_in_the_body(string version)
    {
        var zabbix = new FakeZabbix(version);

        Assert.True((await HostGet(zabbix)).Ok);
        Assert.True((await HostGet(zabbix)).Ok);

        // The version is asked once, without a token: before 8.0 Zabbix rejects apiinfo.version with one.
        Assert.Equal(["apiinfo.version", "host.get", "host.get"], zabbix.Requests.Select(r => r.Method));
        Assert.Equal([false, true, true], zabbix.Requests.Select(r => r.Authenticated));
        Assert.All(zabbix.Requests, r => Assert.False(r.Body.TryGetProperty("auth", out _)));
        Assert.All(zabbix.Requests, r => Assert.Equal("api_jsonrpc.php", r.Path));
    }

    [Theory]
    [InlineData("6.0.40")]
    [InlineData("6.2.9")]
    public async Task Versions_before_6_4_get_the_token_in_the_body(string version)
    {
        var zabbix = new FakeZabbix(version);

        Assert.True((await HostGet(zabbix)).Ok);

        Assert.False(zabbix.Requests[0].Body.TryGetProperty("auth", out _));
        Assert.Equal(FakeZabbix.Token, zabbix.Requests[1].Body.GetProperty("auth").GetString());
        Assert.False(zabbix.Requests[1].Authenticated);
    }

    [Fact]
    public async Task A_failed_version_read_is_not_remembered()
    {
        var zabbix = new FakeZabbix("7.0.5");
        zabbix.On("apiinfo.version", _ => new JsonApiResult { Status = ServerCallStatus.Unreachable, Error = "No response within 30 s" });

        var first = await HostGet(zabbix);
        zabbix.On("apiinfo.version", "\"7.0.5\"");
        var second = await HostGet(zabbix);

        Assert.Equal(ServerCallStatus.Unreachable, first.Status);
        Assert.Equal("No response within 30 s", first.Error);
        Assert.True(second.Ok);
    }

    [Fact]
    public async Task An_upgraded_frontend_is_noticed_after_one_failed_call()
    {
        var zabbix = new FakeZabbix("6.0.40");
        await HostGet(zabbix);

        zabbix.On("apiinfo.version", "\"7.4.0\"")
            .On("host.get", _ => FakeZabbix.RpcError("Invalid parameter \"/\": unexpected parameter \"auth\"."));
        Assert.False((await HostGet(zabbix)).Ok);
        zabbix.On("host.get", "[]");

        Assert.True((await HostGet(zabbix)).Ok);
        Assert.True(zabbix.Requests[^1].Authenticated);
    }

    [Theory]
    [InlineData("\"5.4.12\"", "not supported")]
    [InlineData("\"hello\"", "Zabbix:Url")]
    [InlineData("[]", "Zabbix:Url")]
    public async Task An_unusable_version_answer_stops_before_the_token_is_used(string answer, string expected)
    {
        var zabbix = new FakeZabbix("7.0.5").On("apiinfo.version", answer);

        var result = await HostGet(zabbix);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Contains(expected, result.Error);
        Assert.Empty(zabbix.To("host.get"));
    }

    [Fact]
    public async Task Json_rpc_errors_arrive_with_http_200_and_keep_message_and_data()
    {
        var zabbix = new FakeZabbix("7.0.5").On("host.get", _ => FakeZabbix.RpcError("No permissions to call \"host.get\"."));

        var result = await HostGet(zabbix);

        Assert.Equal(ServerCallStatus.Error, result.Status);
        Assert.Equal("Zabbix API: Invalid params. No permissions to call \"host.get\".", result.Error);
        Assert.Empty(result.Rows);
    }

    [Theory]
    [InlineData("6.0.40")]
    [InlineData("7.0.5")]
    public async Task Json_rpc_errors_are_cut_and_never_echo_the_token(string version)
    {
        // Placed so that cutting before redacting would leave most of the token behind.
        var data = new string('x', 270) + FakeZabbix.Token + new string('y', 5000);
        var zabbix = new FakeZabbix(version).On("host.get", _ => FakeZabbix.RpcError(data));

        var result = await HostGet(zabbix);

        Assert.DoesNotContain(FakeZabbix.Token[..8], result.Error);
        Assert.True(result.Error!.Length < 330);
    }

    [Fact]
    public async Task An_error_page_is_not_quoted_when_the_token_was_in_the_body()
    {
        var zabbix = new FakeZabbix("6.0.40").On("host.get", _ => new JsonApiResult
        {
            Status = ServerCallStatus.Error,
            HttpStatus = HttpStatusCode.BadGateway,
            Error = $"HTTP 502: request was {{\"auth\":\"{FakeZabbix.Token[..40]}",
        });

        Assert.Equal("The Zabbix frontend answered with HTTP 502.", (await HostGet(zabbix)).Error);
    }

    [Fact]
    public async Task An_unreadable_token_is_reported_without_a_request()
    {
        var zabbix = new FakeZabbix("6.0.40");
        zabbix.Secrets.Read(Arg.Any<string>()).Returns(_ => throw new SecretUnavailableException("Secret file 'x' could not be read"));

        var result = await HostGet(zabbix);

        Assert.Equal("Secret file 'x' could not be read", result.Error);
        Assert.Empty(zabbix.To("host.get"));
    }

    [Fact]
    public async Task Null_parameters_are_left_out()
    {
        var zabbix = new FakeZabbix("7.0.5");

        await HostGet(zabbix, new() { ["output"] = new[] { "host" }, ["groupids"] = null, ["suppressed"] = false });

        Assert.Equal(["output", "suppressed"], zabbix.Requests[1].Params.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task The_real_http_client_posts_to_the_endpoint_below_the_frontend_root()
    {
        var sent = new List<(Uri Uri, string? Authorization, string Body)>();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Handler(sent)));
        var zabbix = new FakeZabbix("7.0.5");
        var api = new ZabbixApi(new JsonApiClient(factory, zabbix.Secrets, NullLogger<JsonApiClient>.Instance), zabbix.Secrets, zabbix.Options);

        var result = await api.CallAsync(ZabbixMethod.ItemGet, _ => new() { ["search"] = new Dictionary<string, string> { ["key_"] = "cpu" } }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("https://zabbix.contoso.local/zabbix/api_jsonrpc.php", sent[1].Uri.ToString());
        Assert.Null(sent[0].Authorization);
        Assert.Equal($"Bearer {FakeZabbix.Token}", sent[1].Authorization);
        Assert.Equal("""{"jsonrpc":"2.0","method":"item.get","params":{"search":{"key_":"cpu"}},"id":1}""", sent[1].Body);
    }

    private sealed class Handler(List<(Uri, string?, string)> sent) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            sent.Add((request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var result = body.Contains("apiinfo.version", StringComparison.Ordinal) ? "\"7.0.5\"" : "[]";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","result":{{result}},"id":1}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}

public class ZabbixJsonTests
{
    [Theory]
    [InlineData("7d", 604800L)]
    [InlineData("1w", 604800L)]
    [InlineData("90m", 5400L)]
    [InlineData("36h", 129600L)]
    [InlineData("3600", 3600L)]
    [InlineData("3600s", 3600L)]
    [InlineData("0", 0L)]
    [InlineData("{$HISTORY}", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("d", null)]
    public void Storage_periods_are_read_as_seconds(string? period, long? expected) => Assert.Equal(expected, ZabbixJson.Period(period));

    [Theory]
    [InlineData("system.cpu.load[all,avg15]", "system.cpu.load[all,avg15]")]
    [InlineData("vfs.fs.size[/,pused]", "vfs.fs.size[/,pused]")]
    [InlineData("agent.ping", "agent.ping")]
    [InlineData("mysql.ping[tcp://db01:3306,monitor,Placeholder1]", "mysql.ping[...]")]
    [InlineData("db.odbc.select[count,dsn,\"Uid=monitor;Pwd=Placeholder1\"]", "db.odbc.select[...]")]
    [InlineData("system.run[backup.sh --password Placeholder1]", "system.run[...]")]
    [InlineData("custom.check[Placeholder1]", "custom.check[...]")]
    public void Key_parameters_are_shown_only_where_they_are_known_to_be_harmless(string key, string expected)
        => Assert.Equal(expected, ZabbixJson.DisplayKey(key));

    [Theory]
    [InlineData("last(/lnx01/system.cpu.util[,idle])<10", "last(/lnx01/system.cpu.util[,idle])<10")]
    [InlineData("last(/DB 01/mysql.ping[tcp://db01,monitor,Placeholder1],#3)=0 and last(/DB 01/agent.ping)=1",
        "last(/DB 01/mysql.ping[...],#3)=0 and last(/DB 01/agent.ping)=1")]
    [InlineData("find(/lnx01/custom[\"a]b\\\"Placeholder1\",[x,y]],,\"like\",\"[err]\")=1 or min(/lnx01/custom2[Placeholder1],5m)>0",
        "find(/lnx01/custom[...],,\"like\",\"[err]\")=1 or min(/lnx01/custom2[...],5m)>0")]
    [InlineData("last(/lnx01/custom[Placeholder1", "last(/lnx01/custom[...]")]
    // An unquoted parameter ends only at ',' or ']'; brackets and quotes in it are plain text. Read
    // as nesting, they would make the harmless key swallow, and show, the one after it.
    [InlineData("last(/db01/log[/var/log/my.log,\\[ERROR])=1 and last(/db01/mysql.ping[\"tcp://db01\",monitor,Placeholder1])=0",
        "last(/db01/log[/var/log/my.log,\\[ERROR])=1 and last(/db01/mysql.ping[...])=0")]
    [InlineData("last(/db01/proc.num[,,,ora_pmon\"x])=1 and last(/db01/mysql.ping[tcp://db01,monitor,Placeholder1])=0",
        "last(/db01/proc.num[,,,ora_pmon\"x])=1 and last(/db01/mysql.ping[...])=0")]
    // A quote after a backslash never ends a parameter, not even after two of them.
    [InlineData("last(/db01/log[/a, [x,\"y]\"],\"b\\\"]\" ,c])=1 and last(/db01/custom[\"C:\\\\\"]Placeholder1\"])=0",
        "last(/db01/log[/a, [x,\"y]\"],\"b\\\"]\" ,c])=1 and last(/db01/custom[...])=0")]
    // A key that cannot be read to its end hides everything after it, even a harmless one.
    [InlineData("last(/db01/log[\"/a\"b])=1 and last(/db01/mysql.ping[tcp://db01,monitor,Placeholder1])=0", "last(/db01/log[...]")]
    // Calculated items name the host "*" or not at all.
    [InlineData("avg(last_foreach(/*/custom[Placeholder1]))+last(//custom[Placeholder1])", "avg(last_foreach(/*/custom[...]))+last(//custom[...])")]
    public void Expressions_hide_the_same_key_parameters(string expression, string expected)
        => Assert.Equal(expected, ZabbixJson.DisplayExpression(expression));
}
