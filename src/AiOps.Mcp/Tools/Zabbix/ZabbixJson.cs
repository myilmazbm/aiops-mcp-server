using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiOps.Mcp.Tools.Zabbix;

/// <summary>Zabbix answers with numbers as strings, times as unix seconds and "0" for "none".</summary>
internal static partial class ZabbixJson
{
    /// <summary>
    /// Item keys whose parameters are shown. Key parameters are free text and several built-in
    /// checks take a user name and password there (database plugins, ODBC), so everything not
    /// known to be harmless is cut. system.run is a command line and therefore not harmless.
    /// </summary>
    private static readonly string[] HarmlessKeys =
    [
        "agent.", "eventlog[", "icmpping", "kernel.", "log[", "logrt", "net.dns", "net.if.", "net.tcp.", "net.udp.",
        "perf_counter", "perf_instance", "proc.", "proc_info[", "sensor[", "service.info[", "service_state[",
        "system.", "vfs.", "vm.memory.", "web.test.", "zabbix[",
    ];

    public static string? Text(this JsonElement row, string property, int maxLength = 500)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(property, out var value))
            return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : TextUtil.Truncate(text, maxLength);
    }

    /// <summary>
    /// Text that can quote item keys: expressions, and the errors of triggers and items, where
    /// Zabbix repeats the failing function with its key. Cut last, so that no half parameter list remains.
    /// </summary>
    public static string? TextWithKeys(this JsonElement row, string property, int maxLength = 500)
        => DisplayExpression(row.Text(property, int.MaxValue)) is { } text ? TextUtil.Truncate(text, maxLength) : null;

    public static bool Flag(this JsonElement row, string property) => row.Text(property) == "1";

    /// <summary>An object id; null for the "0" Zabbix uses for "none".</summary>
    public static string? Id(this JsonElement row, string property) => row.Text(property) is { } id && id != "0" ? id : null;

    public static long Long(this JsonElement row, string property)
        => long.TryParse(row.Text(property), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : 0;

    public static double? Number(this JsonElement row, string property)
        => double.TryParse(row.Text(property), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    public static DateTimeOffset? Time(this JsonElement row, string property) => FromUnix(row.Long(property));

    public static DateTimeOffset? FromUnix(long seconds)
        => seconds > 0 && seconds < DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public static IEnumerable<JsonElement> Rows(this JsonElement row, string property)
        => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(property, out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray()
            : [];

    public static List<string> Names(this JsonElement row, string property)
        => row.Rows(property).Select(r => r.Text("name")).OfType<string>().ToList();

    public static List<string> Tags(this JsonElement row)
        => row.Rows("tags").Select(t => t.Text("value") is { } value ? $"{t.Text("tag")}:{value}" : t.Text("tag")).OfType<string>().ToList();

    public static string Severity(this JsonElement row, string property) => row.Text(property) switch
    {
        "1" => "information",
        "2" => "warning",
        "3" => "average",
        "4" => "high",
        "5" => "disaster",
        _ => "not classified",
    };

    public static string Availability(this JsonElement row, string property) => row.Text(property) switch
    {
        "1" => "available",
        "2" => "unavailable",
        _ => "unknown",
    };

    /// <summary>
    /// A storage period such as "7d", "3600" or "0" in seconds. Null when it is a user macro,
    /// which the API returns unresolved.
    /// </summary>
    public static long? Period(string? period)
    {
        if (string.IsNullOrEmpty(period))
            return null;
        var factor = period[^1] switch { 's' => 1, 'm' => 60, 'h' => 3600, 'd' => 86400, 'w' => 604800, _ => 0 };
        return long.TryParse(factor == 0 ? period : period[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value <= int.MaxValue
            ? value * Math.Max(factor, 1)
            : null;
    }

    public static string DisplayKey(string? key)
    {
        if (key is null)
            return "";
        var bracket = key.IndexOf('[', StringComparison.Ordinal);
        return bracket < 0 || IsHarmless(key) ? key : key[..bracket] + "[...]";
    }

    /// <summary>
    /// The same cut inside a trigger expression, where a key appears as /host/key[...]. Works on
    /// the expression alone: Zabbix has already expanded macros in the keys, so they no longer
    /// match what item.get returns.
    /// </summary>
    public static string? DisplayExpression(string? expression)
    {
        if (expression is null)
            return null;
        var result = new StringBuilder();
        var position = 0;
        while (KeyWithParameters().Match(expression, position) is { Success: true } match)
        {
            var bracket = match.Index + match.Length - 1;
            var end = EndOfParameters(expression, bracket);
            result.Append(expression, position, bracket - position)
                .Append(end > 0 && IsHarmless(match.Groups["key"].Value) ? expression[bracket..end] : "[...]");
            // Where the next key starts is unknown then, so nothing after this one can be shown.
            if (end < 0)
                return result.ToString();
            position = end;
        }

        return result.Append(expression, position, expression.Length - position).ToString();
    }

    /// <summary>
    /// Index after the closing bracket, or -1 if the parameters cannot be read. Follows the key
    /// parser of Zabbix (CItemKey.php), because reading on into the next key would show it: a
    /// parameter is a list in brackets, or quoted up to a quote without a backslash before it, or
    /// plain text up to ',' or ']', in which other brackets and quotes mean nothing.
    /// </summary>
    private static int EndOfParameters(string text, int bracket, bool nested = false)
    {
        var i = bracket;
        do
        {
            i = SkipSpaces(i + 1);
            if (i == text.Length)
                return -1;
            if (text[i] == '"')
            {
                do
                    i = text.IndexOf('"', i + 1);
                while (i > 0 && text[i - 1] == '\\');
                i = i < 0 ? -1 : SkipSpaces(i + 1);
            }
            else if (text[i] == '[')
            {
                i = nested ? -1 : EndOfParameters(text, i, nested: true);
                i = i < 0 ? -1 : SkipSpaces(i);
            }
            else
            {
                i = text.IndexOfAny([',', ']'], i);
            }
        }
        while (i >= 0 && i < text.Length && text[i] == ',');

        return i >= 0 && i < text.Length && text[i] == ']' ? i + 1 : -1;

        int SkipSpaces(int index)
        {
            while (index < text.Length && text[index] == ' ')
                index++;
            return index;
        }
    }

    private static bool IsHarmless(string key)
        => !key.StartsWith("system.run", StringComparison.Ordinal)
            && HarmlessKeys.Any(harmless => key.StartsWith(harmless, StringComparison.Ordinal));

    /// <summary>Whatever the host before the slash: in calculated items it can also be "*" or missing.</summary>
    [GeneratedRegex(@"/(?<key>[0-9A-Za-z_.-]+\[)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyWithParameters();
}
