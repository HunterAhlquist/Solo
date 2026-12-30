using System.Text.RegularExpressions;
using Solo.DesignDocs.Contracts;
namespace Solo.DesignDocs.Reading;

/// <summary>Reads a note's saved Markdown in parts, for a reader that can't take all of it at once.</summary>
public static partial class NoteText
{
    public const int DefaultPiece = 20_000;
    public const int MaximumPiece = 50_000;
    private const int MaximumSnippets = 3;
    private const int SnippetBefore = 80;
    private const int SnippetAfter = 160;

    [GeneratedRegex(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex Atx();
    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})(.*)$")]
    private static partial Regex Fence();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>
    /// The <c>#</c> headings outside fenced code, with where each starts.
    /// </summary>
    /// <remarks>
    /// Read from the text rather than from the note's saved headings, which a client fills in when it
    /// saves: an imported note nobody has opened has none. Underlined headings are left out. They are
    /// rare, telling them from a rule or front matter takes a whole parser, and the text still has them.
    /// </remarks>
    public static IReadOnlyList<TextHeadingDto> Headings(string markdown)
    {
        var found = new List<TextHeadingDto>();
        string? fence = null;
        var start = 0;
        while (start < markdown.Length)
        {
            var end = markdown.IndexOf('\n', start);
            if (end < 0) end = markdown.Length;
            var line = markdown[start..end].TrimEnd('\r');
            var mark = Fence().Match(line);
            if (fence is not null)
            {
                // Closed by the same mark, at least as long, with nothing after it.
                if (mark.Success && mark.Groups[1].Value.StartsWith(fence, StringComparison.Ordinal) &&
                    string.IsNullOrWhiteSpace(mark.Groups[2].Value)) fence = null;
            }
            // A backtick after the opening ones makes it inline code on a line of its own.
            else if (mark.Success && !(mark.Groups[1].Value[0] == '`' && mark.Groups[2].Value.Contains('`')))
                fence = mark.Groups[1].Value;
            else if (Atx().Match(line) is { Success: true } heading && heading.Groups[2].Value.Trim() is { Length: > 0 } text)
                found.Add(new(heading.Groups[1].Length, text, start));
            start = end + 1;
        }
        return found;
    }

    /// <summary>
    /// Where a piece begins and ends. It ends after a whole line when there is one in its second half,
    /// and never between the two halves of a surrogate pair.
    /// </summary>
    public static (int Start, int End) Piece(string text, int offset, int length)
    {
        var start = Boundary(text, Math.Clamp(offset, 0, text.Length));
        var end = (int)Math.Min((long)start + length, text.Length);
        if (end == text.Length) return (start, end);
        var line = text.LastIndexOf('\n', end - 1, end - start);
        if (line >= start + length / 2) return (start, line + 1);
        end = Boundary(text, end);
        // A piece has to move forward, or a reader following NextOffset would never finish.
        return (start, end > start ? end : Math.Min(start + 2, text.Length));
    }

    private static int Boundary(string text, int at) =>
        at > 0 && at < text.Length && char.IsLowSurrogate(text[at]) && char.IsHighSurrogate(text[at - 1]) ? at - 1 : at;

    /// <summary>
    /// What stands around the words, in the order of the text. Each word gets a snippet before any
    /// gets a second, so one common word can't use them all up.
    /// </summary>
    public static IReadOnlyList<NoteSnippetDto> Snippets(string text, IReadOnlyList<string> words)
    {
        var taken = new List<(int From, int To)>();
        var next = new int[words.Count];
        while (taken.Count < MaximumSnippets)
        {
            var before = taken.Count;
            for (var i = 0; i < words.Count && taken.Count < MaximumSnippets; i++)
            {
                if (NextUnseen(text, words[i], next[i], taken) is not { } at)
                {
                    next[i] = text.Length;
                    continue;
                }
                next[i] = at + words[i].Length;
                taken.Add((Boundary(text, Math.Max(0, at - SnippetBefore)), Boundary(text, Math.Min(text.Length, next[i] + SnippetAfter))));
            }
            if (taken.Count == before) break;
        }
        return taken.OrderBy(t => t.From).Select(t => new NoteSnippetDto(t.From,
            (t.From > 0 ? "…" : "") + Whitespace().Replace(text[t.From..t.To], " ").Trim() + (t.To < text.Length ? "…" : ""))).ToList();
    }

    /// <summary>Where a word next stands that no snippet shows yet.</summary>
    private static int? NextUnseen(string text, string word, int from, List<(int From, int To)> taken)
    {
        while (from < text.Length)
        {
            var at = text.IndexOf(word, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            var shown = taken.FindIndex(t => at >= t.From && at < t.To);
            if (shown < 0) return at;
            from = taken[shown].To;
        }
        return null;
    }
}
