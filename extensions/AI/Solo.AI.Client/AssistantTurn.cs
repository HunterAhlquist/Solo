using System.Text.RegularExpressions;
using MudBlazor;

namespace Solo.AI.Client;

/// <summary>One side's turn in the conversation, as it is shown.</summary>
public sealed class AssistantTurn(bool mine)
{
    public Guid Key { get; } = Guid.NewGuid();
    public bool Mine => mine;
    public List<AssistantBit> Bits { get; } = [];
    public string? Note { get; set; }
    public bool Failed { get; set; }

    public string Words => string.Join("\n\n", Bits.Where(b => b.Tool is null).Select(b => b.Text));

    public static AssistantTurn Asked(string text) => new(true) { Bits = { new AssistantBit { Text = text, Shown = text.Length } } };

    public static AssistantTurn From(AssistantMessageDto message)
    {
        var turn = new AssistantTurn(message.FromUser)
        {
            Note = message.State == AssistantMessageState.Stopped ? "Stopped." : message.Note,
            Failed = message.State == AssistantMessageState.Failed,
        };
        turn.Bits.AddRange(message.Parts.Select(p => new AssistantBit { Text = p.Text, Shown = p.Text.Length, Tool = p.Tool, Failed = p.Failed }));
        return turn;
    }
}

/// <summary>A stretch of a turn: words, as far as they have been said, or one thing that was looked up.</summary>
public sealed partial class AssistantBit
{
    public string? Id { get; init; }
    public string? Tool { get; init; }
    public string Text { get; set; } = "";
    public int Shown { get; set; }
    public bool Now { get; set; }
    public bool Failed { get; set; }

    /// <summary>
    /// The words so far as Markdown that stands on its own: emphasis that is still open is closed, or its
    /// marks would be on show until the end of it was said.
    /// </summary>
    public string Said
    {
        get
        {
            var said = Text[..Shown];
            if (Shown == Text.Length || Count(said, "```") % 2 == 1)
            {
                return said;
            }

            var line = said[(said.LastIndexOf('\n') + 1)..];
            said = said.TrimEnd('*', '`', '_');
            return said + (Count(line, "`") % 2 == 1 ? "`" : "") + (Count(line, "**") % 2 == 1 ? "**" : "");
        }
    }

    /// <summary>Goes on by about this many characters, and never stops inside a link: half of one is only punctuation.</summary>
    public int Advance(int by)
    {
        var from = Shown;
        var to = Math.Min(Text.Length, from + by);
        var link = Links().Matches(Text).FirstOrDefault(l => l.Index < to && l.Index + l.Length > to);
        to = link is null ? to : link.Index + link.Length;
        // Nor between the halves of one character.
        Shown = to < Text.Length && char.IsLowSurrogate(Text[to]) ? to + 1 : to;
        return Shown - from;
    }

    private static int Count(string text, string of) => (text.Length - text.Replace(of, "").Length) / of.Length;

    [GeneratedRegex(@"\|\|[^|\n]+\|\||\[[^\]\n]*\]\([^)\n]*\)")]
    private static partial Regex Links();
}

/// <summary>A picture for each thing the Assistant looks up, so that a list of them can be read at a glance.</summary>
public static class AssistantToolIcons
{
    public static string For(string? tool) => tool switch
    {
        "get_me" => Icons.Material.Filled.Person,
        "list_projects" => Icons.Material.Filled.FolderCopy,
        "get_project_overview" => Icons.Material.Filled.Checklist,
        "list_members" => Icons.Material.Filled.People,
        "list_boards" => Icons.Material.Filled.ViewKanban,
        "list_epics" => Icons.Material.Filled.Flag,
        "list_epic_groups" => Icons.Material.Filled.Layers,
        "list_labels" => Icons.Material.Filled.Label,
        "list_tasks" => Icons.Material.Filled.FormatListBulleted,
        "get_task" => Icons.Material.Filled.Assignment,
        "list_task_comments" => Icons.Material.Filled.Comment,
        "list_design_docs" => Icons.Material.Filled.MenuBook,
        "search_design_docs" => Icons.Material.Filled.ManageSearch,
        "read_design_doc" => Icons.Material.Filled.Article,
        "view_design_doc_picture" => Icons.Material.Filled.Image,
        // One that a newer server half has and this page hasn't heard of.
        _ => Icons.Material.Filled.Search,
    };
}
