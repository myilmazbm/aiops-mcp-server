using System.Text.RegularExpressions;

namespace AiOps.Mcp.Inventory.Search;

/// <summary>
/// The words that one stored package, service or port must contain. Each text in quotes is a
/// phrase, and several phrases are alternatives. Without quotes the whole query is one phrase:
/// "log4j" works, and a sentence fits nothing, so that no list of stop words is needed.
/// </summary>
internal sealed partial class LiteralQuery
{
    private const int MaxPhrases = 10;
    private const int MaxWords = 10;
    private readonly List<string[]> _phrases;

    private LiteralQuery(List<string[]> phrases, bool quoted, int ignored)
        => (_phrases, Quoted, Ignored) = (phrases, quoted, ignored);

    public bool Quoted { get; }

    /// <summary>Phrases that are not searched: too many, too long, or a single letter.</summary>
    public int Ignored { get; }

    public bool Searchable => _phrases.Count > 0;

    public static LiteralQuery Parse(string query)
    {
        var quotes = QuotedText().Matches(query).Select(m => m.Groups[1].Value).ToList();
        var texts = quotes.Count > 0 ? quotes : [query];
        var phrases = texts.Take(MaxPhrases).Select(Words)
            // One letter would fit everything; a phrase that is too long is a sentence.
            .Where(w => w.Length <= MaxWords && w.Any(x => x.Length > 1 || char.IsAsciiDigit(x[0]))).ToList();
        return new LiteralQuery(phrases, quotes.Count > 0, texts.Count - phrases.Count);
    }

    /// <summary>Whether any phrase fits the entry.</summary>
    /// <param name="fitting">Gets the numbers of the phrases that do.</param>
    public bool Fits(string name, string? version, HashSet<int> fitting)
    {
        var any = false;
        for (var i = 0; i < _phrases.Count; i++)
        {
            if (!_phrases[i].All(w => Fits(w, name, version)))
                continue;
            fitting.Add(i);
            any = true;
        }

        return any;
    }

    private static string[] Words(string phrase)
        => phrase.Split([' ', '\t', '\r', '\n', ',', ';', '/'], StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(SplitVersion).Select(w => w.Trim('.', ':', '?', '!', '(', ')', '"')).Where(w => w.Length > 0)
            .Take(MaxWords + 1).ToArray();

    /// <summary>"openssl-1.1.1k" is how rpm writes a package and its version.</summary>
    private static string[] SplitVersion(string word)
    {
        for (var i = 1; i < word.Length - 1; i++)
        {
            if (word[i] == '-' && char.IsAsciiDigit(word[i + 1]))
                return [word[..i], word[(i + 1)..]];
        }

        return [word];
    }

    /// <summary>
    /// A word that starts with a digit is a number: "80" must not fit 8080, nor "3" version 1.3.
    /// It stands alone in the name or begins the version, whose epoch ("1:") nobody types.
    /// </summary>
    private static bool Fits(string word, string name, string? version)
    {
        if (!char.IsAsciiDigit(word[0]))
            return name.Contains(word, StringComparison.OrdinalIgnoreCase);

        for (var i = name.IndexOf(word, StringComparison.OrdinalIgnoreCase); i >= 0; i = name.IndexOf(word, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            if ((i == 0 || !char.IsAsciiDigit(name[i - 1])) && Ends(name, i + word.Length))
                return true;
        }

        if (version is null)
            return false;
        var epoch = version.IndexOf(':');
        return Starts(version, word) || (epoch > 0 && Starts(version[(epoch + 1)..], word));

        static bool Starts(string text, string word)
            => text.StartsWith(word, StringComparison.OrdinalIgnoreCase) && Ends(text, word.Length);
        static bool Ends(string text, int index) => index == text.Length || !char.IsAsciiDigit(text[index]);
    }

    /// <summary>The apostrophe in "8443'te" is not a quote.</summary>
    [GeneratedRegex("""(?<!\w)["'`“”„«]([^"'`“”„«»]+)["'`“”»](?!\w)""")]
    private static partial Regex QuotedText();
}
