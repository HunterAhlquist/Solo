using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Solo.Mcp.Rest;

namespace Solo.Mcp.Protocol;

public sealed partial class McpToolCatalog
{
    private const string NoteLink = "/docs/note/";

    [GeneratedRegex("^[A-Za-z0-9_-]{22,36}$")]
    private static partial Regex NoteKey();

    private static IEnumerable<McpTool> DesignDocsTools(SoloRestClient rest)
    {
        var project = Uuid("Project id");

        return
        [
            new McpTool("list_design_docs", "List design docs",
                "Lists every design doc of a project with its notes: path, link, length and last edit, without " +
                "their text. Design docs hold what the game is meant to be, where tasks hold the work. A closed " +
                "design doc is an archived one.",
                Schema(("projectId", project, true)),
                (args, ct) => rest.GetAsync(
                    $"{DesignDocsRoutes.Prefix}projects/{RequireGuid(args, "projectId")}/outline", ct),
                ReadOnly: true),

            new McpTool("search_design_docs", "Search design docs",
                "Finds the notes of a project's design docs that have every word, in their name or text, with a " +
                "few snippets of each. It matches words, not meaning: search for one or two likely ones, and try " +
                "others when nothing is found. A snippet's offset can be passed to read_design_doc.",
                Schema(
                    ("projectId", project, true),
                    ("query", Text("Words that must all be there, in any case and order"), true),
                    ("vaultId", Uuid("Only this design doc (a vault id from list_design_docs)"), false)),
                (args, ct) =>
                {
                    var path = $"{DesignDocsRoutes.Prefix}projects/{RequireGuid(args, "projectId")}/search" +
                        $"?q={Uri.EscapeDataString(RequireString(args, "query"))}";
                    return rest.GetAsync(OptionalGuid(args, "vaultId") is { } vault ? $"{path}&vaultId={vault}" : path, ct);
                },
                ReadOnly: true),

            new McpTool("read_design_doc", "Read a design doc",
                "Reads one note's Markdown, a piece at a time: when nextOffset isn't null, there is more from " +
                "there. Headings are listed with their offsets, to skip to one. Sketches and concept art appear " +
                "only as the name of an embed (![[…]]); what is drawn in them can't be read here. mayBeBehind " +
                "means someone was editing and their last changes may be missing.",
                Schema(
                    ("note", Text("The note: its id, or a link to it like /docs/note/… as found in tasks and other notes"), true),
                    ("offset", Integer("Where to start, from nextOffset, a heading or a snippet; omit for the beginning", 0), false)),
                (args, ct) => rest.GetAsync(
                    $"{DesignDocsRoutes.Prefix}notes/{RequireNoteKey(args, "note")}/text" +
                    $"?offset={OptionalInteger(args, "offset") ?? 0}", ct),
                ReadOnly: true),
        ];
    }

    /// <summary>
    /// A note's id or short key, out of whatever link it came in: relative, with an address in front, or
    /// with a heading behind.
    /// </summary>
    private static string RequireNoteKey(JsonObject args, string name)
    {
        var value = RequireString(args, name).Trim();
        var link = value.LastIndexOf(NoteLink, StringComparison.OrdinalIgnoreCase);
        var key = (link < 0 ? value : value[(link + NoteLink.Length)..]).Split('#', '?', '/')[0];
        // Checked here because it goes into a path: anything else could name another endpoint.
        return NoteKey().IsMatch(key)
            ? key
            : throw new McpToolException(
                $"\"{name}\" must be a note's id or a link like {NoteLink}AZ…, not \"{value}\". " +
                "Find notes with list_design_docs or search_design_docs.");
    }
}
