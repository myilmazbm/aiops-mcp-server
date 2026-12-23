namespace AiOps.Mcp.Tools.Linux;

/// <param name="Rows">Raw output lines of the tools on the target.</param>
/// <param name="Problem">Why the section is incomplete; rows may still be present.</param>
/// <param name="Truncated">The role cut off rows.</param>
public sealed record LinuxSection(IReadOnlyList<string> Rows, string? Problem = null, bool Truncated = false);

/// <summary>The answer of the aiops-reader role; the format is described at the top of that script.</summary>
public sealed class LinuxAnswer
{
    private const string Header = "aiops-reader 1";
    private readonly Dictionary<string, LinuxSection> _sections = new(StringComparer.Ordinal);
    private bool _complete;

    /// <summary>A section that the role did not deliver is returned empty, with a problem.</summary>
    public LinuxSection this[string name]
        => _sections.TryGetValue(name, out var section) ? section
            : new([], _complete ? "missing from the answer" : "cut off by the size limit of the answer");

    /// <summary>Returns null when the text is not an answer of the role.</summary>
    public static LinuxAnswer? Parse(string text)
    {
        // Only \n separates lines. Splitting on \r as well would let a log message start a line
        // of its own and pose as a section.
        var lines = text.Split('\n');
        if (lines.Length < 2 || lines[0] != Header)
            return null;

        var answer = new LinuxAnswer();
        string? name = null;
        var rows = new List<string>();
        string? problem = null;
        var truncated = false;

        // The last element is empty, or half a line when the size limit struck.
        foreach (var line in lines.AsSpan(1..^1))
        {
            switch (line)
            {
                case [' ', ..]:
                    rows.Add(line[1..]);
                    break;
                case ['!', ..]:
                    problem = line[1..].Trim();
                    break;
                case "~":
                    truncated = true;
                    break;
                case ['#', ..]:
                    Close();
                    name = line[1..];
                    break;
                case ".":
                    answer._complete = true;
                    break;
            }
        }

        // The size limit cuts the section that was being written.
        if (!answer._complete)
            truncated = true;
        Close();
        return answer;

        void Close()
        {
            if (name is not null)
                answer._sections[name] = new LinuxSection(rows, problem, truncated);
            rows = [];
            problem = null;
            truncated = false;
        }
    }
}
