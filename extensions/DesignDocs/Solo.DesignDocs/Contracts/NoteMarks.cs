namespace Solo.DesignDocs.Contracts;

/// <summary>
/// Finds what a note embeds and links to, in one pass over it.
/// </summary>
/// <remarks>
/// By hand and not with a pattern: anyone who writes a note can write one that has a pattern read on to its
/// end from every mark in it, which takes minutes for a megabyte. Here each search goes on from where the
/// last one of its kind ended.
/// </remarks>
public static class NoteMarks
{
    /// <summary>
    /// The targets of <c>![[target]]</c>, <c>![alt](target "title")</c> and <c>![alt](&lt;target&gt; "title")</c>, as written.
    /// </summary>
    public static IEnumerable<string> Embeds(string text)
    {
        var bracket = new Ahead(text, c => c == ']');
        var angle = new Ahead(text, c => c == '>');
        var stop = new Ahead(text, c => c == ')' || char.IsWhiteSpace(c));
        var (afterAngle, afterPlain) = (new Title(text), new Title(text));
        for (var at = Mark(text, "![", 0); at >= 0;)
        {
            var close = bracket.From(at + 2);
            var end = -1;
            if (text[Math.Min(at + 2, text.Length - 1)] == '[' && close > at + 3 && Is(text, close + 1, ']'))
            {
                yield return text[(at + 3)..close];
                end = close + 2;
            }
            else if (Is(text, close + 1, '('))
            {
                var target = close + 2;
                if (Is(text, target, '<') && angle.From(target + 1) is var shut && shut > target + 1 && shut < text.Length && afterAngle.End(shut + 1) is >= 0 and var angled)
                {
                    yield return text[(target + 1)..shut];
                    end = angled;
                }
                else if (stop.From(target) is var last && last > target && afterPlain.End(last) is >= 0 and var plain)
                {
                    yield return text[target..last];
                    end = plain;
                }
            }

            at = Mark(text, "![", end < 0 ? at + 2 : end);
        }
    }

    /// <summary>The names in <c>[[name#heading|alias]]</c>, without what is embedded.</summary>
    public static IEnumerable<string> Links(string text)
    {
        var bracket = new Ahead(text, c => c == ']');
        for (var at = Mark(text, "[[", 0); at >= 0;)
        {
            var next = at + 1;
            var close = bracket.From(at + 2);
            if ((at == 0 || text[at - 1] != '!') && Is(text, close + 1, ']'))
            {
                var name = text.AsSpan(at + 2, close - at - 2);
                if (name.IndexOfAny('#', '|') is >= 0 and var cut) name = name[..cut];
                if (name.Length > 0)
                {
                    yield return name.ToString();
                    next = close + 2;
                }
            }

            at = Mark(text, "[[", next);
        }
    }

    private static int Mark(string text, string mark, int from) => from >= text.Length ? -1 : text.IndexOf(mark, from, StringComparison.Ordinal);
    private static bool Is(string text, int at, char c) => at < text.Length && text[at] == c;

    /// <summary>Where the next of something is. Asked from further and further on, it reads the text once.</summary>
    private sealed class Ahead(string text, Func<char, bool> stops)
    {
        private int _at = -1;

        /// <summary>The length of the text when there is none.</summary>
        public int From(int from)
        {
            if (_at < from)
            {
                _at = from;
                while (_at < text.Length && !stops(text[_at])) _at++;
            }

            return Math.Min(_at, text.Length);
        }
    }

    /// <summary>The end of an embed: a title if there is one, and the bracket that closes it.</summary>
    private sealed class Title(string text)
    {
        private readonly Ahead _word = new(text, c => !char.IsWhiteSpace(c)), _quote = new(text, c => c == '"');

        public int End(int from)
        {
            if (Is(text, from, ')')) return from + 1;
            var open = _word.From(from);
            if (open == from || !Is(text, open, '"')) return -1;
            var close = _quote.From(open + 1);
            return Is(text, close + 1, ')') ? close + 2 : -1;
        }
    }
}
