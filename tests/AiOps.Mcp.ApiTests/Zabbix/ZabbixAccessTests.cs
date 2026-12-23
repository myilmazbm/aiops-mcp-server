using System.Security.Cryptography;
using System.Text.Json;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiOps.Mcp.ApiTests.Zabbix;

/// <summary>What the account of the README can and cannot do, and what must not get out.</summary>
[Collection(ZabbixCollection.Name)]
public class ZabbixAccessTests(ZabbixServer server)
{
    [SkippableFact]
    public async Task The_documented_role_is_enough_for_every_tool()
    {
        server.Require(Preparation.Problems);

        var problems = await server.ProblemsAsync(suppressed: true);
        var hosts = await server.HostsAsync();
        Check.Equal("ok", problems.Status, problems);
        Check.Equal("ok", hosts.Status, hosts);
        foreach (var hours in new[] { 6, 24 })
        {
            var metrics = await server.MetricsAsync("apitest-srv1", hours: hours);
            Check.Equal("ok", metrics.Status, metrics);
        }

        // Has dependencies, and the other one a recovery: together all methods.
        foreach (var alarm in new[] { "dependent", "done" })
        {
            var detail = await server.DetailAsync(server.EventId(alarm));
            Check.Equal("ok", detail.Status, detail);
        }
    }

    [SkippableFact]
    public async Task Any_other_method_is_refused()
    {
        server.Require();

        var error = await RequestAsync("user.get", new { output = new[] { "username" } });

        Assert.Contains("No permissions to call", error);
    }

    /// <summary>Why the client asks for the version without its token: only 8.0 and later accept one.</summary>
    [SkippableFact]
    public async Task The_version_is_refused_to_a_request_with_a_token()
    {
        server.Require();
        Skip.If(server.Version >= new Version(8, 0), "Zabbix accepts a token with this method since 8.0.");

        Assert.Contains("must be called without", await RequestAsync("apiinfo.version", Array.Empty<object>()));
    }

    [SkippableFact]
    public async Task A_wrong_token_is_an_error_that_does_not_repeat_it()
    {
        server.Require();
        const string variable = "AIOPS_ZABBIX_TOKEN_WRONG";
        var wrong = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Environment.SetEnvironmentVariable(variable, wrong);
        var options = ZabbixServer.OptionsFor(new Uri(server.Options.Value.Url!), variable);

        var result = await ZabbixTools.GetZabbixHosts(
            new ZabbixApi(server.Http, new EnvironmentSecretReader(), options), options, NullLoggerFactory.Instance);

        Check.Equal("error", result.Status, result);
        Check.That(result.Error!.StartsWith("Zabbix API:", StringComparison.Ordinal) && !result.Error.Contains(wrong, StringComparison.Ordinal), result);
    }

    [SkippableFact]
    public async Task A_password_in_an_item_key_appears_nowhere()
    {
        server.Require(Preparation.FailingItem);

        var problems = await server.ProblemsAsync(suppressed: true);
        var results = new List<object> { problems, await server.HostsAsync(), await server.MetricsAsync("apitest-srv1"), await server.MetricsAsync("apitest-srv1", "Login") };
        foreach (var problem in problems.Problems)
            results.Add(await server.DetailAsync(problem.EventId));

        foreach (var result in results)
            Check.That(!ToolResult.Text(result).Contains(server.Marker, StringComparison.OrdinalIgnoreCase), result);

        // Zabbix finds the item by its hidden parameters; saying so would let a caller guess them.
        var guess = await server.MetricsAsync("apitest-srv1", server.Marker[..8]);
        Check.That(guess is { Status: "ok", Truncated: false, Series.Count: 0 }, guess);
    }

    /// <summary>The error text of a request with the token of the tools. Success fails the test.</summary>
    private async Task<string> RequestAsync(string method, object parameters)
    {
        var body = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters, ["id"] = 1 };
        var header = server.Version >= new Version(6, 4);
        if (!header)
            body["auth"] = new EnvironmentSecretReader().Read(ZabbixServer.TokenVariable);

        var answer = await server.Http.SendAsync(server.Options.Value, HttpMethod.Post, "api_jsonrpc.php", body, header, CancellationToken.None);

        Check.Equal(AiOps.Mcp.Remoting.ServerCallStatus.Ok, answer.Status, answer.Error);
        if (!answer.Json.TryGetProperty("error", out var error))
            Assert.Fail($"{method} was answered: {ToolResult.Text(answer.Json)}");
        return ToolResult.Text(error);
    }
}
