using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace AiOps.Mcp.Tests;

public class SingleEntryFormatterTests
{
    private sealed class Sink(TextWriter output) : ILogEventSink
    {
        private readonly SingleEntryFormatter _formatter = new();

        public void Emit(LogEvent logEvent) => _formatter.Format(logEvent, output);
    }

    private static string[] Lines(Action<Logger> write)
    {
        using var output = new StringWriter();
        using (var logger = new LoggerConfiguration().WriteTo.Sink(new Sink(output)).CreateLogger())
            write(logger);
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    [InlineData("\u2028")]
    [InlineData("\u0085")]
    public void Caller_text_cannot_start_an_entry_of_its_own(string lineBreak)
    {
        var forged = $"x{lineBreak}2026-01-01 00:00:00.000 +00:00 [INF] get_events servers=dc01";

        var message = Lines(l => l.Information("filter={Filter}", forged));
        var exception = Lines(l => l.Error(new InvalidOperationException(forged), "Tool failed"));

        Assert.Single(message, line => !line.StartsWith(' '));
        Assert.Single(exception, line => !line.StartsWith(' '));
        Assert.Contains(message, line => line.StartsWith("    2026-01-01", StringComparison.Ordinal));
    }

    [Fact]
    public void An_ordinary_entry_keeps_its_shape()
    {
        var line = Assert.Single(Lines(l => l.Information("get_events servers={Count}", 3)));

        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[INF\] get_events servers=3$", line);
    }
}
