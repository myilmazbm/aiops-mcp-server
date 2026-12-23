using System.Security.Cryptography;
using AiOps.Mcp.Tools.Grafana;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiOps.Mcp.ApiTests.Grafana;

[Collection(GrafanaCollection.Name)]
public class GrafanaAccessTests(GrafanaServer server)
{
    [SkippableFact]
    public async Task A_wrong_token_is_an_error_that_does_not_repeat_it()
    {
        server.Require();
        const string variable = "AIOPS_GRAFANA_TOKEN_WRONG";
        var wrong = "glsa_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + "_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        Environment.SetEnvironmentVariable(variable, wrong);

        var result = await GrafanaDashboardTools.SearchGrafanaDashboards(
            server.Http, GrafanaServer.OptionsFor(new Uri(server.Options.Value.Url!), variable), NullLoggerFactory.Instance);

        Check.Equal("error", result.Status, result);
        Check.That(result.Error!.StartsWith("Grafana rejected the API token", StringComparison.Ordinal), result);
        Check.That(!result.Error.Contains(wrong[5..], StringComparison.Ordinal), result);
    }

    [SkippableFact]
    public async Task An_account_without_a_role_gets_an_error_and_no_empty_list()
    {
        server.Require();

        var result = await GrafanaAlertsTool.GetGrafanaAlerts(server.Http, server.PowerlessOptions, NullLoggerFactory.Instance);

        Check.Equal("error", result.Status, result);
        Check.That(result.Error!.Contains("not permitted", StringComparison.Ordinal), result);
    }
}
