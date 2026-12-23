using System.Text.RegularExpressions;

namespace AiOps.Mcp.Inventory.Search;

/// <summary>
/// The words that one stored package, service or port must contain. Each text in quotes is a
/// phrase, and several phrases are alternatives. Without quotes a short query such as "log4j"
/// is one phrase, and a longer one is a question, which is not searched literally.
/// </summary>
internal sealed partial class LiteralQuery
{
    public const int MaxPhrases = 10;
    private const int MaxWords = 10;
    /// <summary>A sentence fits nothing, and looking for it would read the snapshots of the whole fleet.</summary>
    private const int MaxWordsWithoutQuotes = 3;
    /// <summary>The caller chooses the text, and every split is compared with every package.</summary>
    private const int MaxSplits = 10;

    private readonly List<(string Text, Word[] Words)> _phrases;

    private LiteralQuery(List<(string Text, Word[] Words)> phrases, bool quoted, int ignored)
        => (_phrases, Quoted, Ignored) = (phrases, quoted, ignored);

    /// <param name="Splits">The ways to read the text as the name and the version of a package.</param>
    private readonly record struct Word(string Text, (string Name, string Version)[] Splits);

    public bool Quoted { get; }

    /// <summary>Phrases that are not searched: too many, too long, or a single letter.</summary>
    public int Ignored { get; }

    public bool Searchable => _phrases.Count > 0;

    /// <summary>The phrases that are searched, as the caller wrote them.</summary>
    public IReadOnlyList<string> Texts => _phrases.ConvertAll(p => p.Text);

    public static LiteralQuery Parse(string query)
    {
        var quotes = QuotedText().Matches(query).Select(m => m.Groups["text"].Value).ToList();
        var texts = quotes.Count > 0 ? quotes : [query];
        var maxWords = quotes.Count > 0 ? MaxWords : MaxWordsWithoutQuotes;
        var phrases = texts.Take(MaxPhrases).Select(t => (Text: t.Trim(), Words: Words(t)))
            // One letter would fit everything; a phrase that is too long is a sentence.
            .Where(p => p.Words.Length <= maxWords && p.Words.Any(w => w.Text.Length > 1 || char.IsAsciiDigit(w.Text[0]))).ToList();
        return new LiteralQuery(phrases, quotes.Count > 0, texts.Count - phrases.Count);
    }

    /// <summary>The phrases that fit the entry, one bit for each in the order of <see cref="Texts"/>; 0 when none does.</summary>
    public int Fits(string name, string? version)
    {
        var fitting = 0;
        for (var i = 0; i < _phrases.Count; i++)
        {
            if (_phrases[i].Words.All(w => Fits(w, name, version)))
                fitting |= 1 << i;
        }

        return fitting;
    }

    private static Word[] Words(string phrase)
        => phrase.Split([' ', '\t', '\r', '\n', ',', ';', '/'], StringSplitOptions.RemoveEmptyEntries)
            // The dot at the end belongs to the sentence, the one in front to .NET.
            .Select(w => w.TrimStart(':', '?', '!', '(', ')', '"').TrimEnd('.', ':', '?', '!', '(', ')', '"'))
            .Select(w => NotStored().Replace(w, string.Empty)).Where(w => w.Length > 0)
            .Take(MaxWords + 1).Select(w => new Word(w, Splits(w))).ToArray();

    /// <summary>
    /// "java-17-openjdk-17.0.9" is how rpm writes a package and its version. Any hyphen before a
    /// digit can be the one between them. A word that starts with a digit has no name in it:
    /// "1.1.1k-12.el8_9" is a version with its release.
    /// </summary>
    private static (string Name, string Version)[] Splits(string word)
        => char.IsAsciiDigit(word[0]) ? [] : Enumerable.Range(1, Math.Max(0, word.Length - 2))
            .Where(i => word[i] == '-' && char.IsAsciiDigit(word[i + 1])).Take(MaxSplits)
            .Select(i => (word[..i], word[(i + 1)..])).ToArray();

    private static bool Fits(Word word, string name, string? version)
    {
        if (Fits(word.Text, name, version))
            return true;
        foreach (var split in word.Splits)
        {
            if (Fits(split.Name, name, version) && Fits(split.Version, name, version))
                return true;
        }

        return false;
    }

    /// <summary>
    /// A word that starts with a digit is a number: "80" must not fit 8080, nor "3" version 1.3.
    /// It stands alone in the name or begins the version after the epoch: "5" is not Docker 5:24.0.7.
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
        var start = version.IndexOf(':') + 1;
        return version.AsSpan(start).StartsWith(word, StringComparison.OrdinalIgnoreCase) && Ends(version, start + word.Length);

        static bool Ends(string text, int index) => index == text.Length || !char.IsAsciiDigit(text[index]);
    }

    /// <summary>
    /// The apostrophe in "8443'te" is not a quote. A double quote always is, also in front of a
    /// suffix: "nginx"li.
    /// </summary>
    [GeneratedRegex("""(?<!\w)(?:["“”„«](?<text>[^"'`“”„«»]+)["“”»]|['`](?<text>[^"'`“”„«»]+)['`](?!\w))""")]
    private static partial Regex QuotedText();

    /// <summary>
    /// What advisories and dnf write but the snapshot does not have: the architecture, and the
    /// epoch, which the Linux role reads from dpkg but not from rpm.
    /// </summary>
    [GeneratedRegex(@"(?<=^|-)\d+:(?=\d)|\.(?:x86_64|noarch|aarch64|i686|ppc64le|s390x)$")]
    private static partial Regex NotStored();
}
