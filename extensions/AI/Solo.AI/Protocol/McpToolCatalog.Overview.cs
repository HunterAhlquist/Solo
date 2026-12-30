using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Solo.AI.Rest;
using Solo.Shared;

namespace Solo.AI.Protocol;

public sealed partial class McpToolCatalog
{
    private const int DescriptionStart = 300;

    // How a description links a task; the client draws it as a chip. Bare serials are left alone, since
    // a date like 2026-12-28 has the same shape.
    [GeneratedRegex(@"\|\|\s*([A-Za-z0-9]{1,8}-[A-Za-z0-9]{1,8}-[0-9]{1,9})\s*\|\|")]
    private static partial Regex TaskMention();
    [GeneratedRegex("/docs/note/[A-Za-z0-9_-]{22,36}")]
    private static partial Regex NoteMention();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static McpTool OverviewTool(SoloRestClient rest) =>
        new("get_project_overview", "Get a project overview",
            "Everything unfinished in a project in one call: its open boards, their epics in the order of the " +
            "board (epics of one group stand together, and groups are often phases), and each unfinished task in " +
            "rank order with its serial, status, assignees, label, dates, sub-task count and the start of its " +
            "description. mentions and notes are the tasks and design docs the whole description links to. " +
            "Finished tasks are only counted. Start here for what to do next, then read what matters with " +
            "get_task and list_task_comments.",
            Schema(("projectId", Uuid("Project id"), true)),
            (args, ct) => ReadOverviewAsync(rest, RequireGuid(args, "projectId"), ct),
            ReadOnly: true);

    // REST-only shapes, for the same reason as the epic groups': an older host answers without the newer
    // members, and a shape of its own reads that as absent instead of failing to load.
    private sealed record OverviewProject(Guid Id, string Name, string Alias, List<OverviewMember>? Members);
    private sealed record OverviewMember(Guid? UserId, string? DisplayName);
    private sealed record OverviewBoardEntry(Guid Id, string Name, bool IsOpen);
    private sealed record OverviewNamed(Guid Id, string Name, decimal Rank);
    private sealed record OverviewEpic(Guid Id, string Name, string? Description, decimal Rank, Guid? GroupId);
    private sealed record OverviewSubTask(bool IsFinished);
    private sealed record OverviewTask(Guid Id, Guid? EpicId, int Number, string Name, Guid? LabelId, string? Description,
        TaskState Status, DateTime CreatedAt, DateOnly? DeadlineAt, DateOnly? StartAt, decimal Rank,
        List<Guid>? AssigneeIds, List<OverviewSubTask>? SubTasks);
    private sealed record OverviewLabel(Guid Id, string Name);
    private sealed record OverviewBoard(Guid Id, string Name, string Alias, List<OverviewEpic>? Epics,
        List<OverviewTask>? Tasks, List<OverviewLabel>? Labels, List<OverviewNamed>? Groups);

    [GeneratedRegex(@"\S@\S")]
    private static partial Regex Address();

    /// <summary>
    /// What to call someone. Null when they have no name, and when it is an email address, as some sign-in
    /// providers give for those: this goes among other text, where nobody who withholds those would find it.
    /// </summary>
    internal static string? NameOf(string? displayName) =>
        string.IsNullOrWhiteSpace(displayName) || Address().IsMatch(displayName) ? null : displayName;

    private static async Task<JsonNode?> ReadOverviewAsync(SoloRestClient rest, Guid projectId, CancellationToken ct)
    {
        var project = await rest.SendAsync<OverviewProject>(HttpMethod.Get, $"api/projects/{projectId}", null, ct)
            ?? throw new McpToolException("That project no longer exists.");
        var entries = await rest.SendAsync<List<OverviewBoardEntry>>(
            HttpMethod.Get, $"api/projects/{projectId}/boards", null, ct) ?? [];
        var people = (project.Members ?? []).Where(m => m.UserId is not null)
            .ToDictionary(m => m.UserId!.Value, m => NameOf(m.DisplayName) ?? $"a member without a name (userId {m.UserId})");

        var boards = new JsonArray();
        foreach (var entry in entries.Where(b => b.IsOpen))
        {
            // One at a time: each is a whole board, and the caller's rate limit counts them all.
            if (await rest.SendAsync<OverviewBoard>(HttpMethod.Get, $"api/boards/{entry.Id}", null, ct) is { } board)
            {
                boards.Add(Board(project.Alias, board, people));
            }
        }

        return new JsonObject
        {
            ["project"] = new JsonObject { ["id"] = project.Id.ToString(), ["name"] = project.Name, ["alias"] = project.Alias },
            ["boards"] = boards,
            // Named rather than left out in silence: "nothing on the art board" and "the art board is
            // closed" are different answers.
            ["closedBoards"] = new JsonArray(entries.Where(b => !b.IsOpen).Select(b => (JsonNode)JsonValue.Create(b.Name)).ToArray()),
        };
    }

    private static JsonObject Board(string projectAlias, OverviewBoard board, Dictionary<Guid, string> people)
    {
        var groups = (board.Groups ?? []).ToDictionary(g => g.Id);
        var labels = (board.Labels ?? []).ToDictionary(l => l.Id, l => l.Name);
        var tasks = (board.Tasks ?? []).ToLookup(t => t.EpicId);

        JsonArray Unfinished(Guid? epic) => new(tasks[epic].Where(t => t.Status != TaskState.Finished).OrderBy(t => t.Rank)
            .Select(t => (JsonNode)Entry(Aliases.Serial(projectAlias, board.Alias, t.Number), t, labels, people)).ToArray());
        int Finished(Guid? epic) => tasks[epic].Count(t => t.Status == TaskState.Finished);

        // Groups and ungrouped epics share the board's rank order; an epic in a group has its own within it.
        var epics = (board.Epics ?? [])
            .Select(e => (Epic: e, Group: e.GroupId is { } id ? groups.GetValueOrDefault(id) : null))
            .OrderBy(e => e.Group?.Rank ?? e.Epic.Rank).ThenBy(e => e.Group?.Id).ThenBy(e => e.Epic.Rank);

        return new JsonObject
        {
            ["id"] = board.Id.ToString(),
            ["name"] = board.Name,
            ["epics"] = new JsonArray(epics.Select(e => (JsonNode)Compact(
                ("id", e.Epic.Id.ToString()),
                ("name", e.Epic.Name),
                ("group", e.Group?.Name),
                ("description", Start(e.Epic.Description)),
                ("finishedTasks", Finished(e.Epic.Id)),
                ("tasks", Unfinished(e.Epic.Id)))).ToArray()),
            ["withoutEpic"] = new JsonObject { ["finishedTasks"] = Finished(null), ["tasks"] = Unfinished(null) },
        };
    }

    private static JsonObject Entry(
        string serial, OverviewTask task, Dictionary<Guid, string> labels, Dictionary<Guid, string> people)
    {
        var description = task.Description ?? "";
        var subTasks = task.SubTasks ?? [];
        return Compact(
            // The serial stands in for the id: every task tool takes it.
            ("serial", serial),
            ("name", task.Name),
            ("status", task.Status.ToString()),
            ("assignees", List((task.AssigneeIds ?? []).Select(id => people.GetValueOrDefault(id, "someone who left the project")))),
            ("label", task.LabelId is { } label ? labels.GetValueOrDefault(label) : null),
            ("startAt", task.StartAt?.ToString("yyyy-MM-dd")),
            ("deadlineAt", task.DeadlineAt?.ToString("yyyy-MM-dd")),
            ("createdAt", task.CreatedAt.ToString("yyyy-MM-dd")),
            ("subTasks", subTasks.Count > 0 ? $"{subTasks.Count(s => s.IsFinished)} of {subTasks.Count} finished" : null),
            ("description", Start(description)),
            ("mentions", List(TaskMention().Matches(description).Select(m => m.Groups[1].Value.ToUpperInvariant())
                .Where(s => s != serial))),
            ("notes", List(NoteMention().Matches(description).Select(m => m.Value))));
    }

    private static string? Start(string? text)
    {
        var line = Whitespace().Replace(text ?? "", " ").Trim();
        if (line.Length <= DescriptionStart)
        {
            return line.Length > 0 ? line : null;
        }

        // Not between the halves of a surrogate pair, which JSON can't carry alone.
        return line[..(char.IsHighSurrogate(line[DescriptionStart - 1]) ? DescriptionStart - 1 : DescriptionStart)] + "…";
    }

    private static JsonArray? List(IEnumerable<string> values)
    {
        var distinct = values.Distinct(StringComparer.Ordinal).Select(v => (JsonNode)JsonValue.Create(v)).ToArray();
        return distinct.Length > 0 ? new JsonArray(distinct) : null;
    }

    /// <summary>Leaves out what isn't there: a board's worth of nulls costs the reader more than it says.</summary>
    private static JsonObject Compact(params (string Name, JsonNode? Value)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, value) in properties.Where(p => p.Value is not null))
        {
            result[name] = value;
        }

        return result;
    }
}
