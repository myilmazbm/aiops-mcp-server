namespace AiOps.Mcp.ApiTests;

public class ApiTestEnvironmentTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://localhost:3000")]
    public void A_server_on_this_machine_is_accepted(string address)
        => Assert.Equal(address, ApiTestEnvironment.Loopback(address).OriginalString);

    [Theory]
    [InlineData("https://zabbix.contoso.local")]
    [InlineData("http://192.0.2.10:8080")]
    [InlineData("http://127.0.0.1.contoso.local")]
    [InlineData("http://127.0.0.1@contoso.local")]
    [InlineData("127.0.0.1")]
    public void Any_other_address_is_refused(string address)
        => Assert.Throws<InvalidOperationException>(() => ApiTestEnvironment.Loopback(address));

    [Fact]
    public void A_half_configured_run_fails_instead_of_skipping()
    {
        const string set = "AIOPS_API_TESTS_SELF_CHECK";
        Environment.SetEnvironmentVariable(set, "1");

        var error = Assert.Throws<InvalidOperationException>(() => ApiTestEnvironment.Read(set, "AIOPS_API_TESTS_NOT_SET"));

        Assert.Contains("AIOPS_API_TESTS_NOT_SET", error.Message);
        Assert.Equal(["1"], ApiTestEnvironment.Read(set));
    }

    [Fact]
    public void Failure_messages_do_not_carry_a_token()
    {
        ToolResult.Hide("hidden-value-of-this-test");

        Assert.DoesNotContain("hidden-value-of-this-test", ToolResult.Text(new { Error = "refused hidden-value-of-this-test" }));
    }
}
