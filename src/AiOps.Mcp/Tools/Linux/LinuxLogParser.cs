using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOps.Contracts;

namespace AiOps.Mcp.Tools.Linux;

/// <summary>Reads the reduced journal entries of the role, one JSON object per row.</summary>
internal static partial class LinuxLogParser
{
    public static readonly string[] Priorities = ["emerg", "alert", "crit", "err", "warning", "notice", "info", "debug"];

    /// <summary>The longest name systemd accepts for a unit.</summary>
    private const int MaxUnitLength = 255;
    /// <summary>The sender of an entry chooses this name; it must not carry more text than the message may.</summary>
    private const int MaxSourceLength = 100;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Returns null for a row that is not a journal entry.</summary>
    public static LinuxLogEntry? Parse(string row, int maxMessageLength)
    {
        try
        {
            using var document = JsonDocument.Parse(row);
            var entry = document.RootElement;
            if (!long.TryParse(Text(entry, "__REALTIME_TIMESTAMP"), NumberStyles.None, CultureInfo.InvariantCulture, out var microseconds)
                || microseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() * 1000)
                return null;

            var pid = Number(entry, "_PID");
            return new LinuxLogEntry
            {
                Time = DateTimeOffset.UnixEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond),
                Priority = Number(entry, "PRIORITY") is >= 0 and <= 7 and var priority ? Priorities[priority] : null,
                // Messages of systemd about a unit carry it in UNIT; _SYSTEMD_UNIT is then systemd's own.
                // Any process can send a field UNIT, but only journald sets the names that start with "_".
                Unit = Cut((pid == 1 ? Text(entry, "UNIT") : null) ?? Text(entry, "_SYSTEMD_UNIT"), MaxUnitLength),
                Source = Cut(Text(entry, "SYSLOG_IDENTIFIER") ?? Text(entry, "_COMM"), MaxSourceLength),
                Pid = pid,
                Message = Cut(Text(entry, "MESSAGE") is { } message ? TerminalSequence().Replace(message, string.Empty) : null, maxMessageLength),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Cut(string? text, int length) => text is null ? null : TextUtil.Truncate(text, length);

    private static int? Number(JsonElement entry, string field)
        => int.TryParse(Text(entry, field), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string? Text(JsonElement entry, string field)
    {
        if (!entry.TryGetProperty(field, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Array)
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        // journalctl writes text that is not UTF-8, or has control characters such as terminal
        // colors, as a list of bytes.
        var bytes = value.EnumerateArray().Select(b => b.TryGetByte(out var x) ? x : (byte)'?').ToArray();
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // The fleet is Turkish: a program that does not write UTF-8 writes Latin-5. But the role
            // cuts long lists, never below 390 bytes, and may have split a UTF-8 character there.
            var utf8 = Encoding.UTF8.GetString(bytes);
            var intact = bytes.Length > 390 ? utf8.TrimEnd('\uFFFD') : utf8;
            return intact.Contains('\uFFFD')
                ? CodePagesEncodingProvider.Instance.GetEncoding("iso-8859-9")!.GetString(bytes)
                : intact;
        }
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex TerminalSequence();
}
