using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Solo.AI.Rest;

namespace Solo.AI.Protocol;

public sealed partial class McpToolCatalog
{
    private const string NoteLink = "/docs/note/";

    [GeneratedRegex("^[A-Za-z0-9_-]{22,36}$")]
    private static partial Regex NoteKey();

    // How read_design_doc ends, by whether what a note embeds can be looked at as well.
    internal const string PicturesSeen = "; view_design_doc_picture shows what is in one.";
    internal const string PicturesUnseen = "; what is in them can't be seen here.";

    private static IEnumerable<McpTool> DesignDocsTools(SoloRestClient rest, bool pictures)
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
                "there. Headings are listed with their offsets, to skip to one. mayBeBehind means someone was " +
                "editing and their last changes may be missing. Images, sketches and concept art appear only as " +
                "the name of an embed (![[…]])" + (pictures ? PicturesSeen : PicturesUnseen),
                Schema(
                    ("note", Text("The note: its id, or a link to it like /docs/note/… as found in tasks and other notes"), true),
                    ("offset", Integer("Where to start, from nextOffset, a heading or a snippet; omit for the beginning", 0), false)),
                (args, ct) => rest.GetAsync(
                    $"{DesignDocsRoutes.Prefix}notes/{RequireNoteKey(args, "note")}/text" +
                    $"?offset={OptionalInteger(args, "offset") ?? 0}", ct),
                ReadOnly: true),

            // Another version's, on an instance that hasn't updated Design Docs yet.
            ..pictures ? [PictureTool(rest)] : (McpTool[])[],
        ];
    }

    private static McpTool PictureTool(SoloRestClient rest) => new("view_design_doc_picture", "Look at a design doc's picture",
        "Shows one image, sketch or concept art that a note embeds. Sketches are where levels, screens and " +
        "mechanics are drawn, often with nothing written about them, so look when a question could turn on one. " +
        "text has what a sketch's text boxes say. Pictures on the web can't be shown.",
        Schema(
            ("note", Text("The note that embeds it: its id, or a link to it like /docs/note/…"), true),
            ("name", Text("What stands in the embed, as read_design_doc has it: for ![[Arena.sketch]] it is Arena.sketch"), true)),
        (args, ct) => rest.GetAsync(
            $"{DesignDocsRoutes.Prefix}notes/{RequireNoteKey(args, "note")}/picture" +
            $"?name={Uri.EscapeDataString(EmbedName(RequireString(args, "name")))}", ct),
        ReadOnly: true, Shows: true);

    /// <summary>The name in an embed, also when it comes with the embed around it.</summary>
    internal static string EmbedName(string value)
    {
        var name = value.Trim();
        return name.StartsWith("![[", StringComparison.Ordinal) && name.EndsWith("]]", StringComparison.Ordinal) ? name[3..^2] : name;
    }

    /// <summary>
    /// A note's id or short key, out of whatever link it came in: relative, with an address in front, or
    /// with a heading behind.
    /// </summary>
    internal static string RequireNoteKey(JsonObject args, string name)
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
