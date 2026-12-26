using AiOps.Mcp.Inventory.Search;

namespace AiOps.Mcp.Tests;

public class LiteralQueryTests
{
    private static bool Fits(string query, string name, string? version) => LiteralQuery.Parse(query).Fits(name, version) != 0;

    [Theory]
    [InlineData("\"openssl 1.1.1\"", "openssl-libs", "1:1.1.1k-12.el8_9")]
    [InlineData("\"openssl 3\"", "openssl", "3.0.7-1")]
    [InlineData("\"openssl-1.1.1k\"", "openssl-libs", "1:1.1.1k-12.el8_9")]
    [InlineData("\"openssl-1.1.1k-12.el8_9\"", "openssl-libs", "1:1.1.1k-12.el8_9")]
    // A version with its release, as the tool, dnf, apt and advisories write it. The Linux role
    // reads the epoch from dpkg but not from rpm.
    [InlineData("\"openssl-libs 1.1.1k-12.el8_9\"", "openssl-libs", "1.1.1k-12.el8_9")]
    [InlineData("\"openssl 1:1.1.1k-12.el8_9\"", "openssl", "1.1.1k-12.el8_9")]
    [InlineData("\"openssl-1:3.0.7-28.el9_4.x86_64\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"bash-0:4.4.20-5.el8.x86_64\"", "bash", "4.4.20-5.el8")]
    [InlineData("\"kernel 5.15.0-206\"", "kernel-uek", "5.15.0-206.153.7.el8uek")]
    [InlineData("\"curl 7.61.1-33\"", "curl", "7.61.1-33.el8")]
    [InlineData("\"openssl 1.1.1f-1ubuntu2.20\"", "openssl", "1.1.1f-1ubuntu2.20")]
    [InlineData("\"openssh-server 1:8.2p1-4ubuntu0.11\"", "openssh-server", "1:8.2p1-4ubuntu0.11")]
    [InlineData("\"openssh-server 8.2p1-4ubuntu0.11\"", "openssh-server", "1:8.2p1-4ubuntu0.11")]
    [InlineData("\"java-17-openjdk-17.0.9.0.9-2.el8\"", "java-17-openjdk", "17.0.9.0.9-2.el8")]
    [InlineData("\"java-1.8.0-openjdk-1.8.0.392\"", "java-1.8.0-openjdk", "1.8.0.392.b08-4.el8")]
    [InlineData("\"2015-2022\"", "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135", "14.38.33135.0")]
    [InlineData("\".NET\"", "Microsoft .NET Runtime - 8.0.1 (x64)", "64.4.23253")]
    [InlineData("is there \"openssl.\"", "openssl", "3")]
    [InlineData("\"openssl\"lı sunucular", "openssl", "3")]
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
    // Wildcards, as other tools and package managers take them.
    [InlineData("\"openssl*\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"*openssl*\"", "compat-openssl11", "1.1.1k-4.el9")]
    [InlineData("\"openssl-*\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"openssl*.x86_64\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"openssl 3.x\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"openssl 3.*\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"openssl 3.0.*\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"openssl-3.x\"", "openssl", "3.0.7-28.el9_4")]
    [InlineData("\"openssl 1.1.1*\"", "openssl", "1.1.1k-12.el8_9")]
    [InlineData("\"openssl-1.1.1*\"", "openssl", "1.1.10-1")]
    [InlineData("\"port 80*\"", "port 8080/tcp nginx.service", null)]
    [InlineData("\"openssl v3\"", "openssl", "3.0.7-28.el9_4")]
    public void Finds(string query, string name, string? version) => Assert.True(Fits(query, name, version));

    [Theory]
    [InlineData("\"openssl 1.1.1\"", "openssl", "1.1.10-1")]
    [InlineData("\"openssl 1.1.1\"", "openssl", "3.0.7-1")]
    [InlineData("\"openssl 3\"", "openssl", "1.1.1k-3.el8")]
    [InlineData("\"openssl 1.1.1k-1\"", "openssl", "1.1.1k-12.el8_9")]
    [InlineData("\"java-17-openjdk-11.0.2\"", "java-17-openjdk", "17.0.9.0.9-2.el8")]
    [InlineData("\"docker-ce 5\"", "docker-ce", "5:24.0.7-1~ubuntu.22.04~jammy")]
    [InlineData("\".NET\"", "NetworkManager", "1.46.0-1.el9")]
    [InlineData("\".NET\"", "Netlogon Netlogon", null)]
    [InlineData("\"8443\"", "port 18443/tcp nginx.service", null)]
    [InlineData("\"port 80\"", "port 8080/tcp nginx.service", null)]
    [InlineData("which servers have log4j installed", "log4j", "2")]
    [InlineData("which servers have log4j installed", "which", "2.21")]
    [InlineData("machines with certificates expiring soon", "ca-certificates", "2023.2")]
    [InlineData("8443'te dinleyen sunucular", "port 8443/tcp nginx.service", null)]
    [InlineData("\"openssl 3.x\"", "openssl", "1.1.1k-12.el8_9")]
    [InlineData("\"openssl 3.*\"", "openssl", "30.1")]
    [InlineData("\"v8\"", "vim", "8.2.2637-20.el9")]
    [InlineData("\"*\"", "bash", "5")]
    [InlineData("\"a\"", "a", null)]
    [InlineData("\"\"", "bash", null)]
    public void Does_not_find(string query, string name, string? version) => Assert.False(Fits(query, name, version));

    [Fact]
    public void Every_quoted_text_is_counted_by_itself()
    {
        var query = LiteralQuery.Parse("'bash' or 'openssl 3' or 'nginx' or \"sl\"");

        Assert.Equal(0b0100, query.Fits("nginx", "1.20"));
        Assert.Equal(0b0000, query.Fits("vim", "8"));
        Assert.Equal(0b1010, query.Fits("openssl", "3.0.7"));
        Assert.Equal(["bash", "openssl 3", "nginx", "sl"], query.Texts);
        Assert.Equal((true, 0, true), (query.Quoted, query.Ignored, query.Searchable));
    }

    [Theory]
    [InlineData("log4j", false, 0, true)]
    [InlineData("a", false, 1, false)]
    [InlineData("sql server 2019", false, 0, true)]
    // A question; looking for it would read every snapshot.
    [InlineData("web servers with PHP", false, 1, false)]
    [InlineData("\"web servers with PHP\"", true, 0, true)]
    [InlineData("one two three four five six seven eight nine ten eleven", false, 1, false)]
    [InlineData("\"x\" \"nginx\"", true, 1, true)]
    [InlineData("\"p1\" \"p2\" \"p3\" \"p4\" \"p5\" \"p6\" \"p7\" \"p8\" \"p9\" \"p10\" \"p11\" \"p12\"", true, 2, true)]
    public void What_is_not_searched_is_counted(string query, bool quoted, int ignored, bool searchable)
    {
        var parsed = LiteralQuery.Parse(query);

        Assert.Equal((quoted, ignored, searchable), (parsed.Quoted, parsed.Ignored, parsed.Searchable));
    }

    [Theory]
    [InlineData("\"openssl >= 3\"", true)]
    [InlineData("\"openssl>=3\"", true)]
    [InlineData("\"openssl=3.0.7\"", true)]
    [InlineData("\"openssl 3+\"", true)]
    [InlineData("\"python3*-devel\"", true)]
    [InlineData("\"port *443\"", true)]
    [InlineData("\"nginx\" \"openssl < 3\"", true)]
    [InlineData("\"*openssl*\" \"openssl 3.x\" \"openssl 1.1.1*\"", false)]
    [InlineData("\"libstdc++\" \"notepad++ 8.6\"", false)]
    [InlineData("is there \"openssl?\"", false)]
    public void A_pattern_that_is_not_understood_is_known(string query, bool expected)
        => Assert.Equal(expected, LiteralQuery.Parse(query).HasUnknownPattern);

    [Theory]
    [InlineData("\"port 161\"", true)]
    [InlineData("\"161/udp\"", true)]
    [InlineData("\"161\"", true)]
    [InlineData("\"nginx\" \"UDP 161\"", true)]
    [InlineData("\"port 8443/tcp\"", false)]
    [InlineData("\"nginx 1.20\" \"openssl 3\" \"1.1.1\"", false)]
    [InlineData("\"portainer\"", false)]
    public void A_text_that_can_mean_a_udp_port_is_known(string query, bool expected)
        => Assert.Equal(expected, LiteralQuery.Parse(query).CanMeanUdpPort);

    [Fact]
    public void A_text_made_of_hyphens_and_digits_costs_little()
    {
        var query = LiteralQuery.Parse($"\"a{string.Concat(Enumerable.Repeat("-1", 100_000))}\"");

        Assert.Equal(0, query.Fits("a-1", "1"));
    }
}
