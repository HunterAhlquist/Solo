using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.Extensions.Logging;
using Solo.AI.Data;
using Solo.AI.Protocol;
using Solo.AI.Rest;
using Solo.Extensibility;
using Solo.Shared;

namespace Solo.AI.Assistant;

/// <summary>
/// What a question is asked against: who is asking, when, and what they have open.
/// </summary>
/// <remarks>
/// It goes with the question and not into the instructions. Those have to be the same for every
/// question, or no provider can keep them from one to the next.
/// </remarks>
public sealed partial class AssistantContext(ISoloQuery query, McpToolCatalog catalog, ILogger<AssistantContext> logger)
{
    private const int MaxOpenTask = 12_000;

    [GeneratedRegex("^/projects/(?<project>[A-Za-z0-9]{1,8})(?:/boards/(?<board>[A-Za-z0-9]{1,8}))?/?$")]
    private static partial Regex BoardPage();

    [GeneratedRegex("^/docs/note/(?<note>[A-Za-z0-9_-]{22,36})/?$")]
    private static partial Regex NotePage();

    [GeneratedRegex("^/docs/(?<project>[A-Za-z0-9]{1,8})(?:/.*)?$")]
    private static partial Regex DocsPage();

    public async Task<AssistantScope> ScopeAsync(AssistantSettings settings, CancellationToken ct) =>
        new(await query.ProjectsAsync(ct), settings.ExcludedProjectIds);

    /// <param name="page">The page's address in the app, as the browser says. It chooses what is looked at and grants nothing.</param>
    /// <param name="forgotten">Whether some of what was said before is no longer sent.</param>
    public async Task<string> QuestionAsync(
        string question, string? page, bool forgotten, ExtensionCaller caller, AssistantScope scope, SerialLinks links, CancellationToken ct)
    {
        var about = new StringBuilder();
        about.Append("<context>\nAsked by ").Append(McpToolCatalog.NameOf(caller.DisplayName) ?? "a member who has no name in Solo")
            .Append(" on ").Append(DateTime.UtcNow.ToString("dddd, yyyy-MM-dd")).Append(" (UTC).\n");
        if (forgotten)
        {
            about.Append("Some of what was said earlier is left out, because it came from a project you can't read any more, or may have. If the question is about it, say so.\n");
        }

        try
        {
            await LookingAtAsync(about, page, scope, links, ct);
        }
        catch (Exception e) when (e is McpToolException or HttpRequestException)
        {
            // Deleted since the page was opened, or not theirs. The question can be answered without it.
            logger.LogDebug("The page a question was asked from couldn't be read: {Kind}.", e.GetType().Name);
        }

        return about.Append("</context>\n\n").Append(question).ToString();
    }

    private async Task LookingAtAsync(StringBuilder about, string? page, AssistantScope scope, SerialLinks links, CancellationToken ct)
    {
        if (page is not { Length: > 0 and <= 500 } || !Uri.TryCreate(new Uri("http://solo"), page, out var uri))
        {
            return;
        }

        if (NotePage().Match(uri.AbsolutePath) is { Success: true } note)
        {
            // Its address says nothing of the project it is in, and that decides whether the model may have it.
            var link = $"/docs/note/{note.Groups["note"].Value}";
            if (catalog.Find("read_design_doc") is not { } reader)
            {
                return;
            }

            var read = await reader.Handler(new System.Text.Json.Nodes.JsonObject { ["note"] = link }, ct);
            if (!Guid.TryParse(read?["projectId"]?.ToString(), out var home) || !scope.Allows(home))
            {
                about.Append("They have a design doc open that you can't read here, because its project is excluded from the Assistant or isn't theirs. If the question is about it, say so.\n");
                return;
            }

            scope.Reads(home);
            about.Append("They have a design doc open: ").Append(link).Append(". Read it with read_design_doc.\n");
            return;
        }

        var match = BoardPage().Match(uri.AbsolutePath);
        match = match.Success ? match : DocsPage().Match(uri.AbsolutePath);
        if (!match.Success)
        {
            return;
        }

        var project = scope.Find(match.Groups["project"].Value);
        if (project is null)
        {
            about.Append("They have a project open that you can't read here, because it is excluded from the Assistant or isn't theirs. If the question is about it, say so.\n");
            return;
        }

        scope.Reads(project.Id);
        about.Append($"They are looking at the project {project.Name} (alias {project.Alias}, projectId {project.Id})");
        if (match.Groups["board"] is not { Success: true } alias ||
            (await query.BoardsAsync(project.Id, ct)).FirstOrDefault(b => string.Equals(b.Alias, alias.Value, StringComparison.OrdinalIgnoreCase)) is not { } board)
        {
            about.Append(".\n");
            return;
        }

        about.Append($", board {board.Name} (alias {board.Alias}, boardId {board.Id}).\n");
        if (!int.TryParse(HttpUtility.ParseQueryString(uri.Query)["task"], out var number))
        {
            return;
        }

        // Read for the model, comments and all: a small one doesn't go looking for them, and they are
        // where a blocker is written down.
        var serial = Aliases.Serial(project.Alias, board.Alias, number);
        var args = new System.Text.Json.Nodes.JsonObject { ["taskId"] = serial };
        var task = AssistantTools.Impersonal(await catalog.Find("get_task")!.Handler(args, ct));
        var comments = AssistantTools.Impersonal(await catalog.Find("list_task_comments")!.Handler(args, ct));
        scope.Learn(task);
        links.Learn(serial);
        links.Learn(task?.ToJsonString());
        links.Learn(comments?.ToJsonString());
        about.Append($"\"This task\" is {serial}, which they have open:\n")
            .Append(AssistantTools.Cut(task?.ToJsonString() ?? "", MaxOpenTask))
            .Append("\nIts comments, oldest first:\n")
            .Append(AssistantTools.Cut(comments?.ToJsonString() ?? "[]", MaxOpenTask)).Append('\n');
    }
}
