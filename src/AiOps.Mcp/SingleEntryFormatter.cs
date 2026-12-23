using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace AiOps.Mcp;

/// <summary>
/// Indents every line of a log entry after the first. Tool arguments come from an LLM that may
/// be repeating text it read somewhere, and they reach the log in messages and in exception
/// texts. With this, a line break in one of them cannot start something that looks like an
/// entry of its own: only real entries begin in the first column.
/// </summary>
public sealed class SingleEntryFormatter : ITextFormatter
{
    private const string Indent = "    ";

    private static readonly MessageTemplateTextFormatter Inner = new(
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
        System.Globalization.CultureInfo.InvariantCulture);

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var buffer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        Inner.Format(logEvent, buffer);

        // ReplaceLineEndings also knows a lone CR, form feed, NEL, LS and PS.
        var lines = buffer.ToString().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        output.WriteLine(string.Join(Environment.NewLine + Indent, lines));
    }
}
