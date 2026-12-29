using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Solo.AI.Assistant;

/// <summary>
/// Turns the serial numbers in an answer into links.
/// </summary>
/// <remarks>
/// Models can't be relied on to write <c>||SERIAL||</c>. A small one writes the serial with a hyphen
/// that doesn't break, or in backticks, or with one bar. So any serial that a tool returned during the
/// conversation is linked here, however it was written, and one that no tool has seen is left as it is:
/// the model may have made it up.
/// </remarks>
public sealed partial class SerialLinks
{
    [GeneratedRegex(@"(?<![A-Za-z0-9-])[A-Z0-9]{1,8}-[A-Z0-9]{1,8}-[1-9][0-9]{0,8}(?![0-9A-Za-z-])")]
    private static partial Regex Serial();

    // The hyphens models use: plain, U+2010, U+2011 which doesn't break, and the en dash.
    [GeneratedRegex(@"(?<![A-Za-z0-9|`‐‑–-])(?<open>`?\|{0,2})(?<serial>[A-Za-z0-9]{1,8}[-‐‑–][A-Za-z0-9]{1,8}[-‐‑–][1-9][0-9]{0,8})(?<close>\|{0,2}`?)(?![0-9A-Za-z|`])")]
    private static partial Regex Written();

    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _projects;
    private readonly StringBuilder _waiting = new();
    private char _last = ' ';

    /// <param name="projects">Project aliases. A date has the shape of a serial and this is what tells them apart.</param>
    public SerialLinks(IEnumerable<string> projects) => _projects = new(projects, StringComparer.OrdinalIgnoreCase);

    /// <summary>Learns the serials in something a tool returned, or that was said before.</summary>
    public void Learn(string? text)
    {
        foreach (Match match in Serial().Matches(text ?? ""))
        {
            if (_projects.Contains(match.Value.Split('-')[0]))
            {
                _known.Add(match.Value);
            }
        }
    }

    /// <summary>
    /// Links a piece of an answer, holding back the end of it that a serial could still be made of: one
    /// arrives in pieces. Only that, as not every language puts a space after a word.
    /// </summary>
    public string Next(string piece)
    {
        _waiting.Append(piece);
        var end = _waiting.Length;
        while (end > 0 && (char.IsAsciiLetterOrDigit(_waiting[end - 1]) || "|`-\u2010\u2011\u2013".Contains(_waiting[end - 1])))
        {
            end--;
        }

        if (end == _waiting.Length && end > 0 && char.IsHighSurrogate(_waiting[end - 1]))
        {
            end--; // Half a character.
        }

        var ready = _waiting.ToString(0, end);
        _waiting.Remove(0, end);
        return Link(ready);
    }

    /// <summary>What was held back.</summary>
    public string Rest()
    {
        var rest = Link(_waiting.ToString());
        _waiting.Clear();
        return rest;
    }

    private string Link(string text)
    {
        var before = _last;
        _last = text.Length > 0 ? text[^1] : _last;
        return Written().Replace(text, match =>
        {
            var serial = Regex.Replace(match.Groups["serial"].Value, "[‐‑–]", "-").ToUpperInvariant();
            if (!_known.Contains(serial))
            {
                return match.Value;
            }

            // Already the text of a link, or part of an address.
            return (match.Index > 0 ? text[match.Index - 1] : before) is '[' or '/' or '=' or '#' ? match.Value : $"||{serial}||";
        });
    }
}
