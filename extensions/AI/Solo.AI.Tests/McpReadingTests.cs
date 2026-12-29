using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Solo.Shared.Dtos;

namespace Solo.AI.Tests;

/// <summary>
/// The tools that read for an answer — the project overview, comments and design docs — against the
/// real host, with Design Docs loaded beside this package as an instance has them.
/// </summary>
/// <remarks>
/// Who can read what is asserted through the tools rather than taken from Design Docs' own tests: the
/// token is this extension's, and a design doc reached through it that its owner couldn't open in the
/// app is the failure that matters.
/// </remarks>
[Collection("postgres")]
public sealed class McpReadingTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Docs = "/api/ext/design-docs";

    private McpApiFactory? _factory;
    private HttpClient _admin = null!, _reader = null!, _stranger = null!;
    private ProjectDto _project = null!, _other = null!;
    private BoardDto _board = null!;

    internal static bool HasDesignDocs => Directory.Exists(SoloApiFactory.PackageDirectory("design-docs"));

    public async Task InitializeAsync()
    {
        if (!postgres.DockerAvailable)
        {
            return;
        }

        _factory = new McpApiFactory(
            await postgres.CreateDatabaseAsync("mcp_reading"), null, HasDesignDocs ? ["design-docs"] : []);
        _admin = _factory.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(_admin);
        (_project, _board) = await ProjectAsync("Game", "GAME", "SP");
        (_other, _) = await ProjectAsync("Other", "OTHER", "SP");
        _reader = await MemberAsync(_project, "reader", "Read");
        _stranger = await MemberAsync(_other, "stranger", "ReadWrite");
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task The_overview_has_what_is_unfinished_in_board_order_with_names_for_ids()
    {
        postgres.SkipUnlessDockerAvailable();
        var later = await _admin.PostJson<EpicGroupDto>($"/api/boards/{_board.Id}/groups", new { name = "Later" });
        async Task<EpicDto> Epic(string name, Guid? groupId) =>
            await _admin.PostJson<EpicDto>($"/api/boards/{_board.Id}/epics", new { name, groupId });
        var polish = await Epic("Polish", later.Id);
        var combat = await Epic("Combat", null);
        // To the front: the group was made first, so creation order alone would pass.
        await _admin.PutJson<EpicDto>($"/api/epics/{combat.Id}/group",
            new { groupId = (Guid?)null, followingId = later.Id, version = combat.Version });
        var label = (await _admin.GetJson<List<LabelDto>>($"/api/boards/{_board.Id}/labels")).First(l => l.Kind == Solo.Shared.LabelKind.Task);
        var note = "/docs/note/AZrhVmeQcFCq7RohPrIj5g";
        var parry = await TaskAsync("Parry", combat.Id, $"After ||game-sp-2||, see [timing]({note}#window). By 2026-12-28. {new string('x', 400)}",
            label.Id, "2027-01-15");
        var art = await TaskAsync("Art", polish.Id);
        var done = await TaskAsync("Done", combat.Id);
        await _admin.PutJson<TaskDto>($"/api/tasks/{done.Id}/status", new { status = "Finished" });
        await TaskAsync("Loose", null);
        var first = await _admin.PostJson<SubTaskDto>($"/api/tasks/{parry.Id}/subtasks", new { name = "Window" });
        await _admin.PostJson<SubTaskDto>($"/api/tasks/{parry.Id}/subtasks", new { name = "Sound" });
        await _admin.PutJson<SubTaskDto>($"/api/subtasks/{first.Id}/finished", new { isFinished = true });
        var reader = await _reader.GetJson<UserDto>("/api/users/me");
        await _admin.PutJson<TaskDto>($"/api/tasks/{parry.Id}/assignees", new { userIds = new[] { reader.Id } });
        var closed = await _admin.PostJson<BoardDto>($"/api/projects/{_project.Id}/boards", new { name = "Old sprint", alias = "OLD" });
        await _admin.PutJson<BoardDto>($"/api/boards/{closed.Id}/open", new { isOpen = false, version = closed.Version });

        var overview = await ToolAsync(_reader, "get_project_overview", new() { ["projectId"] = _project.Id.ToString() });

        Assert.Equal(["Old sprint"], overview["closedBoards"]!.AsArray().Select(b => b!.GetValue<string>()));
        var board = Assert.Single(overview["boards"]!.AsArray())!;
        var epics = board["epics"]!.AsArray();
        Assert.Equal(["Combat", "Polish"], epics.Select(e => e!["name"]!.GetValue<string>()));
        Assert.Null(epics[0]!["group"]);
        Assert.Equal("Later", epics[1]!["group"]!.GetValue<string>());
        Assert.Equal(1, epics[0]!["finishedTasks"]!.GetValue<int>());
        Assert.Equal("Loose", Assert.Single(board["withoutEpic"]!["tasks"]!.AsArray())!["name"]!.GetValue<string>());

        var entry = Assert.Single(epics[0]!["tasks"]!.AsArray())!;
        Assert.Equal(("GAME-SP-1", "Unstarted", label.Name, "2027-01-15", "1 of 2 finished"), (
            Value(entry, "serial"), Value(entry, "status"), Value(entry, "label"), Value(entry, "deadlineAt"), Value(entry, "subTasks")));
        Assert.Equal(["reader"], entry["assignees"]!.AsArray().Select(a => a!.GetValue<string>()));
        // The date has the shape of a serial and isn't one.
        Assert.Equal(["GAME-SP-2"], entry["mentions"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal([note], entry["notes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.EndsWith("…", Value(entry, "description"));
        Assert.Null(Assert.Single(epics[1]!["tasks"]!.AsArray())!["description"]);

        Assert.Contains("403", await ToolErrorAsync(_stranger, "get_project_overview", new() { ["projectId"] = _project.Id.ToString() }));
        _ = art;
    }

    [SkippableFact]
    public async Task Comments_read_by_serial_and_only_by_a_member()
    {
        postgres.SkipUnlessDockerAvailable();
        var task = await TaskAsync("Boss", null);
        await _admin.PostJson<CommentDto>($"/api/tasks/{task.Id}/comments", new { body = "Waiting on the art" });
        await _admin.PostJson<CommentDto>($"/api/tasks/{task.Id}/comments", new { body = "Still waiting" });

        var comments = (await ToolAsync(_reader, "list_task_comments", new() { ["taskId"] = "GAME-SP-1" })).AsArray();
        Assert.Equal(["Waiting on the art", "Still waiting"], comments.Select(c => Value(c!, "body")));
        Assert.Equal("Admin", Value(comments[0]!, "authorDisplayName"));
        Assert.Contains("403", await ToolErrorAsync(_stranger, "list_task_comments", new() { ["taskId"] = task.Id.ToString() }));
    }

    [SkippableFact]
    public async Task A_design_doc_reads_exactly_as_far_as_its_reader_could_open_it()
    {
        postgres.SkipUnlessDockerAvailable();
        Skip.IfNot(HasDesignDocs, "Design Docs is not in this checkout.");
        var link = await NoteAsync(_project, "Bosses/Dragon", "# Dragon\nIt needs the lava shader first.");
        var project = new JsonObject { ["projectId"] = _project.Id.ToString() };

        var outline = await ToolAsync(_reader, "list_design_docs", project);
        Assert.Equal("Bosses/Dragon", Value(outline["vaults"]![0]!["notes"]![0]!, "path"));
        var search = new JsonObject { ["projectId"] = _project.Id.ToString(), ["query"] = "LAVA shader" };
        var found = Assert.Single((await ToolAsync(_reader, "search_design_docs", search))["notes"]!.AsArray())!;
        Assert.Contains("lava shader", Value(found["snippets"]![0]!, "text"));
        Assert.Equal(link, Value(found, "url"));
        var note = await ToolAsync(_reader, "read_design_doc", new() { ["note"] = "https://solo.example.com" + link + "#dragon" });
        Assert.Equal("# Dragon\nIt needs the lava shader first.", Value(note, "text"));

        // In no project with it: not listed, not found by its words, and not known to exist.
        Assert.Contains("403", await ToolErrorAsync(_stranger, "list_design_docs", project));
        Assert.Contains("403", await ToolErrorAsync(_stranger, "search_design_docs", search));
        Assert.Contains("404", await ToolErrorAsync(_stranger, "read_design_doc", new() { ["note"] = link }));
        // Nor does running the instance open one: a super admin who isn't a member is a stranger too.
        var members = await _admin.GetJson<ProjectDto>($"/api/projects/{_project.Id}");
        await _admin.PutJson<ProjectMemberDto>(
            $"/api/projects/{_project.Id}/members/{members.Members.Single(m => m.Email == "reader@example.com").Id}",
            new { role = "Read", isOwner = true });
        var admin = await TokenAsync(_admin);
        Assert.Equal("Bosses/Dragon", Value(await ToolAsync(admin, "read_design_doc", new() { ["note"] = link }), "path"));
        (await _admin.DeleteAsync($"/api/projects/{_project.Id}/members/{members.Members.Single(m => m.Email == "admin@example.com").Id}"))
            .EnsureSuccessStatusCode();
        Assert.Contains("404", await ToolErrorAsync(admin, "read_design_doc", new() { ["note"] = link }));
        Assert.Contains("403", await ToolErrorAsync(admin, "list_design_docs", project));
    }

    /// <summary>A PNG of one pixel.</summary>
    internal const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jH4sAAAAASUVORK5CYII=";

    [SkippableFact]
    public async Task A_picture_comes_as_one_and_its_bytes_are_not_repeated_as_text()
    {
        postgres.SkipUnlessDockerAvailable();
        Skip.IfNot(HasDesignDocs, "Design Docs is not in this checkout.");
        var link = await NoteAsync(_project, "Dragon", "![[map.png]]");
        var vault = Value((await ToolAsync(_reader, "list_design_docs", new() { ["projectId"] = _project.Id.ToString() }))["vaults"]![0]!, "id");
        (await _admin.PostAsync($"{Docs}/projects/{_project.Id}/vaults/{vault}/images?path=map.png", new ByteArrayContent(Convert.FromBase64String(Pixel)))).EnsureSuccessStatusCode();

        var arguments = new JsonObject { ["note"] = link, ["name"] = "map.png" };
        var content = (await RpcAsync(_reader, "tools/call", new() { ["name"] = "view_design_doc_picture", ["arguments"] = arguments.DeepClone() }))["content"]!.AsArray();
        Assert.Equal(["text", "image"], content.Select(c => Value(c!, "type")));
        Assert.Equal((Pixel, "image/png"), (Value(content[1]!, "data"), Value(content[1]!, "mimeType")));
        Assert.DoesNotContain(Pixel[..20], Value(content[0]!, "text"));
        Assert.Contains("map.png", Value(content[0]!, "text"));

        Assert.Contains("map.png", await ToolErrorAsync(_reader, "view_design_doc_picture", new() { ["note"] = link, ["name"] = "mpa.png" }));
        Assert.Contains("404", await ToolErrorAsync(_stranger, "view_design_doc_picture", arguments));
    }

    [SkippableFact]
    public async Task Without_design_docs_nothing_mentions_them()
    {
        postgres.SkipUnlessDockerAvailable();
        await using var alone = new McpApiFactory(await postgres.CreateDatabaseAsync("mcp_alone"));
        var admin = alone.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(admin);
        Assert.DoesNotContain("design_doc", (await RpcAsync(await TokenAsync(admin, alone), "tools/list")).ToJsonString());
        Assert.DoesNotContain("/docs/note/", (await RpcAsync(await TokenAsync(admin, alone), "initialize"))["instructions"]!.GetValue<string>());

        Skip.IfNot(HasDesignDocs, "Design Docs is not in this checkout.");
        Assert.Contains("read_design_doc", (await RpcAsync(_reader, "tools/list")).ToJsonString());
        Assert.Contains("/docs/note/", (await RpcAsync(_reader, "initialize"))["instructions"]!.GetValue<string>());
    }

    // -----------------------------------------------------------------------

    private async Task<(ProjectDto, BoardDto)> ProjectAsync(string name, string alias, string boardAlias)
    {
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name, alias });
        return (project, await _admin.PostJson<BoardDto>($"/api/projects/{project.Id}/boards", new { name = "Sprint", alias = boardAlias }));
    }

    /// <summary>A member's MCP client: their token and nothing else that could identify them.</summary>
    private async Task<HttpClient> MemberAsync(ProjectDto project, string who, string role)
    {
        await _admin.PostJson<ProjectMemberDto>($"/api/projects/{project.Id}/members", new { email = $"{who}@example.com", role });
        var browser = _factory!.As(who, $"{who}@example.com", who);
        await browser.GetJson<UserDto>("/api/users/me");
        return await TokenAsync(browser);
    }

    private async Task<HttpClient> TokenAsync(HttpClient browser, McpApiFactory? factory = null)
    {
        var minted = await browser.PostJson<JsonObject>("/api/ext/mcp/tokens", new { });
        var client = (factory ?? _factory!).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", minted["value"]!.GetValue<string>());
        return client;
    }

    private Task<TaskDto> TaskAsync(string name, Guid? epicId, string? description = null, Guid? labelId = null, string? deadlineAt = null) =>
        _admin.PostJson<TaskDto>($"/api/boards/{_board.Id}/tasks", new { name, epicId, description, labelId, deadlineAt });

    private async Task<string> NoteAsync(ProjectDto project, string path, string markdown)
    {
        var vault = await _admin.PostJson<JsonObject>($"{Docs}/projects/{project.Id}/vaults", new { name = "Design" });
        (await _admin.PostAsJsonAsync($"{Docs}/projects/{project.Id}/vaults/{vault["id"]}/import/notes",
            new { notes = new[] { new { path = path + ".md", markdown } } })).EnsureSuccessStatusCode();
        var outline = await _admin.GetJson<JsonObject>($"{Docs}/projects/{project.Id}/outline");
        return Value(outline["vaults"]![0]!["notes"]![0]!, "url");
    }

    private static string Value(JsonNode node, string name) => node[name]!.GetValue<string>();

    private static async Task<JsonNode> RpcAsync(HttpClient client, string method, JsonObject? parameters = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
        var response = await client.PostAsync("/api/ext/mcp", new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Null(body["error"]);
        return body["result"]!;
    }

    private static async Task<(bool Failed, string Text)> CallAsync(HttpClient client, string tool, JsonObject arguments)
    {
        var result = await RpcAsync(client, "tools/call", new() { ["name"] = tool, ["arguments"] = arguments.DeepClone() });
        return (result["isError"]?.GetValue<bool>() == true, result["content"]![0]!["text"]!.GetValue<string>());
    }

    private static async Task<JsonNode> ToolAsync(HttpClient client, string tool, JsonObject arguments)
    {
        var (failed, text) = await CallAsync(client, tool, arguments);
        Assert.False(failed, $"{tool}: {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<string> ToolErrorAsync(HttpClient client, string tool, JsonObject arguments)
    {
        var (failed, text) = await CallAsync(client, tool, arguments);
        Assert.True(failed, $"{tool} answered: {text}");
        return text;
    }
}
