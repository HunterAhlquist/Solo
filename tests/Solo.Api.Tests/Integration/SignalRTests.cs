using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Solo.Shared;
using Solo.Shared.Dtos;
using Solo.Shared.Hubs;
using Xunit;

namespace Solo.Api.Tests.Integration;

[Collection("postgres")]
public sealed class SignalRTests(PostgresFixture postgres) : IAsyncLifetime
{
    private SoloApiFactory _factory = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        if (!postgres.DockerAvailable)
        {
            return;
        }

        _factory = new SoloApiFactory(await postgres.CreateDatabaseAsync("signalr"), [SoloApiFactory.FixtureDirectory]);
        _admin = _factory.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(_admin);
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    private HubConnection Connect(string sub, string email, string name)
    {
        return new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, BoardHubConstants.Path), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.Headers[TestAuthHandler.SubHeader] = sub;
                options.Headers[TestAuthHandler.EmailHeader] = email;
                options.Headers[TestAuthHandler.NameHeader] = name;
            })
            .Build();
    }

    [SkippableFact]
    public async Task SaveBroadcasts_ReachOtherBoardMembers_ButNotTheSender()
    {
        postgres.SkipUnlessDockerAvailable();

        var project = await _admin.PostJson<ProjectDto>(
            "/api/projects", new { name = "Live", alias = "LIVE" });
        var board = await _admin.PostJson<BoardDto>(
            $"/api/projects/{project.Id}/boards", new { name = "Live board", alias = "LIVEB" });

        await using var sender = Connect("admin", "admin@example.com", "Admin");
        await using var receiver = Connect("admin", "admin@example.com", "Admin");

        var received = new TaskCompletionSource<EntityChangedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.On<EntityChangedEvent>(nameof(IBoardClient.EntityChanged), e => received.TrySetResult(e));

        var senderGotEcho = false;
        sender.On<EntityChangedEvent>(nameof(IBoardClient.EntityChanged), _ => senderGotEcho = true);

        await sender.StartAsync();
        await receiver.StartAsync();
        await sender.InvokeAsync(nameof(IBoardHubServer.JoinBoard), board.Id);
        await receiver.InvokeAsync(nameof(IBoardHubServer.JoinBoard), board.Id);

        // REST save carrying the sender's connection id: broadcast excludes it.
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/boards/{board.Id}/tasks")
        {
            Content = JsonContent.Create(new { name = "Broadcast me" }, options: TestClients.Json),
        };
        request.Headers.Add(BoardHubConstants.ConnectionIdHeader, sender.ConnectionId);
        var response = await _admin.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var change = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EntityTypes.Task, change.EntityType);
        Assert.Equal(ChangeKind.Created, change.Kind);
        Assert.NotEqual(Guid.Empty, change.ActorUserId);
        Assert.False(senderGotEcho, "the saving client should not receive its own change event");
    }

    /// <summary>
    /// How the app connects: the hub sees no credential of the client's own,
    /// only hub tickets minted over the API each time the connection asks for one.
    /// </summary>
    [SkippableFact]
    public async Task A_connection_runs_on_hub_tickets_alone()
    {
        postgres.SkipUnlessDockerAvailable();

        var project = await _admin.PostJson<ProjectDto>(
            "/api/projects", new { name = "Tickets", alias = "TICKETS" });
        var board = await _admin.PostJson<BoardDto>(
            $"/api/projects/{project.Id}/boards", new { name = "Ticket board", alias = "TICKB" });

        var minted = 0;
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, BoardHubConstants.Path), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = async () =>
                {
                    minted++;
                    var response = await _admin.PostAsync("/api/auth/hub-ticket", null);
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadFromJsonAsync<string>(TestClients.Json);
                };
            })
            .Build();
        var received = new TaskCompletionSource<EntityChangedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<EntityChangedEvent>(nameof(IBoardClient.EntityChanged), e => received.TrySetResult(e));

        await connection.StartAsync();
        await connection.InvokeAsync(nameof(IBoardHubServer.JoinBoard), board.Id);
        await _admin.PostJson<TaskDto>($"/api/boards/{board.Id}/tasks", new { name = "Heard over a ticket" });

        Assert.Equal(EntityTypes.Task, (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).EntityType);
        Assert.True(minted > 0);
    }

    [SkippableFact]
    public async Task Presence_IsBroadcastToTheBoardGroup()
    {
        postgres.SkipUnlessDockerAvailable();

        var project = await _admin.PostJson<ProjectDto>(
            "/api/projects", new { name = "Presence", alias = "PRESENCE" });
        var board = await _admin.PostJson<BoardDto>(
            $"/api/projects/{project.Id}/boards", new { name = "Presence board", alias = "PRESB" });
        var epicId = (await _admin.PostJson<EpicDto>(
            $"/api/boards/{board.Id}/epics", new { name = "Watched" })).Id;

        await using var watcher = Connect("admin", "admin@example.com", "Admin");
        await using var editor = Connect("admin", "admin@example.com", "Admin");

        var sawEditing = new TaskCompletionSource<BoardPresenceSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.On<BoardPresenceSnapshot>(nameof(IBoardClient.PresenceChanged), snapshot =>
        {
            if (snapshot.Entries.Any(e => e.Mode == PresenceMode.Editing))
            {
                sawEditing.TrySetResult(snapshot);
            }
        });

        await watcher.StartAsync();
        await editor.StartAsync();
        await watcher.InvokeAsync(nameof(IBoardHubServer.JoinBoard), board.Id);
        await editor.InvokeAsync(nameof(IBoardHubServer.JoinBoard), board.Id);
        await editor.InvokeAsync(
            nameof(IBoardHubServer.SetPresence), EntityTypes.Epic, epicId, PresenceMode.Editing);

        var snapshot = await sawEditing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var entry = snapshot.Entries.Single(e => e.Mode == PresenceMode.Editing);
        Assert.Equal(EntityTypes.Epic, entry.EntityType);
        Assert.Equal(epicId, entry.EntityId);
        Assert.Equal("Admin", entry.DisplayName);
    }

    [SkippableFact]
    public async Task NonMembers_CannotJoinBoardGroups()
    {
        postgres.SkipUnlessDockerAvailable();

        var project = await _admin.PostJson<ProjectDto>(
            "/api/projects", new { name = "Locked", alias = "LOCKED" });
        var board = await _admin.PostJson<BoardDto>(
            $"/api/projects/{project.Id}/boards", new { name = "Locked board", alias = "LOCKEDB" });

        // An identity nobody invited doesn't get as far as joining: the hub is
        // on the default policy, which wants a provisioned user.
        await using var uninvited = Connect("drifter", "drifter@example.com", "Drifter");
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => uninvited.StartAsync());
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        // A real user who belongs to another project connects, and still can't
        // join this one's board.
        await MemberElsewhereAsync("outsider@example.com");
        await using var connection = Connect("outsider", "outsider@example.com", "Outsider");
        await connection.StartAsync();
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(
            () => connection.InvokeAsync(nameof(IBoardHubServer.JoinBoard), board.Id));
    }

    /// <summary>Makes <paramref name="email"/> a provisioned user who belongs to a different project.</summary>
    private async Task MemberElsewhereAsync(string email)
    {
        var elsewhere = await _admin.PostJson<ProjectDto>(
            "/api/projects", new { name = "Elsewhere", alias = "ELSE" });
        await _admin.PostJson<ProjectMemberDto>(
            $"/api/projects/{elsewhere.Id}/members", new { email, role = "Read" });
    }

    // -----------------------------------------------------------------------
    // Extension topics (contract 1.4)
    // -----------------------------------------------------------------------

    [SkippableFact]
    public async Task A_published_topic_message_reaches_the_topics_subscribers_only()
    {
        postgres.SkipUnlessDockerAvailable();
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Topics", alias = "TOPICS" });

        await using var listener = Connect("admin", "admin@example.com", "Admin");
        await using var elsewhere = Connect("admin", "admin@example.com", "Admin");
        var received = new TaskCompletionSource<TopicMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => received.TrySetResult(m));
        var strayMessage = false;
        elsewhere.On<TopicMessage>(nameof(IBoardClient.TopicMessage), _ => strayMessage = true);
        await listener.StartAsync();
        await elsewhere.StartAsync();
        await listener.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "test:plan");
        await elsewhere.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "test:other");

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<Solo.Extensibility.ISoloLiveUpdates>()
                .PublishAsync(project.Id, "test:plan", "changed", "42");
        }

        var message = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((project.Id, "test:plan", "changed", "42"), (message.ProjectId, message.Topic, message.Kind, message.Data));
        await Task.Delay(300);
        Assert.False(strayMessage, "a subscriber to another topic heard it");
    }

    // -----------------------------------------------------------------------
    // User topics (contract 1.8)
    // -----------------------------------------------------------------------

    [SkippableFact]
    public async Task A_user_topic_message_reaches_that_user_in_every_tab_and_no_one_else()
    {
        postgres.SkipUnlessDockerAvailable();
        await MemberElsewhereAsync("bob@example.com");
        var me = await _admin.GetJson<UserDto>("/api/users/me");

        await using var tab = Connect("admin", "admin@example.com", "Admin");
        await using var otherTab = Connect("admin", "admin@example.com", "Admin");
        await using var bob = Connect("bob", "bob@example.com", "Bob");
        var heard = new TaskCompletionSource<TopicMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var heardInOtherTab = new TaskCompletionSource<TopicMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => heard.TrySetResult(m));
        otherTab.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => heardInOtherTab.TrySetResult(m));
        var bobHeard = false;
        bob.On<TopicMessage>(nameof(IBoardClient.TopicMessage), _ => bobHeard = true);
        foreach (var connection in new[] { tab, otherTab, bob })
        {
            await connection.StartAsync();
            // The same topic name on every connection: what keeps Bob out is
            // whose it is, not what it's called.
            await connection.InvokeAsync(nameof(IBoardHubServer.SubscribeUserTopic), "test:inbox");
        }

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<Solo.Extensibility.ISoloLiveUpdates>()
                .PublishToUserAsync(me.Id, "test:inbox", "unread", "3");
        }

        var message = await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((Guid.Empty, "test:inbox", "unread", "3"), (message.ProjectId, message.Topic, message.Kind, message.Data));
        await heardInOtherTab.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.False(bobHeard, "another user heard someone else's topic");
    }

    [SkippableFact]
    public async Task A_user_topic_has_no_presence_and_no_project_way_in()
    {
        postgres.SkipUnlessDockerAvailable();

        await using var connection = Connect("admin", "admin@example.com", "Admin");
        await connection.StartAsync();

        // The empty project id user topics are held under is no project to join.
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            connection.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), Guid.Empty, "test:inbox"));

        await connection.InvokeAsync(nameof(IBoardHubServer.SubscribeUserTopic), "test:inbox");
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            connection.InvokeAsync(nameof(IBoardHubServer.SetTopicPresence), Guid.Empty, "test:inbox", PresenceMode.Viewing));
    }

    [SkippableFact]
    public async Task Topic_presence_follows_a_reader_onto_and_off_the_topic()
    {
        postgres.SkipUnlessDockerAvailable();
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Present", alias = "PRESENT" });
        await _admin.PostJson<ProjectMemberDto>($"/api/projects/{project.Id}/members",
            new { email = "reader@example.com", role = "Read" });
        _factory.As("reader", "reader@example.com", "Reader");

        await using var watcher = Connect("admin", "admin@example.com", "Admin");
        var snapshots = new List<TopicPresenceSnapshot>();
        var sawReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawReaderLeave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.On<TopicPresenceSnapshot>(nameof(IBoardClient.TopicPresenceChanged), snapshot =>
        {
            snapshots.Add(snapshot);
            if (snapshot.Entries.Any(e => e.DisplayName == "Reader" && e.Mode == PresenceMode.Viewing))
            {
                sawReader.TrySetResult();
            }
            else if (sawReader.Task.IsCompleted && snapshot.Entries.All(e => e.DisplayName != "Reader"))
            {
                sawReaderLeave.TrySetResult();
            }
        });
        await watcher.StartAsync();
        await watcher.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "test:page");

        var reader = Connect("reader", "reader@example.com", "Reader");
        await reader.StartAsync();
        await reader.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "test:page");
        await reader.InvokeAsync(nameof(IBoardHubServer.SetTopicPresence), project.Id, "test:page", PresenceMode.Viewing);
        await sawReader.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Closing the tab is leaving: the snapshot drops them without an explicit "None".
        await reader.DisposeAsync();
        await sawReaderLeave.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SkippableFact]
    public async Task Only_members_subscribe_and_only_subscribers_report_presence()
    {
        postgres.SkipUnlessDockerAvailable();
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Guarded", alias = "GUARDED" });
        await MemberElsewhereAsync("stranger@example.com");

        await using var stranger = Connect("stranger", "stranger@example.com", "Stranger");
        await stranger.StartAsync();
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(
            () => stranger.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "test:plan"));

        await using var member = Connect("admin", "admin@example.com", "Admin");
        await member.StartAsync();
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(
            () => member.InvokeAsync(nameof(IBoardHubServer.SetTopicPresence), project.Id, "test:plan", PresenceMode.Viewing));
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(
            () => member.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, new string('x', 201)));
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(
            () => member.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, " "));
    }

    // -----------------------------------------------------------------------
    // Access that changes after a connection joined
    // -----------------------------------------------------------------------

    /// <summary>
    /// The hub checks access when a connection joins. Losing it later has to
    /// cut the feed too, or a removed member keeps hearing every change and
    /// seeing who is viewing what until their tab happens to disconnect.
    /// </summary>
    [SkippableFact]
    public async Task A_removed_member_stops_hearing_the_project()
    {
        postgres.SkipUnlessDockerAvailable();
        var (_, left) = await BoardAsync("Left", "LEFT");
        var (keptProject, kept) = await BoardAsync("Kept", "KEPT");
        var membership = await _admin.PostJson<ProjectMemberDto>(
            $"/api/projects/{left.ProjectId}/members", new { email = "leaver@example.com", role = "ReadWrite" });
        await _admin.PostJson<ProjectMemberDto>(
            $"/api/projects/{keptProject.Id}/members", new { email = "leaver@example.com", role = "Read" });

        await using var leaver = Connect("leaver", "leaver@example.com", "Leaver");
        var heard = Listen(leaver);
        await leaver.StartAsync();
        await leaver.InvokeAsync(nameof(IBoardHubServer.JoinBoard), left.Id);

        // Someone still on the board sees the leaver there, then sees them go.
        await using var watcher = Connect("admin", "admin@example.com", "Admin");
        var leaverShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaverGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.On<BoardPresenceSnapshot>(nameof(IBoardClient.PresenceChanged), snapshot =>
        {
            if (snapshot.Entries.Any(e => e.DisplayName == "Leaver"))
            {
                leaverShown.TrySetResult();
            }
            else if (leaverShown.Task.IsCompleted)
            {
                leaverGone.TrySetResult();
            }
        });
        await watcher.StartAsync();
        await watcher.InvokeAsync(nameof(IBoardHubServer.JoinBoard), left.Id);
        await leaver.InvokeAsync(
            nameof(IBoardHubServer.SetPresence), EntityTypes.Board, left.Id, PresenceMode.Viewing);
        await leaverShown.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var removed = await _admin.DeleteAsync($"/api/projects/{left.ProjectId}/members/{membership.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        await leaverGone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await _admin.PostJson<TaskDto>($"/api/boards/{left.Id}/tasks", new { name = "Not for leavers" });
        await AssertHeardNothingAsync(leaver, heard, kept.Id);
    }

    /// <summary>
    /// A connection proves its credential once, when it opens. Revoking the
    /// session that opened it, however that's done, has to close it, or the
    /// desktop app it was stolen with keeps listening.
    /// </summary>
    [SkippableTheory]
    [InlineData("current")]
    [InlineData("device")]
    [InlineData("other devices")]
    [InlineData("everywhere")]
    public async Task Revoking_a_session_closes_the_connection_it_opened(string how)
    {
        postgres.SkipUnlessDockerAvailable();
        var session = await _admin.PostJson<SessionDto>("/api/auth/sessions", new { description = "laptop" });
        using var desktop = new HttpClient(_factory.Server.CreateHandler()) { BaseAddress = _factory.Server.BaseAddress };
        desktop.DefaultRequestHeaders.Authorization = new("Bearer", session.Token);

        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, BoardHubConstants.Path), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = async () =>
                    await (await desktop.PostAsync("/api/auth/hub-ticket", null)).Content
                        .ReadFromJsonAsync<string>(TestClients.Json);
            })
            .Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await connection.StartAsync();

        var revoked = how switch
        {
            "current" => await desktop.DeleteAsync("/api/auth/sessions/current"),
            "device" => await _admin.DeleteAsync(
                $"/api/auth/sessions/{(await _admin.GetJson<List<AuthSessionDto>>("/api/auth/sessions")).Single().Id}"),
            "other devices" => await _admin.DeleteAsync("/api/auth/sessions"),
            _ => await _admin.PostAsync($"/api/admin/users/{session.User.Id}/sign-out-everywhere", null),
        };
        Assert.True(revoked.IsSuccessStatusCode, $"{how}: {revoked.StatusCode}");
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SkippableFact]
    public async Task Revoking_a_parent_session_closes_a_hosted_session_connection()
    {
        postgres.SkipUnlessDockerAvailable();
        var session = await _admin.PostJson<SessionDto>("/api/auth/sessions", new { description = "app" });
        using var app = new HttpClient(_factory.Server.CreateHandler()) { BaseAddress = _factory.Server.BaseAddress };
        app.DefaultRequestHeaders.Authorization = new("Bearer", session.Token);
        var hosted = await app.PostJson<Solo.Api.Controllers.HostedSessionDto>("/api/auth/sessions/hosted", new { });

        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, BoardHubConstants.Path), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult<string?>(hosted.Token);
            })
            .Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await connection.StartAsync();

        var signOut = await app.DeleteAsync("/api/auth/sessions/current");
        Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SkippableFact]
    public async Task Switching_boards_and_unjoined_leaves_stay_isolated_and_validate_presence()
    {
        postgres.SkipUnlessDockerAvailable();
        var (_, first) = await BoardAsync("First", "FRST");
        var (secondProject, second) = await BoardAsync("Second", "SCND");
        var membership = await _admin.PostJson<ProjectMemberDto>(
            $"/api/projects/{first.ProjectId}/members", new { email = "mover@example.com", role = "ReadWrite" });
        await _admin.PostJson<ProjectMemberDto>(
            $"/api/projects/{secondProject.Id}/members", new { email = "mover@example.com", role = "Read" });

        await using var watcher = Connect("admin", "admin@example.com", "Admin");
        await watcher.StartAsync();
        await watcher.InvokeAsync(nameof(IBoardHubServer.JoinBoard), first.Id);

        var firstBoardSnapshots = 0;
        var moverGoneFromFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moverSeenOnFirst = false;
        watcher.On<BoardPresenceSnapshot>(nameof(IBoardClient.PresenceChanged), snapshot =>
        {
            if (snapshot.BoardId != first.Id)
            {
                return;
            }

            Interlocked.Increment(ref firstBoardSnapshots);
            if (snapshot.Entries.Any(e => e.DisplayName == "Mover"))
            {
                moverSeenOnFirst = true;
            }
            else if (moverSeenOnFirst)
            {
                moverGoneFromFirst.TrySetResult();
            }
        });

        await using var mover = Connect("mover", "mover@example.com", "Mover");
        var heard = Listen(mover);
        await mover.StartAsync();

        // Invalid presence modes and oversized entityType strings are rejected.
        await mover.InvokeAsync(nameof(IBoardHubServer.JoinBoard), first.Id);
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            mover.InvokeAsync(nameof(IBoardHubServer.SetPresence), EntityTypes.Board, first.Id, (PresenceMode)99));
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            mover.InvokeAsync(nameof(IBoardHubServer.SetPresence), new string('x', 65), first.Id, PresenceMode.Viewing));
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            mover.InvokeAsync(nameof(IBoardHubServer.SetPresence), "", first.Id, PresenceMode.Viewing));

        await mover.InvokeAsync(nameof(IBoardHubServer.SetPresence), EntityTypes.Board, first.Id, PresenceMode.Viewing);

        // Switching directly to a second board without calling LeaveBoard removes the
        // connection from the first board's group and clears its presence there.
        await mover.InvokeAsync(nameof(IBoardHubServer.JoinBoard), second.Id);
        await moverGoneFromFirst.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Calling LeaveBoard for a board the caller is not joined to broadcasts nothing to it.
        var beforeUnjoinedLeave = Volatile.Read(ref firstBoardSnapshots);
        await mover.InvokeAsync(nameof(IBoardHubServer.LeaveBoard), first.Id);

        // Even after membership on the first project is revoked, mover hears nothing from first.
        await _admin.DeleteAsync($"/api/projects/{first.ProjectId}/members/{membership.Id}");
        await _admin.PostJson<TaskDto>($"/api/boards/{first.Id}/tasks", new { name = "Hidden after switch" });
        await AssertHeardNothingAsync(mover, heard, second.Id);
        Assert.Equal(beforeUnjoinedLeave, Volatile.Read(ref firstBoardSnapshots));
    }

    [SkippableFact]
    public async Task Client_messages_are_scoped_limited_and_relayed_to_other_connections()
    {
        postgres.SkipUnlessDockerAvailable();
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Relay", alias = "RELAY" });
        await using var sender = Connect("admin", "admin@example.com", "Admin");
        await using var other = Connect("admin", "admin@example.com", "Admin");
        await sender.StartAsync();
        await other.StartAsync();
        Task<LiveSendResult> Send(string topic, string data = "payload") => sender.InvokeAsync<LiveSendResult>(
            nameof(IBoardHubServer.SendTopicMessage), project.Id, topic, "echo", data);
        Assert.Equal(LiveSendResult.NotSubscribed, await Send("fixture:doc"));
        foreach (var topic in new[] { "fixture:doc", "unknown:doc", "fixture-other:doc" })
            await sender.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, topic);
        Assert.Equal(LiveSendResult.NoHandler, await Send("unknown:doc"));
        Assert.Equal(LiveSendResult.NoHandler, await Send("fixture-other:doc"));
        Assert.Equal(LiveSendResult.TooLarge, await Send("fixture:doc", new string('a', 48_001)));
        await other.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "fixture:doc");
        var received = new TaskCompletionSource<TopicMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var echoedToSender = false;
        other.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => received.TrySetResult(m));
        sender.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => { if (m.Kind == "echo") echoedToSender = true; });
        Assert.Equal(LiveSendResult.Accepted, await Send("fixture:doc", new string('x', 48_000)));
        Assert.Equal(48_000, (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Data!.Length);
        // A reply is a sentinel on the sender's ordered output stream.
        var sentinel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => { if (m.Kind == "sender") sentinel.TrySetResult(); });
        await sender.InvokeAsync<LiveSendResult>(nameof(IBoardHubServer.SendTopicMessage), project.Id, "fixture:doc", "sender", null);
        await sentinel.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(echoedToSender);
        Assert.Equal(LiveSendResult.Failed, await sender.InvokeAsync<LiveSendResult>(
            nameof(IBoardHubServer.SendTopicMessage), project.Id, "fixture:doc", "fail", null));
        Assert.Equal(LiveSendResult.Failed, await sender.InvokeAsync<LiveSendResult>(
            nameof(IBoardHubServer.SendTopicMessage), project.Id, "fixture:doc", "slow", null));
        _factory.Services.GetRequiredService<Solo.Extensions.ExtensionState>().Disable("fixture", "Test disabled");
        Assert.Equal(LiveSendResult.NoHandler, await Send("fixture:doc"));
    }

    [SkippableFact]
    public async Task A_demotion_refreshes_the_sender_without_reconnecting()
    {
        postgres.SkipUnlessDockerAvailable();
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Roles", alias = "ROLES" });
        var member = await _admin.PostJson<ProjectMemberDto>($"/api/projects/{project.Id}/members",
            new { email = "writer@example.com", role = "ReadWrite" });
        await using var writer = Connect("writer", "writer@example.com", "Writer");
        await writer.StartAsync();
        await writer.InvokeAsync(nameof(IBoardHubServer.SubscribeTopic), project.Id, "fixture:doc");
        async Task<Solo.Extensibility.LiveSender> ReadSender()
        {
            var received = new TaskCompletionSource<TopicMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = writer.On<TopicMessage>(nameof(IBoardClient.TopicMessage), m => received.TrySetResult(m));
            Assert.Equal(LiveSendResult.Accepted, await writer.InvokeAsync<LiveSendResult>(
                nameof(IBoardHubServer.SendTopicMessage), project.Id, "fixture:doc", "sender", null));
            return System.Text.Json.JsonSerializer.Deserialize<Solo.Extensibility.LiveSender>(
                (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Data!)!;
        }
        var initial = await ReadSender();
        Assert.Equal(ProjectRole.ReadWrite, initial.Role);
        Assert.Equal(writer.ConnectionId, initial.ConnectionId);
        var response = await _admin.PutAsJsonAsync($"/api/projects/{project.Id}/members/{member.Id}",
            new { role = "Read", isOwner = false }, TestClients.Json);
        response.EnsureSuccessStatusCode();
        Assert.Equal(ProjectRole.Read, (await ReadSender()).Role);
        await _admin.DeleteAsync($"/api/projects/{project.Id}/members/{member.Id}");
        Assert.Equal(LiveSendResult.NotSubscribed, await writer.InvokeAsync<LiveSendResult>(
            nameof(IBoardHubServer.SendTopicMessage), project.Id, "fixture:doc", "sender", null));
    }

    private async Task<(ProjectDto Project, BoardDto Board)> BoardAsync(string name, string alias)
    {
        var project = await _admin.PostJson<ProjectDto>("/api/projects", new { name, alias });
        var board = await _admin.PostJson<BoardDto>(
            $"/api/projects/{project.Id}/boards", new { name = $"{name} board", alias = $"{alias}B" });
        return (project, board);
    }

    private static List<EntityChangedEvent> Listen(HubConnection connection)
    {
        var heard = new List<EntityChangedEvent>();
        connection.On<EntityChangedEvent>(nameof(IBoardClient.EntityChanged), e =>
        {
            lock (heard)
            {
                heard.Add(e);
            }
        });
        return heard;
    }

    /// <summary>
    /// Asserts the connection heard no change, without waiting on a timeout: a
    /// hub writes to a connection in order, so once the presence snapshot from
    /// joining <paramref name="stillReadable"/> arrives, anything sent to the
    /// connection before it has arrived too.
    /// </summary>
    private static async Task AssertHeardNothingAsync(
        HubConnection connection, List<EntityChangedEvent> heard, Guid stillReadable)
    {
        var sentinel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = connection.On<BoardPresenceSnapshot>(nameof(IBoardClient.PresenceChanged), snapshot =>
        {
            if (snapshot.BoardId == stillReadable)
            {
                sentinel.TrySetResult();
            }
        });
        await connection.InvokeAsync(nameof(IBoardHubServer.JoinBoard), stillReadable);
        await sentinel.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (heard)
        {
            Assert.Empty(heard);
        }
    }
}
