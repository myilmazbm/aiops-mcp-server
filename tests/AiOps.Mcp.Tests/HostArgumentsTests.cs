using Microsoft.Extensions.Configuration;
using Xunit;

namespace AiOps.Mcp.Tests;

public class HostArgumentsTests
{
    [Theory]
    [InlineData("--http", "--Urls=http://127.0.0.1:5100")]
    [InlineData("--Urls=http://127.0.0.1:5100", "--http")]
    [InlineData("--http", "--Urls", "http://127.0.0.1:5100")]
    [InlineData("--Urls", "http://127.0.0.1:5100", "--http")]
    public void The_transport_switch_does_not_swallow_the_listen_address(params string[] args)
    {
        var arguments = HostArguments.Parse(args);

        Assert.True(arguments.Http);
        Assert.Equal("http://127.0.0.1:5100", new ConfigurationBuilder().AddCommandLine(arguments.Configuration).Build()["Urls"]);
    }

    [Fact]
    public void Without_the_switch_the_transport_is_stdio()
        => Assert.False(HostArguments.Parse(["--Urls=http://127.0.0.1:5100"]).Http);
}
