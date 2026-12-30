using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Solo.Shared.Dtos;

namespace Solo.AI.Tests;

/// <summary>
/// The Assistant from its endpoints down: the package loaded with its provider's library, the real tools
/// against the real API, and only the model made up.
/// </summary>
[Collection("postgres")]
public sealed class AssistantTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Assistant = "/api/ext/mcp/assistant";

    private McpApiFactory? _factory;
    private ModelServer _model = null!;
    private HttpClient _admin = null!, _member = null!, _stranger = null!;
    private ProjectDto _project = null!, _secret = null!;
    private BoardDto _board = null!;
    private string _database = "";

    public async Task InitializeAsync()
    {
        if (!postgres.DockerAvailable)
        {
            return;
        }

        _model = await ModelServer.StartAsync();
        _factory = new McpApiFactory(
            _database = await postgres.CreateDatabaseAsync("assistant"), null, McpReadingTests.HasDesignDocs ? ["design-docs"] : []);
        _admin = _factory.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(_admin);
        _project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Red Keep", alias = "RED" });
        _board = await _admin.PostJson<BoardDto>($"/api/projects/{_project.Id}/boards", new { name = "Sprint", alias = "SP" });
        _secret = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Black Keep", alias = "BLK" });
        await _admin.PostJson<BoardDto>($"/api/projects/{_secret.Id}/boards", new { name = "Hidden sprint", alias = "SP" });
        _admin = await BrowserAsync(_admin);
        _member = await MemberAsync(_project, "member");
        _stranger = await MemberAsync(_secret, "stranger");
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
            await _model.DisposeAsync();
        }
    }

    // It is logged, and a line break would let it pass for another entry.
    [SkippableFact]
    public async Task A_models_name_is_one_line()
    {
        postgres.SkipUnlessDockerAvailable();
        Assert.Equal("smallwarn: made up", (await SetUpAsync(model: " small\r\nwarn: made up\n"))["model"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task Settings_reject_unknown_providers_and_oversized_model_lists()
    {
        postgres.SkipUnlessDockerAvailable();
        var now = await _admin.GetJson<JsonObject>($"{Assistant}/settings");
        var version = now["version"]!.GetValue<uint>();

        var badProvider = await _admin.PutAsJsonAsync($"{Assistant}/settings", new
        {
            provider = 99, address = _model.Address, model = "small", dailyTokens = 1_000_000, version,
        });
        Assert.Equal(HttpStatusCode.BadRequest, badProvider.StatusCode);

        _model.ModelsResponseBytes = 4 * 1024 * 1024 + 4096;
        try
        {
            var oversized = await _admin.PostAsJsonAsync($"{Assistant}/settings/models", new
            {
                provider = "Compatible", address = _model.Address, model = "small", dailyTokens = 1_000_000, version,
            });
            Assert.Equal(HttpStatusCode.BadGateway, oversized.StatusCode);
        }
        finally
        {
            _model.ModelsResponseBytes = null;
        }
    }

    [SkippableFact]
    public async Task It_is_nowhere_until_it_is_set_up_and_then_answers_from_the_board()
    {
        postgres.SkipUnlessDockerAvailable();
        Assert.False((await _member.GetJson<JsonObject>(Assistant))["available"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _member.GetAsync($"{Assistant}/settings")).StatusCode);

        await SetUpAsync();
        Assert.True((await _member.GetJson<JsonObject>(Assistant))["available"]!.GetValue<bool>());
        var task = await _admin.PostJson<TaskDto>($"/api/boards/{_board.Id}/tasks", new { name = "Dragon model" });
        await _admin.PostJson<CommentDto>($"/api/tasks/{task.Id}/comments", new { body = "Needed by the boss fight" });

        _model.Calls("get_project_overview", new { projectId = _project.Id })
            .Calls("list_task_comments", new { taskId = "RED-SP-1" })
            .Says("Finish RED-SP-1 first.");
        var events = await AskAsync(_member, "What next?", page: "/projects/RED/boards/SP?task=1");

        Assert.Equal("started", events[0].Type);
        Assert.Equal("What next?", Value(events[0].Data, "title"));
        Assert.Equal("Finish ||RED-SP-1|| first.", Words(events));
        var tools = events.Where(e => e.Type == "tool").Select(e => e.Data).ToList();
        Assert.Equal(["get_project_overview", "get_project_overview", "list_task_comments", "list_task_comments"], tools.Select(t => Value(t, "tool")));
        Assert.Contains("Red Keep", Value(tools[1], "text"));
        Assert.Contains("RED-SP-1", Value(tools[3], "text"));
        Assert.DoesNotContain(tools, t => t["failed"]?.GetValue<bool>() == true);
        Assert.Equal("done", events[^1].Type);

        // It was sent what was on the page, and what it asked for.
        Assert.Contains("Dragon model", _model.Asked[0]["messages"]!.ToJsonString());
        Assert.Contains("Needed by the boss fight", _model.Asked[2]["messages"]!.ToJsonString());
        Assert.DoesNotContain(_model.Asked[0]["tools"]!.AsArray(), t => Value(t!["function"]!, "name").StartsWith("create_") || Value(t["function"]!, "name").StartsWith("set_"));

        // And it is there afterward, as it was shown.
        var saved = await _member.GetJson<JsonObject>($"{Assistant}/conversations/{Value(events[0].Data, "conversationId")}");
        var messages = saved["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        Assert.Equal(["get_project_overview", "list_task_comments", null], messages[1]!["parts"]!.AsArray().Select(p => p!["tool"]?.GetValue<string>()));

        _model.Says("Nobody has it.");
        await AskAsync(_member, "Who has it?", Value(events[0].Data, "conversationId"));
        var again = _model.Asked[^1]["messages"]!.AsArray().Select(m => Value(m!, "role")).ToList();
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "tool", "assistant", "user"], again);
    }

    [SkippableFact]
    public async Task Nothing_is_asked_before_the_person_asking_has_accepted_who_it_goes_to()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync(accept: false);
        var notice = await NoticeAsync(_member);
        Assert.False(notice["accepted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello" })).StatusCode);
        Assert.Empty(_model.Asked);
        Assert.Equal(0, _model.Shown);

        // Twice, as from two devices, is once.
        await AcceptAsync(_member);
        await AcceptAsync(_member);
        Assert.True((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());
        _model.Says("Hello.");
        Assert.Equal("done", (await AskAsync(_member, "Hello"))[^1].Type);

        // For themselves and nobody else, and not with a token.
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await _admin.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello" })).StatusCode);
        var minted = await _admin.PostJson<JsonObject>("/api/ext/mcp/tokens", new { });
        var token = _factory!.CreateClient();
        token.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Value(minted, "value"));
        Assert.Equal(HttpStatusCode.NotFound, (await token.PostAsJsonAsync($"{Assistant}/consent", new { notice = Value(notice, "id") })).StatusCode);

        // Another model of the same server's gets nothing the first didn't. Another server is somebody else.
        await SetUpAsync(model: "large", accept: false);
        Assert.True((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());
        await using var elsewhere = await ModelServer.StartAsync();
        await SetUpAsync(address: elsewhere.Address, accept: false);
        Assert.False((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello" })).StatusCode);
        Assert.Empty(elsewhere.Asked);
        // Nor does a chat from before go there with all that was said in it.
        var before = Assert.Single(await _member.GetJson<JsonArray>($"{Assistant}/conversations"))!;
        Assert.Equal(HttpStatusCode.PreconditionRequired,
            (await _member.PostAsJsonAsync($"{Assistant}/ask", new { conversationId = Value(before, "id"), text = "Go on" })).StatusCode);
        Assert.Empty(elsewhere.Asked);
        // The one that was on the screen when it was changed.
        Assert.Equal(HttpStatusCode.Conflict, (await _member.PostAsJsonAsync($"{Assistant}/consent", new { notice = Value(notice, "id") })).StatusCode);
        Assert.False((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());
    }

    /// <summary>
    /// Two devices: it was accepted on one, and the other has yet to hear of it. That one says the question
    /// goes to somebody else.
    /// </summary>
    [SkippableFact]
    public async Task A_question_goes_to_nobody_but_who_the_app_says_it_does()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var shown = Value(await NoticeAsync(_member), "id");
        await using var elsewhere = await ModelServer.StartAsync();
        await SetUpAsync(address: elsewhere.Address);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello", notice = shown })).StatusCode);
        Assert.Empty(elsewhere.Asked);

        elsewhere.Says("Hello.");
        var now = await NoticeAsync(_member);
        var asked = await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello", notice = Value(now, "id") });
        // Which model answers is told with the answer: another one of the same server's needs no accepting.
        Assert.Contains(Value(now, "reminder"), await asked.Content.ReadAsStringAsync());
        Assert.Single(elsewhere.Asked);
    }

    [SkippableFact]
    public async Task Only_the_person_themselves_accepts()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync(accept: false);
        // A page left open from another account.
        Assert.Equal(HttpStatusCode.Conflict,
            (await _member.PostAsJsonAsync($"{Assistant}/consent", new { notice = Value(await NoticeAsync(_admin), "id") })).StatusCode);

        // An extension's page in the native app, which is given a stand-in for the session.
        var minted = await _factory!.As("member", "member@example.com", "member").PostJson<JsonObject>("/api/auth/sessions", new { description = "app" });
        var app = Bearer(Value(minted, "token"));
        var page = Bearer(Value(await app.PostJson<JsonObject>("/api/auth/sessions/hosted", new { }), "token"));
        var notice = Value(await NoticeAsync(app), "id");
        Assert.False((await page.GetJson<JsonObject>(Assistant))["available"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await page.PostAsJsonAsync($"{Assistant}/consent", new { notice })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await page.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello" })).StatusCode);
        Assert.False((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());
        await AcceptAsync(app);
        Assert.True((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());

        HttpClient Bearer(string token)
        {
            var client = _factory!.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }
    }

    [SkippableFact]
    public async Task The_model_is_told_peoples_names_and_not_their_addresses()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var task = await _admin.PostJson<TaskDto>($"/api/boards/{_board.Id}/tasks", new { name = "Dragon model" });
        await _admin.PostJson<CommentDto>($"/api/tasks/{task.Id}/comments", new { body = "Needed by the boss fight" });
        _model.Calls("get_me", new { }).Calls("list_members", new { projectId = _project.Id }).Says("You and Admin.");
        await AskAsync(_member, "Who is here?", page: "/projects/RED/boards/SP?task=1");

        var sent = _model.Asked[^1]["messages"]!.ToJsonString();
        Assert.Contains("Asked by member", sent);
        Assert.Contains("isOwner", sent);
        Assert.Contains("authorDisplayName", sent);
        Assert.All(new[] { "@example.com", "\\u0040example.com", "avatarUrl", "authorAvatarUrl", "isSuperAdmin" }, known => Assert.DoesNotContain(known, sent, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Of those whose sign-in gives no name, or gives the address as one.</summary>
    [SkippableFact]
    public async Task An_address_doesnt_stand_in_for_a_name_that_isnt_there()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var task = await _admin.PostJson<TaskDto>($"/api/boards/{_board.Id}/tasks", new { name = "Dragon model" });
        var people = new List<(HttpClient Browser, Guid Id)>();
        foreach (var (who, name) in new[] { ("nameless", ""), ("addressed", "addressed@example.com") })
        {
            await _admin.PostJson<ProjectMemberDto>($"/api/projects/{_project.Id}/members", new { email = $"{who}@example.com", role = "ReadWrite" });
            var signedIn = _factory!.As(who, $"{who}@example.com", name);
            var id = (await signedIn.GetJson<UserDto>("/api/users/me")).Id;
            await signedIn.PostJson<CommentDto>($"/api/tasks/{task.Id}/comments", new { body = "Mine" });
            people.Add((await BrowserAsync(signedIn), id));
        }

        await _admin.PutJson<TaskDto>($"/api/tasks/{task.Id}/assignees", new { userIds = people.Select(p => p.Id) });
        foreach (var (browser, _) in people)
        {
            await AcceptAsync(browser);
            _model.Calls("get_me", new { }).Calls("list_members", new { projectId = _project.Id })
                .Calls("get_project_overview", new { projectId = _project.Id }).Says("You two.");
            await AskAsync(browser, "Who has what?", page: "/projects/RED/boards/SP?task=1");

            var sent = _model.Asked[^1]["messages"]!.ToJsonString();
            Assert.Contains("Asked by a member who has no name in Solo", sent);
            Assert.All(people, p => Assert.Contains($"a member without a name (userId {p.Id})", sent));
            Assert.DoesNotContain("example.com", sent, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>An instance that had the Assistant before there was a notice.</summary>
    [SkippableFact]
    public async Task One_set_up_before_there_was_a_notice_gets_a_key_of_its_own_for_it()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        await _factory!.DisposeAsync();
        await using var database = new Npgsql.NpgsqlConnection(_database);
        await database.OpenAsync();
        await RunAsync("""
            ALTER TABLE ext_mcp."AssistantSettings" DROP COLUMN "IdKey";
            DROP TABLE ext_mcp."AssistantConsents";
            DELETE FROM ext_mcp."__EFMigrationsHistory" WHERE "MigrationId" LIKE '%AddAssistantConsents';
            """);

        await using (var upgraded = new McpApiFactory(_database))
        {
            var member = upgraded.As("member", "member@example.com", "member");
            Assert.False((await NoticeAsync(member))["accepted"]!.GetValue<bool>());
        }

        Assert.NotEqual(Guid.Empty, await RunAsync("""SELECT "IdKey" FROM ext_mcp."AssistantSettings" """));

        async Task<object?> RunAsync(string sql)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, database);
            return await command.ExecuteScalarAsync();
        }
    }

    [SkippableFact]
    public async Task A_provider_is_named_with_what_it_gets()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync(accept: false);
        var own = (await NoticeAsync(_member)).ToJsonString();
        Assert.DoesNotContain("hash", own);
        Assert.DoesNotContain("127.0.0.1", own);
        Assert.Contains("small is an AI", own);
        Assert.Contains("another company", own);

        await HostedAsync("Anthropic", "claude-sonnet-5-6");
        var anthropic = await NoticeAsync(_member);
        Assert.Contains("hash", Value(anthropic["points"]!.AsArray()[^1]!));
        Assert.Contains("goes to Anthropic", anthropic["points"]!.ToJsonString());
        Assert.Contains("Claude Sonnet 5.6", Value(anthropic, "reminder"));
        await AcceptAsync(_member);

        await HostedAsync("OpenAI", "gpt-5.2");
        var openai = await NoticeAsync(_member);
        Assert.False(openai["accepted"]!.GetValue<bool>());
        Assert.Contains("OpenAI", openai["points"]!.ToJsonString());
        Assert.DoesNotContain("Anthropic", openai.ToJsonString());

        // Gone back to, it is the same one, as what it was made with never changes.
        await HostedAsync("Anthropic", "claude-opus-5-6");
        Assert.True((await NoticeAsync(_member))["accepted"]!.GetValue<bool>());

        static string Value(JsonNode node, string? name = null) => (name is null ? node : node[name]!).GetValue<string>();
    }

    [SkippableFact]
    public async Task A_conversation_is_its_own_persons_and_reads_no_further_than_they_can()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        _model.Calls("get_project_overview", new { projectId = _secret.Id }).Says("I can't open that.");
        var events = await AskAsync(_member, "What is in Black Keep?", page: "/projects/BLK/boards/SP");
        var id = Value(events[0].Data, "conversationId");
        Assert.True(events.Last(e => e.Type == "tool").Data["failed"]!.GetValue<bool>());
        Assert.DoesNotContain("Hidden sprint", string.Concat(_model.Asked.Select(a => a.ToJsonString())));

        foreach (var other in new[] { _stranger, _admin })
        {
            Assert.Empty((await other.GetJson<JsonArray>($"{Assistant}/conversations")));
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{Assistant}/conversations/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{Assistant}/conversations/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"{Assistant}/ask", new { conversationId = id, text = "Go on" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsJsonAsync($"{Assistant}/steer", new { conversationId = id, text = "Go on" })).StatusCode);
        }

        // An MCP token is somebody else's model, and doesn't get to use this one.
        var minted = await _member.PostJson<JsonObject>("/api/ext/mcp/tokens", new { });
        var token = _factory!.CreateClient();
        token.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Value(minted, "value"));
        Assert.False((await token.GetJson<JsonObject>(Assistant))["available"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await token.PostAsJsonAsync($"{Assistant}/ask", new { text = "Hello" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await token.GetAsync($"{Assistant}/conversations")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _member.DeleteAsync($"{Assistant}/conversations/{id}")).StatusCode);
        Assert.Empty(await _member.GetJson<JsonArray>($"{Assistant}/conversations"));
    }

    [SkippableFact]
    public async Task An_excluded_project_never_reaches_the_model()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync(excluded: [_secret.Id]);
        var hidden = (await _admin.GetJson<List<BoardDto>>($"/api/projects/{_secret.Id}/boards")).Single();
        var task = await _admin.PostJson<TaskDto>($"/api/boards/{hidden.Id}/tasks", new { name = "Hush" });
        _model.Calls("list_projects", new { })
            .Calls("get_project_overview", new { projectId = _secret.Id })
            .Calls("list_tasks", new { boardId = hidden.Id })
            .Calls("get_task", new { taskId = task.Id })
            .Calls("list_task_comments", new { taskId = "BLK-SP-1" })
            // With something allowed beside it, which its tool has no use for.
            .Calls("list_tasks", new { projectId = _project.Id, boardId = hidden.Id })
            .Calls("get_task", new { projectId = _project.Id, taskId = "BLK-SP-1" })
            .Calls("list_task_comments", new { boardId = _board.Id, taskId = task.Id })
            .Says("That one is closed to me.");
        // Somebody who can open it in the app, with it open in front of them.
        var events = await AskAsync(_admin, "Sum this up", page: "/projects/BLK/boards/SP?task=1");
        Assert.Equal([false, true, true, true, true, true, true, true], events.Where(e => e.Type == "tool" && e.Data["done"]!.GetValue<bool>())
            .Select(e => e.Data["failed"]!.GetValue<bool>()));
        var sent = string.Concat(_model.Asked.Select(a => a["messages"]!.ToJsonString()));
        Assert.DoesNotContain("Black Keep", sent);
        Assert.DoesNotContain("Hush", sent);
        Assert.DoesNotContain("Hidden sprint", sent);
        Assert.Contains("Red Keep", sent);
    }

    /// <summary>
    /// What was read while it was allowed is in the chat, and would go out again with every question after.
    /// </summary>
    [SkippableFact]
    public async Task What_was_read_before_a_project_was_closed_is_not_sent_again()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var hidden = (await _admin.GetJson<List<BoardDto>>($"/api/projects/{_secret.Id}/boards")).Single();
        await _admin.PostJson<TaskDto>($"/api/boards/{hidden.Id}/tasks", new { name = "Hush" });

        _model.Calls("get_project_overview", new { projectId = _project.Id }).Says("Red is fine.");
        var id = Value((await AskAsync(_admin, "How is Red?"))[0].Data, "conversationId");
        _model.Calls("list_tasks", new { boardId = hidden.Id }).Says("Hush comes first.");
        await AskAsync(_admin, "And the other?", id);
        _model.Says("Nothing, as I said.");
        await AskAsync(_admin, "Anything else?", id);

        await SetUpAsync(excluded: [_secret.Id]);
        _model.Says("Then Red.").Says("Still Red.");
        await AskAsync(_admin, "So what now?", id);
        await AskAsync(_admin, "Sure?", id);
        foreach (var asked in _model.Asked[^2..].Select(a => a["messages"]!.ToJsonString()))
        {
            Assert.DoesNotContain("Hush", asked);
            Assert.DoesNotContain("Hidden sprint", asked);
            Assert.DoesNotContain("as I said", asked);
            Assert.Contains("Red is fine.", asked);
            Assert.Contains("left out", asked);
        }

        Assert.Contains("Then Red.", _model.Asked[^1]["messages"]!.ToJsonString());

        // And for what was said before it was written down where anything came from.
        await SetUpAsync();
        await using (var db = new Npgsql.NpgsqlConnection(_database))
        {
            await db.OpenAsync();
            await using var forget = new Npgsql.NpgsqlCommand("""UPDATE ext_mcp."AssistantMessages" SET "ProjectIds" = NULL""", db);
            await forget.ExecuteNonQueryAsync();
        }

        _model.Says("Red again.");
        await AskAsync(_admin, "Where were we?", id);
        Assert.DoesNotContain("Red is fine.", _model.Asked[^1]["messages"]!.ToJsonString());
        Assert.Contains("left out", _model.Asked[^1]["messages"]!.ToJsonString());

        // The same for somebody who isn't in the project any more.
        await SetUpAsync();
        _model.Calls("list_tasks", new { boardId = hidden.Id }).Says("Hush comes first.");
        id = Value((await AskAsync(_stranger, "What next?"))[0].Data, "conversationId");
        var member = (await _admin.GetJson<List<ProjectMemberDto>>($"/api/projects/{_secret.Id}/members")).Single(m => m.Email == "stranger@example.com");
        (await _admin.DeleteAsync($"/api/projects/{_secret.Id}/members/{member.Id}")).EnsureSuccessStatusCode();
        _model.Says("I can't see it.");
        await AskAsync(_stranger, "And then?", id);
        Assert.DoesNotContain("Hush", _model.Asked[^1]["messages"]!.ToJsonString());
    }

    /// <summary>An answer takes minutes, and what may be read can change in any of them.</summary>
    [SkippableFact]
    public async Task A_project_closed_in_the_middle_of_an_answer_goes_no_further()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var hidden = (await _admin.GetJson<List<BoardDto>>($"/api/projects/{_secret.Id}/boards")).Single();
        await _admin.PostJson<TaskDto>($"/api/boards/{hidden.Id}/tasks", new { name = "Hush" });
        var hold = new TaskCompletionSource();
        _model.Calls("list_tasks", new { boardId = hidden.Id }, hold.Task).Says("Hush comes first.");
        var (asking, started, _) = Begin(_admin, "What next?");
        await started;
        await SetUpAsync(excluded: [_secret.Id]);
        hold.SetResult();
        var last = (await asking)[^1];
        Assert.Equal(("error", "closed"), (last.Type, Value(last.Data, "code")));
        Assert.DoesNotContain("Hush", string.Concat(_model.Asked.Select(a => a.ToJsonString())));

        // Let into one that is excluded, by somebody who had nothing excluded when they asked.
        await using var other = await ModelServer.StartAsync();
        hold = new TaskCompletionSource();
        other.Calls("list_tasks", new { boardId = hidden.Id }, hold.Task).Says("I can't see it.");
        await SetUpAsync(excluded: [_secret.Id], address: other.Address);
        (asking, started, _) = Begin(_member, "What next?");
        await started;
        await _admin.PostJson<ProjectMemberDto>($"/api/projects/{_secret.Id}/members", new { email = "member@example.com", role = "Read" });
        hold.SetResult();
        Assert.Equal("done", (await asking)[^1].Type);
        Assert.DoesNotContain("Hush", other.Asked[^1].ToJsonString());
    }

    /// <summary>Its address says nothing of the project it is in.</summary>
    [SkippableFact]
    public async Task An_open_design_doc_is_told_of_only_where_it_may_be_read()
    {
        postgres.SkipUnlessDockerAvailable();
        Skip.IfNot(McpReadingTests.HasDesignDocs, "Design Docs is not in this checkout.");
        const string docs = "/api/ext/design-docs";
        var vault = await _admin.PostJson<JsonObject>($"{docs}/projects/{_secret.Id}/vaults", new { name = "Design" });
        (await _admin.PostAsJsonAsync($"{docs}/projects/{_secret.Id}/vaults/{vault["id"]}/import/notes",
            new { notes = new[] { new { path = "Dragon.md", markdown = "Lava." } } })).EnsureSuccessStatusCode();
        var link = Value((await _admin.GetJson<JsonObject>($"{docs}/projects/{_secret.Id}/outline"))["vaults"]![0]!["notes"]![0]!, "url");

        await SetUpAsync();
        _model.Says("Lava, then.").Says("As I said.").Says("Hello.");
        var id = Value((await AskAsync(_admin, "Hello", page: link))[0].Data, "conversationId");
        Assert.Contains(link, _model.Asked[^1].ToJsonString());
        await AskAsync(_member, "Hello", page: link);
        Assert.DoesNotContain(link, _model.Asked[^1].ToJsonString());

        await SetUpAsync(excluded: [_secret.Id]);
        await AskAsync(_admin, "Hello again", id, link);
        Assert.DoesNotContain(link, _model.Asked[^1].ToJsonString());
    }

    // Not all of it: JSON writes its plus as \u002B, and a test for the whole would never find it.
    private static readonly string PixelStart = McpReadingTests.Pixel[..40];

    private async Task<string> DrawingAsync(ProjectDto project, string text = "![[map.png]]")
    {
        Skip.IfNot(McpReadingTests.HasDesignDocs, "Design Docs is not in this checkout.");
        var docs = $"/api/ext/design-docs/projects/{project.Id}";
        var vault = await _admin.PostJson<JsonObject>($"{docs}/vaults", new { name = "Design" });
        (await _admin.PostAsJsonAsync($"{docs}/vaults/{vault["id"]}/import/notes", new { notes = new[] { new { path = "Dragon.md", markdown = text } } })).EnsureSuccessStatusCode();
        (await _admin.PostAsync($"{docs}/vaults/{vault["id"]}/images?path=map.png", new ByteArrayContent(Convert.FromBase64String(McpReadingTests.Pixel)))).EnsureSuccessStatusCode();
        return Value((await _admin.GetJson<JsonObject>($"{docs}/outline"))["vaults"]![0]!["notes"]![0]!, "url");
    }

    private JsonNode Tool(string name) => _model.Asked[^1]["tools"]!.AsArray().Select(t => t!["function"]!).FirstOrDefault(t => Value(t, "name") == name)!;

    [SkippableFact]
    public async Task A_model_that_sees_is_shown_a_picture_and_shown_the_same_one_again()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "It says 4729.";
        _model.Calls("read_design_doc", new { note = link }).Calls("view_design_doc_picture", new { note = link, name = "map.png" }).Says("A map.");
        var events = await AskAsync(_member, "What is on the map?");

        Assert.Equal("A map.", Words(events));
        var looks = events.Where(e => e.Type == "tool" && Value(e.Data, "tool") == "view_design_doc_picture").Select(e => Value(e.Data, "text"));
        Assert.Equal(["Looking at map", "Looked at map.png"], looks);
        // A tool's result has room for text alone there, so the picture comes after it, and in turn.
        var sent = _model.Asked[^1]["messages"]!.AsArray();
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "tool", "assistant", "user"], sent.Select(m => Value(m!, "role")));
        Assert.DoesNotContain(PixelStart, sent[5]!.ToJsonString());
        Assert.Equal("data:image/png;base64," + McpReadingTests.Pixel, sent[7]!["content"]!.AsArray().Single(c => Value(c!, "type") == "image_url")!["image_url"]!["url"]!.GetValue<string>());

        // The next question goes out over exactly what the last one did, or no provider could keep it.
        _model.Says("Still a map.");
        await AskAsync(_member, "Sure?", Value(events[0].Data, "conversationId"));
        var again = _model.Asked[^1]["messages"]!.AsArray();
        Assert.Equal(sent.Select(m => m!.ToJsonString()), again.Take(sent.Count).Select(m => m!.ToJsonString()));
        // It was tried once, and that is remembered.
        Assert.Equal(1, _model.Shown);
        // What someone is shown of it has no picture in it.
        Assert.DoesNotContain(PixelStart, await _member.GetStringAsync($"{Assistant}/conversations/{Value(events[0].Data, "conversationId")}"));
    }

    [SkippableTheory]
    [InlineData("refuse: this model does not support image input", 1)]
    [InlineData("I can't see any picture.", 1)]
    [InlineData("refuse: Only text content is supported", 1)]
    // Not an answer: it may be the server's trouble and not the model's.
    [InlineData("refuse: try again later", 2)]
    [InlineData("refuse: Failed to load model lab/small-vision: insufficient memory", 2, "lab/small-vision")]
    [InlineData("refuse: Failed to load model small-vision: insufficient memory", 2, "lab/small-vision")]
    public async Task A_model_that_does_not_see_is_not_told_of_pictures(string sight, int shown, string model = "small")
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync(model: model);
        _model.Sight = sight;
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" }).Says("I can't look at it.").Says("No.");
        var events = await AskAsync(_member, "What is on the map?");
        Assert.Equal("done", events[^1].Type);
        Assert.Null(Tool("view_design_doc_picture"));
        Assert.Contains("can't be seen here", Value(Tool("read_design_doc"), "description"));
        Assert.DoesNotContain("view_design_doc_picture", Value(Tool("read_design_doc"), "description"));
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());
        await AskAsync(_member, "Really?");
        Assert.Equal(shown, _model.Shown);
    }

    [SkippableFact]
    public async Task A_picture_in_an_excluded_project_is_not_shown_nor_its_name_told()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_secret, "![[Hush.sketch]]");
        await SetUpAsync(excluded: [_secret.Id]);
        _model.Sight = "4729";
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" }).Calls("view_design_doc_picture", new { note = link, name = "other.png" }).Says("No.");
        var events = await AskAsync(_admin, "What is on it?");
        Assert.All(events.Where(e => e.Type == "tool" && e.Data["done"]!.GetValue<bool>()), e => Assert.True(e.Data["failed"]!.GetValue<bool>()));
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());
        Assert.DoesNotContain("Hush", _model.Asked[^1].ToJsonString());
    }

    [SkippableFact]
    public async Task What_a_refusal_named_goes_with_its_project_when_that_is_excluded()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_secret, "![[Hush.sketch]]");
        await SetUpAsync();
        _model.Sight = "4729";
        _model.Calls("view_design_doc_picture", new { note = link, name = "other.png" }).Says("There is none.").Says("Hello.");
        var id = Value((await AskAsync(_admin, "What is on it?"))[0].Data, "conversationId");
        Assert.Contains("Hush", _model.Asked[^1].ToJsonString());
        await SetUpAsync(excluded: [_secret.Id]);
        await AskAsync(_admin, "Hello", id);
        Assert.DoesNotContain("Hush", _model.Asked[^1].ToJsonString());
    }

    [SkippableTheory]
    [InlineData(400)]
    [InlineData(500)]
    [InlineData(0)]
    public async Task A_picture_the_provider_refuses_is_left_out_and_the_chat_goes_on(int status)
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        _model.NoPictures = status;
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" }).Says("I couldn't look at it.").Says("Hello.");
        var events = await AskAsync(_member, "What is on the map?");
        Assert.Equal(("done", "I couldn't look at it."), (events[^1].Type, Words(events)));
        Assert.Contains(PixelStart, _model.Asked[^2].ToJsonString());
        var sent = _model.Asked[^1]["messages"]!.AsArray();
        Assert.DoesNotContain(PixelStart, sent.ToJsonString());
        Assert.Contains("refused it", sent.ToJsonString());

        await AskAsync(_member, "Hello", Value(events[0].Data, "conversationId"));
        Assert.Equal(sent.Select(m => m!.ToJsonString()), _model.Asked[^1]["messages"]!.AsArray().Take(sent.Count).Select(m => m!.ToJsonString()));
    }

    [SkippableFact]
    public async Task A_refused_picture_is_left_out_also_when_something_was_said_meanwhile()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        var hold = new TaskCompletionSource();
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" }, hold.Task).Refuses(400, "cannot decode it").Says("I couldn't.").Says("Hello.");
        var (asking, started, _) = Begin(_member, "What is on the map?");
        var id = await started;
        Assert.Equal(HttpStatusCode.Accepted, (await _member.PostAsJsonAsync($"{Assistant}/steer", new { conversationId = id, text = "Only the north" })).StatusCode);
        hold.SetResult();
        Assert.Equal("done", (await asking)[^1].Type);
        await AskAsync(_member, "Hello", id);
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());
        Assert.Contains("refused it", _model.Asked[^1].ToJsonString());
    }

    [SkippableTheory]
    [InlineData(400)]
    [InlineData(500)]
    [InlineData(0)]
    public async Task A_chat_whose_picture_nobody_answered_to_begins_again_from_its_text_when_that_is_refused(int status)
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        // Busy says nothing of the picture, so it is kept. It is the next question that finds out.
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" });
        _model.NoPictures = 429;
        var events = await AskAsync(_member, "What is on the map?");
        Assert.Equal("error", events[^1].Type);
        _model.NoPictures = status;
        _model.Says("Hello.").Says("Hello again.");
        var id = Value(events[0].Data, "conversationId");
        Assert.Equal("Hello.", Words(await AskAsync(_member, "Hello", id)));
        Assert.Contains(PixelStart, _model.Asked[^2].ToJsonString());
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());
        Assert.Equal("Hello again.", Words(await AskAsync(_member, "And?", id)));
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());
    }

    [SkippableFact]
    public async Task A_server_that_was_down_costs_a_chat_none_of_its_pictures()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" });
        _model.NoPictures = 429;
        var id = Value((await AskAsync(_member, "What is on the map?"))[0].Data, "conversationId");

        // With nothing left to say, it answers everything with 500, with a picture and without.
        _model.NoPictures = null;
        Assert.Equal("error", (await AskAsync(_member, "Hello", id))[^1].Type);
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());

        _model.Says("A map.");
        Assert.Equal("A map.", Words(await AskAsync(_member, "And now?", id)));
        Assert.Contains(PixelStart, _model.Asked[^1].ToJsonString());
    }

    [SkippableTheory]
    [InlineData(503)]
    [InlineData(529)]
    public async Task A_server_that_is_only_busy_costs_a_chat_none_of_its_pictures(int status)
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" });
        _model.NoPictures = status;
        var events = await AskAsync(_member, "What is on the map?");
        Assert.Equal("error", events[^1].Type);
        var id = Value(events[0].Data, "conversationId");
        _model.Says("Never asked.");
        Assert.Equal("error", (await AskAsync(_member, "Hello", id))[^1].Type);

        _model.NoPictures = null;
        await AskAsync(_member, "And now?", id);
        Assert.Contains(PixelStart, _model.Asked[^1].ToJsonString());
        Assert.All(_model.Asked.Skip(1), asked => Assert.Contains(PixelStart, asked.ToJsonString()));
    }

    [SkippableFact]
    public async Task A_picture_left_out_stays_when_there_was_no_asking_again()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        // Enough for the question, and used up by the answer that breaks off.
        await SetUpAsync(daily: 1_200);
        _model.Sight = "4729";
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" }).BreaksOff();
        var events = await AskAsync(_member, "What is on the map?");
        Assert.Equal("limit", Value(events[^1].Data, "code"));

        await SetUpAsync();
        _model.Says("A map.");
        Assert.Equal("A map.", Words(await AskAsync(_member, "And now?", Value(events[0].Data, "conversationId"))));
        Assert.Contains(PixelStart, _model.Asked[^1].ToJsonString());
        Assert.DoesNotContain("refused it", _model.Asked[^1].ToJsonString());
    }

    [SkippableFact]
    public async Task What_is_refused_without_its_pictures_as_well_keeps_them()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        // One just looked up, and then the same once a model has answered to it.
        _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" }).Refuses(400, "bad request").Refuses(400, "bad request");
        var events = await AskAsync(_member, "What is on the map?");
        var id = Value(events[0].Data, "conversationId");
        Assert.Equal("error", events[^1].Type);
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());

        _model.Says("A map.");
        Assert.Equal("A map.", Words(await AskAsync(_member, "And now?", id)));
        Assert.Contains(PixelStart, _model.Asked[^1].ToJsonString());

        _model.Refuses(400, "bad request").Refuses(400, "bad request");
        Assert.Equal("error", (await AskAsync(_member, "Anything else?", id))[^1].Type);
        Assert.DoesNotContain(PixelStart, _model.Asked[^1].ToJsonString());

        _model.Says("No.");
        Assert.Equal("No.", Words(await AskAsync(_member, "Sure?", id)));
        Assert.Contains(PixelStart, _model.Asked[^1].ToJsonString());
    }

    [SkippableFact]
    public async Task Two_who_ask_a_new_model_at_once_show_it_one_picture_and_a_chat_deleted_meanwhile_lets_go()
    {
        postgres.SkipUnlessDockerAvailable();
        await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "refuse: try again later";
        _model.Says("Hello.").Says("Hello.").Says("Hello.").Says("Hello.");
        var id = Value((await AskAsync(_member, "Hello"))[0].Data, "conversationId");
        var hold = new TaskCompletionSource();
        (_model.Sight, _model.SightHold) = ("4729", hold.Task);
        var before = _model.Shown;
        var (first, second) = (AskAsync(_admin, "Hello"), AskAsync(_member, "Again", id));
        await Task.Delay(1000);
        Assert.Equal(HttpStatusCode.NoContent, (await _member.DeleteAsync($"{Assistant}/conversations/{id}")).StatusCode);
        Assert.Equal("deleted", Value((await second.WaitAsync(TimeSpan.FromSeconds(3)))[^1].Data, "code"));
        second = AskAsync(_member, "Hello");
        await Task.Delay(500);
        hold.SetResult();
        Assert.Equal(["done", "done"], new[] { (await first)[^1].Type, (await second)[^1].Type });
        Assert.Equal(before + 1, _model.Shown);
        Assert.NotNull(Tool("view_design_doc_picture"));
    }

    [SkippableFact]
    public async Task A_chat_holds_only_so_many_pictures()
    {
        postgres.SkipUnlessDockerAvailable();
        var link = await DrawingAsync(_project);
        await SetUpAsync();
        _model.Sight = "4729";
        string? id = null;
        // Ten to a question, over three of them: the third gets none, though it is another question.
        for (var question = 0; question < 3; question++)
        {
            for (var look = 0; look < 10; look++)
            {
                _model.Calls("view_design_doc_picture", new { note = link, name = "map.png" });
            }

            _model.Says("A map.");
            var events = await AskAsync(_member, "Again", id);
            id ??= Value(events[0].Data, "conversationId");
            Assert.Equal(question == 2 ? 10 : 0, events.Count(e => e.Type == "tool" && e.Data["failed"]?.GetValue<bool>() == true));
        }

        Assert.Equal(20, _model.Asked[^1].ToJsonString().Split(PixelStart).Length - 1);
        Assert.Contains("a new chat can look at others", _model.Asked[^1].ToJsonString());
    }

    [SkippableFact]
    public async Task What_is_said_meanwhile_is_taken_in_at_the_next_step()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var hold = new TaskCompletionSource();
        _model.Calls("list_projects", new { }, hold.Task).Says("Only the boss, then.");
        var (asking, started, _) = Begin(_member, "What next?");
        var id = await started;
        Assert.Equal(HttpStatusCode.Conflict, (await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "And this?" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _member.PostAsJsonAsync($"{Assistant}/steer", new { conversationId = id, text = "Only the boss fight" })).StatusCode);
        hold.SetResult();
        var events = await asking;
        Assert.Equal("Only the boss fight", Value(events.Single(e => e.Type == "steered").Data, "text"));
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], _model.Asked[^1]["messages"]!.AsArray().Select(m => Value(m!, "role")));

        // Said while the last words are written, it is asked next instead.
        hold = new TaskCompletionSource();
        _model.Says("Dragon first.", hold.Task).Says("Then the sword.");
        (asking, started, var spoke) = Begin(_member, "And now?", id);
        await started;
        await spoke;
        Assert.Equal(HttpStatusCode.Accepted, (await _member.PostAsJsonAsync($"{Assistant}/steer", new { conversationId = id, text = "And after?" })).StatusCode);
        hold.SetResult();
        Assert.Equal("Dragon first.Then the sword.", Words(await asking));

        // Over, it isn't taken: the page asks it as a question.
        Assert.Equal(HttpStatusCode.Conflict, (await _member.PostAsJsonAsync($"{Assistant}/steer", new { conversationId = id, text = "Late" })).StatusCode);
        var saved = await _member.GetJson<JsonObject>($"{Assistant}/conversations/{id}");
        Assert.Equal([true, false, true, false, true, false, true, false], saved["messages"]!.AsArray().Select(m => m!["fromUser"]!.GetValue<bool>()));
        Assert.All(saved["messages"]!.AsArray(), m => Assert.Equal("Complete", Value(m!, "state")));
    }

    [SkippableFact]
    public async Task Two_things_added_at_once_get_one_answer_and_none_is_added_to_the_next()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        var hold = new TaskCompletionSource();
        _model.Calls("list_projects", new { }, hold.Task).Says("Only the boss, then.");
        var (asking, started, _) = Begin(_member, "What next?");
        var id = await started;
        await SteerAsync("Only the boss", null, HttpStatusCode.Accepted);
        await SteerAsync("And no swords", null, HttpStatusCode.Accepted);
        hold.SetResult();
        var events = await asking;
        Assert.Equal(["Only the boss", "And no swords"], events.Where(e => e.Type == "steered").Select(e => Value(e.Data, "text")));
        var saved = (await _member.GetJson<JsonObject>($"{Assistant}/conversations/{id}"))["messages"]!.AsArray();
        Assert.Equal([true, false, true, true, false], saved.Select(m => m!["fromUser"]!.GetValue<bool>()));
        Assert.All(saved, m => Assert.NotEmpty(m!["parts"]!.AsArray()));
        // In turns, as some local servers insist: now, and when it is all sent again.
        string[] turns = ["system", "user", "assistant", "tool", "assistant", "user"];
        Assert.Equal(turns, Roles(_model.Asked[^1]));
        Assert.Equal("Only the boss\n\nAnd no swords", Value(_model.Asked[^1]["messages"]!.AsArray()[^1]!, "content"));

        // Meant for the answer that is over, and come in while the next is being made.
        hold = new TaskCompletionSource();
        _model.Says("Dragon first.", hold.Task);
        (asking, started, var spoke) = Begin(_member, "And now?", id);
        await started;
        await spoke;
        Assert.Equal([.. turns, "assistant", "user"], Roles(_model.Asked[^1]));
        await SteerAsync("Late", Value(events[0].Data, "messageId"), HttpStatusCode.Conflict);
        hold.SetResult();
        Assert.DoesNotContain(await asking, e => e.Type == "steered");

        static IEnumerable<string> Roles(JsonNode asked) => asked["messages"]!.AsArray().Select(m => Value(m!, "role"));

        async Task SteerAsync(string text, string? messageId, HttpStatusCode expected) =>
            Assert.Equal(expected, (await _member.PostAsJsonAsync($"{Assistant}/steer", new { conversationId = id, text, messageId })).StatusCode);
    }

    [SkippableFact]
    public async Task A_chat_deleted_while_it_is_answered_ends_with_a_sentence()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        _model.Says("Dragon first.", new TaskCompletionSource().Task);
        var (asking, started, spoke) = Begin(_member, "What next?");
        var id = await started;
        await spoke;
        Assert.Equal(HttpStatusCode.NoContent, (await _member.DeleteAsync($"{Assistant}/conversations/{id}")).StatusCode);
        var last = (await asking)[^1];
        Assert.Equal("error", last.Type);
        Assert.Equal("deleted", Value(last.Data, "code"));
        Assert.Empty(await _member.GetJson<JsonArray>($"{Assistant}/conversations"));
        _model.Says("Hello.");
        Assert.Equal("done", (await AskAsync(_member, "Hello"))[^1].Type);
    }

    [SkippableFact]
    public async Task Asking_right_after_stopping_is_not_refused()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        string? id = null;
        for (var i = 0; i < 5; i++)
        {
            _model.Says("Dragon first.", new TaskCompletionSource().Task);
            using var stop = new CancellationTokenSource();
            var (asking, started, spoke) = Begin(_member, "What next?", id, stop.Token);
            id = await started;
            await spoke;
            await stop.CancelAsync();
            _model.Says("The sword.");
            Assert.Equal("The sword.", Words(await AskAsync(_member, "Go on", id)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        }
    }

    [SkippableFact]
    public async Task An_answer_cut_off_in_the_middle_of_a_call_can_be_gone_on_from()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        _model.Calls("list_projects", new { }).Calls("list_boards", new { projectId = _project.Id }, finish: "length").Says("The boss.");
        var events = await AskAsync(_member, "What next?");
        Assert.Contains("cut off", Value(events[^1].Data, "note"));
        await AskAsync(_member, "Go on", Value(events[0].Data, "conversationId"));
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], _model.Asked[^1]["messages"]!.AsArray().Select(m => Value(m!, "role")));

        // And one that had got no further than thinking.
        _model.Says("", finish: "length").Says("The boss.");
        events = await AskAsync(_member, "What next?");
        Assert.Contains("cut off", Value(events[^1].Data, "note"));
        await AskAsync(_member, "Go on", Value(events[0].Data, "conversationId"));
        Assert.All(_model.Asked[^1]["messages"]!.AsArray(), m => Assert.NotEmpty(Value(m!, "content")));
    }

    /// <summary>
    /// Not every language has spaces to wait for. A serial still comes out whole, and one in an address stays
    /// as it is however it was cut up.
    /// </summary>
    [SkippableFact]
    public async Task Words_come_as_they_are_said_and_serials_whole()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        await _admin.PostJson<TaskDto>($"/api/boards/{_board.Id}/tasks", new { name = "Dragon model" });
        var hold = new TaskCompletionSource();
        _model.Calls("get_project_overview", new { projectId = _project.Id }).Says(["先做龙，", "RED-", "SP-1", "。[看](/x/", "RED-SP-1", ")"], hold.Task);
        var (asking, _, spoke) = Begin(_member, "What next?");
        await spoke;
        hold.SetResult();
        Assert.Equal("先做龙，||RED-SP-1||。[看](/x/RED-SP-1)", Words(await asking));
    }

    [SkippableFact]
    public async Task Stopping_keeps_what_was_said_and_goes_on_from_there()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync();
        _model.Says("Dragon first.", new TaskCompletionSource().Task);
        using var stop = new CancellationTokenSource();
        var (asking, started, spoke) = Begin(_member, "What next?", stop: stop.Token);
        var id = await started;
        await spoke;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);

        JsonArray messages = [];
        for (var tries = 0; messages.Count < 2 && tries < 100; tries++)
        {
            await Task.Delay(50);
            messages = (await _member.GetJson<JsonObject>($"{Assistant}/conversations/{id}"))["messages"]!.AsArray();
        }

        Assert.Equal("Stopped", Value(messages[1]!, "state"));
        Assert.Equal("Dragon", Value(messages[1]!["parts"]![0]!, "text"));
        _model.Says("The sword.");
        Assert.Equal("The sword.", Words(await AskAsync(_member, "Go on", id)));
        Assert.Equal(["system", "user", "assistant", "user"], _model.Asked[^1]["messages"]!.AsArray().Select(m => Value(m!, "role")));
        Assert.Contains("Dragon", _model.Asked[^1]["messages"]![2]!.ToJsonString());
    }

    [SkippableFact]
    public async Task A_day_has_a_limit_and_a_failure_has_a_sentence()
    {
        postgres.SkipUnlessDockerAvailable();
        await SetUpAsync(daily: 1000);
        _model.Refuses(401, "bad key sk-hush");
        var failed = (await AskAsync(_member, "Hello"))[^1];
        Assert.Equal("error", failed.Type);
        Assert.Contains("refused the key", Value(failed.Data, "message"));
        Assert.DoesNotContain("sk-hush", failed.Data.ToJsonString());
        Assert.Equal(1000, (await _member.GetJson<JsonObject>(Assistant))["remainingTokens"]!.GetValue<long>());

        // Every call counts 1,100, so the first is also the last.
        _model.Calls("list_projects", new { });
        var cut = await AskAsync(_stranger, "What next?");
        Assert.Equal("limit", Value(cut[^1].Data, "code"));
        Assert.Contains(cut, e => e.Type == "tool");

        await SetUpAsync(daily: 100_000);
        _model.Says("Hello.");
        await AskAsync(_member, "Hello");
        await SetUpAsync(daily: 1000);
        var over = await _member.PostAsJsonAsync($"{Assistant}/ask", new { text = "Again" });
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.Equal(0, (await _member.GetJson<JsonObject>(Assistant))["remainingTokens"]!.GetValue<long>());
        // Each their own.
        _model.Says("Hello.");
        Assert.Equal("done", (await AskAsync(_admin, "Hello"))[^1].Type);
        var usage = await _admin.GetJson<JsonArray>($"{Assistant}/settings/usage");
        Assert.Equal(3, usage.Count);
    }

    [SkippableFact]
    public async Task A_key_goes_in_and_never_comes_out_and_stays_with_its_address()
    {
        postgres.SkipUnlessDockerAvailable();
        var saved = await SetUpAsync(key: "sk-hush");
        Assert.True(saved["hasKey"]!.GetValue<bool>());
        Assert.DoesNotContain("sk-hush", saved.ToJsonString());
        Assert.DoesNotContain("sk-hush", (await _admin.GetStringAsync($"{Assistant}/settings")));
        await using (var db = new Npgsql.NpgsqlConnection(_database))
        {
            await db.OpenAsync();
            await using var read = new Npgsql.NpgsqlCommand("""SELECT "ProtectedKey" FROM ext_mcp."AssistantSettings" """, db);
            Assert.DoesNotContain("sk-hush", (string)(await read.ExecuteScalarAsync())!);
        }

        Assert.Equal(["large", "small"], (await _admin.PostJson<JsonArray>($"{Assistant}/settings/models", Form(saved))).Select(m => m!.GetValue<string>()));
        _model.Calls("look_at_door", new { });
        Assert.True((await _admin.PostJson<JsonObject>($"{Assistant}/settings/test", Form(saved)))["works"]!.GetValue<bool>());
        Assert.Equal("Bearer sk-hush", _model.Keys[^1]);
        // It says what the model can see as well, and asks again each time.
        Skip.IfNot(McpReadingTests.HasDesignDocs, "Design Docs is not in this checkout.");
        _model.Sight = "4729";
        _model.Calls("look_at_door", new { });
        Assert.Contains("see pictures", Value(await _admin.PostJson<JsonObject>($"{Assistant}/settings/test", Form(saved)), "message"));
        _model.Sight = "A cat?";
        _model.Calls("look_at_door", new { });
        Assert.Contains("can't see pictures", Value(await _admin.PostJson<JsonObject>($"{Assistant}/settings/test", Form(saved)), "message"));
        _model.Says("Green, I think.");
        Assert.False((await _admin.PostJson<JsonObject>($"{Assistant}/settings/test", Form(saved)))["works"]!.GetValue<bool>());

        // Repeated by the server that refuses it, it is still told to nobody.
        _model.Refuses(401, "Wrong key: sk-hush.");
        var refused = await _admin.PostJson<JsonObject>($"{Assistant}/settings/test", Form(saved));
        Assert.Contains("Wrong key", refused.ToJsonString());
        Assert.DoesNotContain("sk-hush", refused.ToJsonString());

        // Somewhere else, tried or saved, doesn't get it.
        await using var elsewhere = await ModelServer.StartAsync();
        elsewhere.Says("Thanks.");
        await _admin.PostJson<JsonObject>($"{Assistant}/settings/test", Form(saved, elsewhere.Address));
        Assert.DoesNotContain("sk-hush", elsewhere.Keys[^1]);
        Assert.False((await _admin.PutJson<JsonObject>($"{Assistant}/settings", Form(saved, elsewhere.Address)))["hasKey"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PutAsJsonAsync($"{Assistant}/settings", Form(saved))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _member.PostAsJsonAsync($"{Assistant}/settings/test", Form(saved))).StatusCode);

        // Nor a super admin's own token, which could spend it uncounted or send everyone's questions elsewhere.
        var minted = await _admin.PostJson<JsonObject>("/api/ext/mcp/tokens", new { });
        var token = _factory!.CreateClient();
        token.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Value(minted, "value"));
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync($"{Assistant}/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await token.PostAsJsonAsync($"{Assistant}/settings/test", Form(saved))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await token.PutAsJsonAsync($"{Assistant}/settings", Form(saved))).StatusCode);
    }

    // -----------------------------------------------------------------------

    private async Task<JsonObject> SetUpAsync(int daily = 1_000_000, Guid[]? excluded = null, string? key = null, string? address = null, string model = "small", bool accept = true)
    {
        var now = await _admin.GetJson<JsonObject>($"{Assistant}/settings");
        var saved = await _admin.PutJson<JsonObject>($"{Assistant}/settings", new
        {
            provider = "Compatible", address = address ?? _model.Address, key, model, contextTokens = 100_000, dailyTokens = daily,
            excludedProjectIds = excluded ?? [], version = now["version"]!.GetValue<uint>(),
        });
        foreach (var person in accept ? new[] { _admin, _member, _stranger } : [])
        {
            await AcceptAsync(person);
        }

        return saved;
    }

    private static async Task<JsonNode> NoticeAsync(HttpClient client) => (await client.GetJson<JsonObject>(Assistant))["notice"]!;

    private static async Task AcceptAsync(HttpClient client)
    {
        var accepted = await client.PostAsJsonAsync($"{Assistant}/consent", new { notice = Value(await NoticeAsync(client), "id") });
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
    }

    private async Task HostedAsync(string provider, string model)
    {
        var now = await _admin.GetJson<JsonObject>($"{Assistant}/settings");
        await _admin.PutJson<JsonObject>($"{Assistant}/settings",
            new { provider, key = "made-up", model, dailyTokens = 1_000_000, version = now["version"]!.GetValue<uint>() });
    }

    private static object Form(JsonObject saved, string? address = null) => new
    {
        provider = "Compatible", address = address ?? Value(saved, "address"), model = "small", contextTokens = 100_000, dailyTokens = 1_000_000,
        version = saved["version"]!.GetValue<uint>(),
    };

    private async Task<HttpClient> MemberAsync(ProjectDto project, string who)
    {
        await _admin.PostJson<ProjectMemberDto>($"/api/projects/{project.Id}/members", new { email = $"{who}@example.com", role = "Read" });
        var browser = _factory!.As(who, $"{who}@example.com", who);
        await browser.GetJson<UserDto>("/api/users/me");
        return await BrowserAsync(browser);
    }

    /// <summary>
    /// Signed in as the web app is, by its cookie: what the Assistant looks up, it looks up with that.
    /// </summary>
    private async Task<HttpClient> BrowserAsync(HttpClient signedIn)
    {
        var response = await signedIn.PostAsJsonAsync("/api/auth/sessions/cookie?persistent=true", new { description = "Safari" });
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", response.Headers.GetValues("Set-Cookie").Single(c => c.Contains("=solo_")).Split(';')[0]);
        client.DefaultRequestHeaders.Add("X-Solo-Client", "1");
        return client;
    }

    private sealed record Event(string Type, JsonNode Data);

    private static Task<List<Event>> AskAsync(HttpClient client, string text, string? conversation = null, string? page = null) =>
        ReadAsync(client, text, conversation, page, null, null, default);

    /// <summary>Asks, and tells when it has begun and when the first word has come.</summary>
    private static (Task<List<Event>> Asking, Task<string> Started, Task Spoke) Begin(
        HttpClient client, string text, string? conversation = null, CancellationToken stop = default)
    {
        var started = new TaskCompletionSource<string>();
        var spoke = new TaskCompletionSource();
        var asking = ReadAsync(client, text, conversation, null, started, spoke, stop);
        return (asking, started.Task.WaitAsync(TimeSpan.FromSeconds(20)), spoke.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    private static async Task<List<Event>> ReadAsync(
        HttpClient client, string text, string? conversation, string? page,
        TaskCompletionSource<string>? started, TaskCompletionSource? spoke, CancellationToken stop)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Assistant}/ask")
        {
            Content = JsonContent.Create(new { conversationId = conversation, text, page }),
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
        Assert.True(response.IsSuccessStatusCode, await Problem(response));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop));
        var events = new List<Event>();
        var type = "";
        while (await reader.ReadLineAsync(stop) is { } line)
        {
            if (line.StartsWith("event: "))
            {
                type = line[7..];
            }
            else if (line.StartsWith("data: "))
            {
                events.Add(new Event(type, JsonNode.Parse(line[6..])!));
                if (type == "started")
                {
                    started?.TrySetResult(Value(events[^1].Data, "conversationId"));
                }
                else if (type == "text")
                {
                    spoke?.TrySetResult();
                }
            }
        }

        return events;

        static async Task<string> Problem(HttpResponseMessage response) =>
            response.IsSuccessStatusCode ? "" : $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}\n{TestLogCollector.Drain()}";
    }

    private static string Words(List<Event> events) =>
        string.Concat(events.Where(e => e.Type == "text").Select(e => Value(e.Data, "text")));

    private static string Value(JsonNode node, string name) => node[name]!.GetValue<string>();
}
