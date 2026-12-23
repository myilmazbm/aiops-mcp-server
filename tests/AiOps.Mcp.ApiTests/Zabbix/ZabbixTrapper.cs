using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiOps.Mcp.ApiTests.Zabbix;

/// <summary>
/// Pushes values to a Zabbix server the way zabbix_sender does, which is the only way to choose
/// their time. Protocol: "ZBXD", flags 0x01, length and a reserved field (32 bit little endian
/// each), then JSON; one request per connection.
/// </summary>
internal sealed partial class ZabbixTrapper(string server, int port, TimeSpan? retryAfter = null)
{
    private const int HeaderLength = 13;
    private const int MaxAnswerLength = 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(90);
    private readonly TimeSpan _retryAfter = retryAfter ?? TimeSpan.FromSeconds(1);

    public readonly record struct Outcome(int Processed, int Failed, int Total);

    /// <summary>
    /// Sends the values of one item and repeats that until the server knows the item: a new one
    /// is refused until the next refresh of the configuration cache.
    /// </summary>
    public async Task DeliverAsync(string host, string key, params (DateTimeOffset At, string Value)[] values)
    {
        var giveUp = DateTimeOffset.UtcNow + DeliveryTimeout;
        while (true)
        {
            var outcome = await SendAsync(host, key, values);
            if (outcome.Failed == 0 && outcome.Processed == values.Length)
                return;

            // Sending the packet again would store the accepted part twice.
            if (outcome.Failed != outcome.Total)
                throw new InvalidOperationException($"Zabbix took only a part of the values of {host}:{key}: {outcome}.");
            if (DateTimeOffset.UtcNow >= giveUp)
                throw new TimeoutException($"Zabbix refused the values of {host}:{key} for {DeliveryTimeout.TotalSeconds:0} s: {outcome}.");
            await Task.Delay(_retryAfter);
        }
    }

    public async Task<Outcome> SendAsync(string host, string key, params (DateTimeOffset At, string Value)[] values)
    {
        var answer = await RequestAsync(new
        {
            request = "sender data",
            // With the fraction: of two values of an item at the same time the server drops one, and
            // Zabbix 8.0 is quick enough for a problem that starts and ends within a second.
            data = values.Select(v => new { host, key, value = v.Value, clock = v.At.ToUnixTimeSeconds(), ns = v.At.UtcTicks % TimeSpan.TicksPerSecond * 100 }),
            clock = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ns = 0,
        });
        return ParseOutcome(answer);
    }

    /// <summary>What an agent with active checks sends. The server does not answer it.</summary>
    public Task HeartbeatAsync(string host, int seconds)
        => RequestAsync(new { request = "active check heartbeat", host, heartbeat_freq = seconds });

    internal static byte[] Frame(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[HeaderLength + body.Length];
        "ZBXD\u0001"u8.CopyTo(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5), (uint)body.Length);
        body.CopyTo(frame, HeaderLength);
        return frame;
    }

    internal static Outcome ParseOutcome(string answer)
    {
        using var document = answer.Length > 0 ? JsonDocument.Parse(answer) : throw new InvalidDataException("Zabbix closed the connection without an answer.");
        var root = document.RootElement;
        if (root.GetProperty("response").GetString() != "success" || OutcomePattern().Match(root.GetProperty("info").GetString() ?? "") is not { Success: true } match)
            throw new InvalidDataException($"Unexpected answer to 'sender data': {answer}");
        return new Outcome(Number(match, 1), Number(match, 2), Number(match, 3));
    }

    private async Task<string> RequestAsync(object request)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout);
        using var client = new TcpClient();
        await client.ConnectAsync(server, port, timeout.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Frame(JsonSerializer.Serialize(request)), timeout.Token);

        var header = new byte[HeaderLength];
        var read = await stream.ReadAtLeastAsync(header, HeaderLength, throwOnEndOfStream: false, timeout.Token);
        if (read == 0)
            return "";
        if (read < HeaderLength || !header.AsSpan(0, 5).SequenceEqual("ZBXD\u0001"u8))
            throw new InvalidDataException($"Not a plain Zabbix frame: {Convert.ToHexString(header, 0, read)}");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(5));
        if (length > MaxAnswerLength)
            throw new InvalidDataException($"Zabbix announced an answer of {length} bytes.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, timeout.Token);
        return Encoding.UTF8.GetString(body);
    }

    private static int Number(Match match, int group) => int.Parse(match.Groups[group].Value, System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^processed: ([0-9]{1,9}); failed: ([0-9]{1,9}); total: ([0-9]{1,9});", RegexOptions.CultureInvariant)]
    private static partial Regex OutcomePattern();
}
