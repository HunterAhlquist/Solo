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
/// note says is written by other people, and could try to talk the model into either. The same goes for what
/// is written on a picture.
/// </remarks>
public sealed class AssistantTools(McpToolCatalog catalog, SoloRestClient rest)
{
    public static readonly IReadOnlyList<string> Names =
    [
        "get_me", "list_projects", "get_project_overview", "list_members", "list_boards", "list_epics",
        "list_epic_groups", "list_labels", "list_tasks", "get_task", "list_task_comments",
        "list_design_docs", "search_design_docs", "read_design_doc",
    ];

    /// <summary>The one more there is for a model that can see.</summary>
    public const string Look = "view_design_doc_picture";

    // As it is, without a \u for every accent and apostrophe: this is read by a model, and never by a page.
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>What there is to call. Design Docs' are missing where the instance hasn't got it.</summary>
    /// <param name="sees">Whether the model can see. One that can't isn't told of pictures it could look at.</param>
    public IList<AITool> Declarations(bool sees) => Names.Append(sees ? Look : "").Select(catalog.Find).OfType<McpTool>()
        .Select(AITool (tool) => AIFunctionFactory.CreateDeclaration(
            tool.Name, sees ? tool.Description : tool.Description.Replace(McpToolCatalog.PicturesSeen, McpToolCatalog.PicturesUnseen, StringComparison.Ordinal),
            JsonSerializer.SerializeToElement(tool.InputSchema)))
        .ToList();

    private static readonly string[] Personal = ["email", "avatarUrl", "authorAvatarUrl", "isSuperAdmin"];
    private static readonly string[] Called = ["displayName", "authorDisplayName"];

    public sealed record Result(string Text, string Label, bool Failed = false, DataContent? Picture = null);

    /// <summary>Runs one call. Never throws for something the model can act on; it is told instead.</summary>
    /// <param name="pictures">What may still be looked at. Null for a model that can't see.</param>
    public async Task<Result> RunAsync(
        string name, IDictionary<string, object?>? arguments, AssistantScope scope, int limit, AssistantPictures? pictures, CancellationToken ct)
    {
        var args = JsonSerializer.SerializeToNode(arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
        var tool = Names.Contains(name) || (name == Look && pictures is not null) ? catalog.Find(name) : null;
        if (tool is null)
        {
            return new Result($"There is no tool called \"{name}\".", "Looked for something that isn't there", Failed: true);
        }

        try
        {
            var about = await ProjectAsync(name, args, scope, ct);
            if (about.Told && !scope.Allows(about.Project))
            {
                throw Excluded();
            }

            if (about.Told)
            {
                // Before it is asked, and not once it has answered: a refusal can name things of the project too.
                scope.Reads(about.Project);
            }

            var result = await tool.Handler(args, ct);
            switch (name)
            {
                case "get_me":
                    break;
                case "list_projects":
                    result = Allowed(result, scope);
                    scope.Reads(scope.Projects.Select(p => p.Id));
                    break;
                case "read_design_doc":
                    // A note says which project it is in only once it is read.
                    var home = Id(result?["projectId"]) ?? Guid.Empty;
                    if (!scope.Allows(home))
                    {
                        throw Excluded();
                    }

                    scope.Reads(home);
                    break;
            }

            if (McpPicture.Of(tool, result) is { } found)
            {
                var (picture, refusal) = pictures!.Take(found);
                return refusal is null
                    ? new Result(Cut(found.About.ToJsonString(Plain), limit), Label(name, args, scope, found.About), Picture: picture)
                    : new Result(refusal, Describe(name, args, scope, found.About, "Couldn't read", "Couldn't search"), Failed: true);
            }

            scope.Learn(Impersonal(result));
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
        new("That can't be read here: the id is wrong, or its project is excluded from the Assistant or closed to whoever is asking. Check the id with list_projects or list_boards; if it is right, say so, because there is no other way to read it.");

    /// <summary>
    /// Which project a call is about, by the one argument its tool goes by. A model can send others along,
    /// and an allowed project beside an excluded board has to count for nothing. A project that can't be
    /// told is <see cref="Guid.Empty"/>, which nobody may read. <c>Told</c> is false for the three calls
    /// that aren't about one, or don't say until they have been answered.
    /// </summary>
    private async Task<(bool Told, Guid Project)> ProjectAsync(string name, JsonObject args, AssistantScope scope, CancellationToken ct)
    {
        switch (name)
        {
            case "get_me" or "list_projects" or "read_design_doc":
                return (false, Guid.Empty);
            case "get_project_overview" or "list_members" or "list_boards" or "list_design_docs" or "search_design_docs":
                return (true, Guid.TryParse(Text(args, "projectId"), out var project) ? project : Guid.Empty);
            case Look:
                // Its note says, and is asked first: a name that isn't there is answered with the ones that are.
                return (true, Id((await rest.GetAsync($"{DesignDocsRoutes.Prefix}notes/{McpToolCatalog.RequireNoteKey(args, "note")}/text?length=1", ct))?["projectId"]) ?? Guid.Empty);
            case "list_epics" or "list_epic_groups" or "list_labels" or "list_tasks":
                return (true, Guid.TryParse(Text(args, "boardId"), out var board) ? await BoardAsync(board) : Guid.Empty);
            case "get_task" or "list_task_comments":
                var task = Text(args, "taskId")?.Trim();
                return (true, Guid.TryParse(task, out var id)
                    ? await rest.SendAsync<TaskDto>(HttpMethod.Get, $"api/tasks/{id}", null, ct) is { } found ? await BoardAsync(found.BoardId) : Guid.Empty
                    : Aliases.TryParseSerial(task, out var alias, out _, out _) ? scope.Find(alias)?.Id ?? Guid.Empty : Guid.Empty);
            default:
                return (true, Guid.Empty);
        }

        async Task<Guid> BoardAsync(Guid id)
        {
            if (!scope.BoardProjects.TryGetValue(id, out var owner))
            {
                var found = await rest.SendAsync<BoardDetailDto>(HttpMethod.Get, $"api/boards/{id}", null, ct);
                owner = scope.BoardProjects[id] = found?.ProjectId ?? Guid.Empty;
            }

            return owner;
        }
    }

    private static JsonArray Allowed(JsonNode? projects, AssistantScope scope) => new((projects as JsonArray ?? [])
        .Where(p => Id(p?["id"]) is { } id && scope.Allows(id)).Select(p => p!.DeepClone()).ToArray());

    /// <summary>
    /// Takes out what Solo knows of people beside their names, which no answer needs and the notice doesn't
    /// speak of. An MCP client still gets it: that is a model someone chose for themselves.
    /// </summary>
    public static JsonNode? Impersonal(JsonNode? result)
    {
        switch (result)
        {
            case JsonObject item:
                foreach (var known in Personal)
                {
                    item.Remove(known);
                }

                foreach (var known in Called)
                {
                    if (item[known] is JsonValue called && McpToolCatalog.NameOf(called.ToString()) is null)
                    {
                        item[known] = null;
                    }
                }

                foreach (var (_, value) in item)
                {
                    Impersonal(value);
                }

                break;
            case JsonArray items:
                foreach (var value in items)
                {
                    Impersonal(value);
                }

                break;
        }

        return result;
    }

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
        if (end > limit / 2)
        {
            end++;
        }
        else if (char.IsHighSurrogate(text[limit - 1]))
        {
            end = limit - 1;
        }
        else
        {
            end = limit;
        }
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
            Look => $"{(read == "Read" ? "Looked at" : read == "Reading" ? "Looking at" : "Couldn't look at")} " +
                (Text(result as JsonObject, "name") ?? Path.GetFileNameWithoutExtension(McpToolCatalog.EmbedName(Text(args, "name") ?? "").Split('|')[0]) switch { "" => "a picture", var named => named }),
            _ => $"{read} something",
        };
    }

    private static string? Text(JsonObject? from, string name) =>
        from?[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static Guid? Id(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id
        : node is JsonValue raw && raw.TryGetValue<Guid>(out var guid) ? guid : null;
}
