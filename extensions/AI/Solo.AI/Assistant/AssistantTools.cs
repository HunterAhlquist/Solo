using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Solo.AI.Protocol;
using Solo.AI.Rest;
using Solo.Shared;
using Solo.Shared.Dtos;

namespace Solo.AI.Assistant;

/// <summary>
/// The tools the Assistant has: MCP's own, but only the ones listed here, and only for projects that may
/// leave the instance.
/// </summary>
/// <remarks>
/// A list, and not "every read-only tool", so that a tool added later doesn't reach the Assistant without
/// anyone deciding it should. None of them changes anything and none fetches an address: what a task or a
/// note says is written by other people, and could try to talk the model into either.
/// </remarks>
public sealed class AssistantTools(McpToolCatalog catalog, SoloRestClient rest)
{
    public static readonly IReadOnlyList<string> Names =
    [
        "get_me", "list_projects", "get_project_overview", "list_members", "list_boards", "list_epics",
        "list_epic_groups", "list_labels", "list_tasks", "get_task", "list_task_comments",
        "list_design_docs", "search_design_docs", "read_design_doc",
    ];

    // As it is, without a \u for every accent and apostrophe: this is read by a model, and never by a page.
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>What there is to call. Design Docs' three are missing where the instance hasn't got it.</summary>
    public IList<AITool> Declarations() => Names.Select(catalog.Find).OfType<McpTool>()
        .Select(AITool (tool) => AIFunctionFactory.CreateDeclaration(
            tool.Name, tool.Description, JsonSerializer.SerializeToElement(tool.InputSchema)))
        .ToList();

    public sealed record Result(string Text, string Label, bool Failed = false);

    /// <summary>Runs one call. Never throws for something the model can act on; it is told instead.</summary>
    public async Task<Result> RunAsync(
        string name, IDictionary<string, object?>? arguments, AssistantScope scope, int limit, CancellationToken ct)
    {
        var args = JsonSerializer.SerializeToNode(arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
        var tool = Names.Contains(name) ? catalog.Find(name) : null;
        if (tool is null)
        {
            return new Result($"There is no tool called \"{name}\".", "Looked for something that isn't there", Failed: true);
        }

        try
        {
            await RequireAllowedAsync(name, args, scope, ct);
            var result = await tool.Handler(args, ct);
            result = name switch
            {
                "list_projects" => Allowed(result, scope),
                "read_design_doc" when scope.Restricted && !(Id(result?["projectId"]) is { } project && scope.Allows(project)) => throw Excluded(),
                _ => result,
            };
            scope.Learn(result);
            return new Result(Cut(result?.ToJsonString(Plain) ?? "null", limit), Label(name, args, scope, result));
        }
        catch (McpToolException e)
        {
            return new Result(e.Message, Describe(name, args, scope, null, "Couldn't read", "Couldn't search"), Failed: true);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new Result("Solo couldn't be asked just now. Try once more, or answer without it.", Describe(name, args, scope, null, "Couldn't read", "Couldn't search"), Failed: true);
        }
    }

    private static McpToolException Excluded() =>
        new("That project is excluded from the Assistant on this instance. Say so; there is no other way to read it.");

    /// <summary>
    /// Refuses a call about an excluded project before it is made. One whose project can't be told is
    /// refused as well.
    /// </summary>
    private async Task RequireAllowedAsync(string name, JsonObject args, AssistantScope scope, CancellationToken ct)
    {
        if (!scope.Restricted || name is "get_me" or "list_projects" or "read_design_doc")
        {
            return; // A note says which project it is in only once it is read, so that one is checked after.
        }

        var allowed = Text(args, "projectId") is { } project ? Guid.TryParse(project, out var projectId) && scope.Allows(projectId)
            : Text(args, "boardId") is { } board ? Guid.TryParse(board, out var boardId) && await BoardAsync(boardId)
            : Text(args, "taskId") is { } task && (Guid.TryParse(task, out var taskId)
                ? await rest.SendAsync<TaskDto>(HttpMethod.Get, $"api/tasks/{taskId}", null, ct) is { } found && await BoardAsync(found.BoardId)
                : Aliases.TryParseSerial(task.Trim(), out var alias, out _, out _) && scope.Allows(alias));
        if (!allowed)
        {
            throw Excluded();
        }

        async Task<bool> BoardAsync(Guid id)
        {
            if (!scope.BoardProjects.TryGetValue(id, out var owner))
            {
                var found = await rest.SendAsync<BoardDetailDto>(HttpMethod.Get, $"api/boards/{id}", null, ct);
                owner = scope.BoardProjects[id] = found?.ProjectId ?? Guid.Empty;
            }

            return scope.Allows(owner);
        }
    }

    private static JsonArray Allowed(JsonNode? projects, AssistantScope scope) => new((projects as JsonArray ?? [])
        .Where(p => Id(p?["id"]) is { } id && scope.Allows(id)).Select(p => p!.DeepClone()).ToArray());

    /// <summary>
    /// Keeps a result to what the model can hold, ending after a whole entry, and says what is missing:
    /// a model that isn't told takes what it got for everything.
    /// </summary>
    public static string Cut(string text, int limit)
    {
        if (text.Length <= limit)
        {
            return text;
        }

        var end = text.LastIndexOf("},", limit - 1, StringComparison.Ordinal);
        end = end > limit / 2 ? end + 1 : char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + $"\n[Cut off here: {end:N0} of {text.Length:N0} characters. The rest is missing from this result, " +
            "not from Solo. Ask for less at a time, such as one board or one task, and say so if the answer may depend on it.]";
    }

    // --- the line someone sees about a call: what it did, in their words and not a tool's name

    public static string Doing(string name, IDictionary<string, object?>? arguments, AssistantScope scope)
    {
        var args = JsonSerializer.SerializeToNode(arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
        return Describe(name, args, scope, null, "Reading", "Searching");
    }

    private static string Label(string name, JsonObject args, AssistantScope scope, JsonNode? result) =>
        Describe(name, args, scope, result, "Read", "Searched");

    private static string Describe(string name, JsonObject args, AssistantScope scope, JsonNode? result, string read, string searched)
    {
        var project = scope.Name(Text(args, "projectId")) ?? "the project";
        var board = scope.Name(Text(args, "boardId")) ?? "a board";
        var reference = Text(args, "taskId");
        var task = Aliases.TryParseSerial(reference?.Trim(), out var p, out var b, out var n) ? Aliases.Serial(p, b, n)
            : Text(result as JsonObject, "name") ?? scope.Name(reference) ?? "a task";
        return name switch
        {
            "get_me" => $"{read} who you are",
            "list_projects" => $"{read} your projects",
            "get_project_overview" => $"{read} everything unfinished in {project}",
            "list_members" => $"{read} who is in {project}",
            "list_boards" => $"{read} the boards in {project}",
            "list_epics" => $"{read} the epics on {board}",
            "list_epic_groups" => $"{read} the epic groups on {board}",
            "list_labels" => $"{read} the labels on {board}",
            "list_tasks" => $"{read} the tasks on {board}",
            "get_task" => $"{read} {task}",
            "list_task_comments" => $"{read} the comments on {task}",
            "list_design_docs" => $"{read} the list of design docs in {project}",
            "search_design_docs" => $"{searched} design docs for “{Text(args, "query")}”",
            "read_design_doc" => $"{read} {Path.GetFileNameWithoutExtension(Text(result as JsonObject, "path")) ?? "a design doc"}",
            _ => $"{read} something",
        };
    }

    private static string? Text(JsonObject? from, string name) =>
        from?[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static Guid? Id(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id
        : node is JsonValue raw && raw.TryGetValue<Guid>(out var guid) ? guid : null;
}
