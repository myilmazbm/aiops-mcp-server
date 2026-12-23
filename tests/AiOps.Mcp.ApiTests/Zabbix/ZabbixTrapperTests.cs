using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AiOps.Mcp.ApiTests.Zabbix;

/// <summary>Offline: a mistake in the sender would otherwise look like a defect of the server or of the tools.</summary>
public class ZabbixTrapperTests
{
    private static readonly (DateTimeOffset, string)[] TwoValues =
        [(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), "1"), (DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_060_250), "2")];

    [Fact]
    public void Frame_counts_bytes_not_characters()
    {
        Assert.Equal("5A425844" + "01" + "04000000" + "00000000" + "22C3BC22", Convert.ToHexString(ZabbixTrapper.Frame("\"ü\"")));
    }

    [Fact]
    public void Outcome_is_read_from_the_info_text()
    {
        Assert.Equal(new ZabbixTrapper.Outcome(2, 1, 3), ZabbixTrapper.ParseOutcome(Answer(2, 1)));
        Assert.Throws<InvalidDataException>(() => ZabbixTrapper.ParseOutcome(""));
        Assert.Throws<InvalidDataException>(() => ZabbixTrapper.ParseOutcome("""{"response":"failed","info":"cannot parse"}"""));
    }

    [Fact]
    public async Task Refused_values_are_sent_again()
    {
        using var server = new FakeServer(Answer(0, 2), Answer(2, 0));

        await server.Trapper.DeliverAsync("srv", "key", TwoValues);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(server.Requests[0].Split("}]")[0], server.Requests[1].Split("}]")[0]);
        Assert.Contains("""{"host":"srv","key":"key","value":"1","clock":1700000000,"ns":0}""", server.Requests[0]);
        Assert.Contains("""{"host":"srv","key":"key","value":"2","clock":1700000060,"ns":250000000}""", server.Requests[0]);
    }

    [Fact]
    public async Task Partly_accepted_values_are_not_sent_again()
    {
        using var server = new FakeServer(Answer(1, 1), Answer(2, 0));

        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Trapper.DeliverAsync("srv", "key", TwoValues));

        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Heartbeat_needs_no_answer()
    {
        using var server = new FakeServer("");

        await server.Trapper.HeartbeatAsync("srv", 5);

        Assert.Equal("""{"request":"active check heartbeat","host":"srv","heartbeat_freq":5}""", Assert.Single(server.Requests));
    }

    private static string Answer(int processed, int failed)
        => $$"""{"response":"success","info":"processed: {{processed}}; failed: {{failed}}; total: {{processed + failed}}; seconds spent: 0.000055"}""";

    /// <summary>Gives one answer per connection; an empty one closes the connection.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeServer(params string[] answers)
        {
            _listener.Start();
            _ = ServeAsync(answers);
        }

        public List<string> Requests { get; } = [];

        public ZabbixTrapper Trapper => new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, TimeSpan.FromMilliseconds(10));

        public void Dispose() => _listener.Dispose();

        private async Task ServeAsync(string[] answers)
        {
            foreach (var answer in answers)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var header = new byte[13];
                await stream.ReadExactlyAsync(header);
                var body = new byte[BitConverter.ToUInt32(header, 5)];
                await stream.ReadExactlyAsync(body);
                Requests.Add(Encoding.UTF8.GetString(body));
                if (answer.Length > 0)
                    await stream.WriteAsync(ZabbixTrapper.Frame(answer));
            }
        }
    }
}
