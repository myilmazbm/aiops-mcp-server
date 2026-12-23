using AiOps.Mcp.Inventory.Search;

namespace AiOps.Mcp.Tests;

public class LiteralQueryTests
{
    private static bool Fits(string query, string name, string? version) => LiteralQuery.Parse(query).Fits(name, version, []);

    [Theory]
    [InlineData("\"openssl 1.1.1\"", "openssl-libs", "1:1.1.1k-12.el8_9")]
    [InlineData("\"openssl 3\"", "openssl", "3.0.7-1")]
    [InlineData("\"openssl-1.1.1k\"", "openssl-libs", "1:1.1.1k-12.el8_9")]
    [InlineData("\"openssl-1.1.1k-12.el8_9\"", "openssl-libs", "1:1.1.1k-12.el8_9")]
    [InlineData("log4j", "liblog4j2-java", "2.17.1-1")]
    [InlineData("\"LOG4J\"", "liblog4j2-java", "2.17.1-1")]
    [InlineData("“log4j”", "liblog4j2-java", "2.17.1-1")]
    [InlineData("where is \"log4j\" or \"openssl 1.1.1\" installed", "liblog4j2-java", "2.17.1-1")]
    [InlineData("where is \"log4j\" or \"openssl 1.1.1\" installed", "openssl", "1:1.1.1k-12.el8_9")]
    [InlineData("\"8443\"", "port 8443/tcp nginx.service", null)]
    [InlineData("\"port 8443\"", "port 8443/tcp nginx.service", null)]
    [InlineData("\"8443/tcp\"", "port 8443/tcp nginx.service", null)]
    [InlineData("\"java 17\"", "java-17-openjdk-headless", "1:17.0.9.0.9-2.el8")]
    [InlineData("\"java-17-openjdk\"", "java-17-openjdk-headless", "1:17.0.9.0.9-2.el8")]
    [InlineData("\"sql server 2019\"", "Microsoft SQL Server 2019 (64-bit)", null)]
    [InlineData("\"libstdc++\"", "libstdc++6", "13.2.0-4")]
    public void Finds(string query, string name, string? version) => Assert.True(Fits(query, name, version));

    [Theory]
    [InlineData("\"openssl 1.1.1\"", "openssl", "1.1.10-1")]
    [InlineData("\"openssl 1.1.1\"", "openssl", "3.0.7-1")]
    [InlineData("\"openssl 3\"", "openssl", "1.1.1k-3.el8")]
    [InlineData("\"8443\"", "port 18443/tcp nginx.service", null)]
    [InlineData("\"port 80\"", "port 8080/tcp nginx.service", null)]
    [InlineData("which servers have log4j installed", "log4j", "2")]
    [InlineData("which servers have log4j installed", "which", "2.21")]
    [InlineData("machines with certificates expiring soon", "ca-certificates", "2023.2")]
    [InlineData("8443'te dinleyen sunucular", "port 8443/tcp nginx.service", null)]
    [InlineData("\"a\"", "a", null)]
    [InlineData("\"\"", "bash", null)]
    public void Does_not_find(string query, string name, string? version) => Assert.False(Fits(query, name, version));

    [Fact]
    public void Every_quoted_text_is_counted_by_itself()
    {
        var query = LiteralQuery.Parse("'bash' or 'openssl 3' or 'nginx'");
        var fitting = new HashSet<int>();

        Assert.True(query.Fits("nginx", "1.20", fitting));
        Assert.False(query.Fits("vim", "8", fitting));
        Assert.True(query.Fits("bash", "5", fitting));

        Assert.Equal([0, 2], fitting.Order());
        Assert.Equal((true, 0, true), (query.Quoted, query.Ignored, query.Searchable));
    }

    [Theory]
    [InlineData("log4j", false, 0, true)]
    [InlineData("a", false, 1, false)]
    [InlineData("one two three four five six seven eight nine ten eleven", false, 1, false)]
    [InlineData("\"x\" \"nginx\"", true, 1, true)]
    [InlineData("\"p1\" \"p2\" \"p3\" \"p4\" \"p5\" \"p6\" \"p7\" \"p8\" \"p9\" \"p10\" \"p11\" \"p12\"", true, 2, true)]
    public void What_is_not_searched_is_counted(string query, bool quoted, int ignored, bool searchable)
    {
        var parsed = LiteralQuery.Parse(query);

        Assert.Equal((quoted, ignored, searchable), (parsed.Quoted, parsed.Ignored, parsed.Searchable));
    }
}
