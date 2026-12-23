using System.Text.RegularExpressions;
using AiOps.Mcp.Tools.Zabbix;

namespace AiOps.Mcp.ApiTests.Zabbix;

/// <summary>Offline: the role the fixture creates comes from the code, so the README has to say the same.</summary>
public class ZabbixRoleTests
{
    [Fact]
    public void Readme_lists_exactly_the_methods_the_client_calls()
    {
        var readme = File.ReadAllText(ApiTestEnvironment.RepositoryFile("deploy", "README.md"));
        var list = Regex.Match(readme, @"\*\*allow list\*\* with\s+exactly (.*?)\. Up to 7\.x", RegexOptions.Singleline).Groups[1].Value;

        Assert.Equal(
            Enum.GetValues<ZabbixMethod>().Select(ZabbixApi.WireName).Order(StringComparer.Ordinal),
            Regex.Matches(list, "`([a-z.]+)`").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
    }
}
