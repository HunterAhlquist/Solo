using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Solo.AI.Client;
using Solo.Shared.Extensibility;

namespace Solo.AI.Tests;

/// <summary>
/// What the chat shows as an answer comes in. The face isn't here: it is a script's, and has its own tests
/// in Solo.AI.Client/js.
/// </summary>
public sealed class AssistantChatTests : ComponentTestBase
{
    private readonly FakeApi _api = new();

    public AssistantChatTests()
    {
        // As long for a script that a test holds back, which is given up on after a second otherwise.
        DefaultWaitTimeout = Time;
        Services.AddSingleton<ISoloClientApi>(_api);
        Services.AddSingleton<ISoloMarkdownRenderer>(new PlainRenderer());
    }

    [Fact]
    public void There_is_nothing_of_it_until_it_is_set_up()
    {
        _api.Available = false;
        Assert.Empty(Render<AssistantEntry>().Markup.Trim());
    }

    [Fact]
    public async Task Nothing_can_be_asked_until_the_notice_is_accepted()
    {
        _api.Notice = Due;
        var chat = Render<AssistantEntry>();
        await AskAsync(chat, "What next?");
        Assert.Empty(_api.Asked);
        Assert.Equal(["An AI.", "Sent to Anthropic."], chat.FindAll(".assistant__notice p").Select(p => p.TextContent));
        Assert.True(chat.Find("[data-transcript]").HasAttribute("hidden"));
        Assert.Empty(chat.FindAll(".assistant__reminder"));

        await AcceptAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Equal("Can be wrong.", chat.Find(".assistant__reminder").TextContent), Time);
        Assert.Equal(["one"], _api.Accepted);
        Assert.Empty(chat.FindAll(".assistant__notice"));
        Assert.False(chat.Find("[data-transcript]").HasAttribute("hidden"));
        await SendAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Equal(["What next?"], _api.Asked), Time);
    }

    /// <summary>The provider was changed while the page was open.</summary>
    [Fact]
    public async Task A_notice_that_is_new_since_the_page_loaded_is_shown_and_the_question_kept()
    {
        _api.Notice = Due with { Accepted = true };
        var chat = Render<AssistantEntry>();
        _api.Notice = Due with { Id = "two" };
        _api.Refusal = new SoloApiException(HttpStatusCode.PreconditionRequired, "Not accepted yet", "Accept it.");
        await AskAsync(chat, "What next?");
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__notice")), Time);
        await chat.WaitForAssertionAsync(() => Assert.Empty(chat.FindAll(".assistant__turn--mine")), Time);
        Assert.Equal("What next?", chat.Find("textarea").GetAttribute("value"));

        // And once more while this one is being read.
        _api.Notice = Due with { Id = "three", Points = ["Sent to OpenAI."] };
        await AcceptAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Contains("OpenAI", chat.Find(".assistant__notice").TextContent), Time);
        Assert.Single(chat.FindAll(".assistant__notice [role=alert]"));
        Assert.Empty(_api.Accepted);
        await AcceptAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Empty(chat.FindAll(".assistant__notice")), Time);
        Assert.Equal(["three"], _api.Accepted);
        Assert.Empty(chat.FindAll("[role=alert]"));
    }

    /// <summary>What was said before is one's own, and needs no accepting to be read.</summary>
    [Fact]
    public async Task An_earlier_chat_can_be_read_while_the_notice_is_due()
    {
        _api.Notice = Due;
        var chat = Render<AssistantEntry>();
        await OpenPastAsync(chat);
        Assert.False(chat.Find("[data-transcript]").HasAttribute("hidden"));
        Assert.Single(chat.FindAll("[data-transcript] .assistant__notice"));
        Assert.Single(chat.FindAll(".assistant__notice"));
        await AskAsync(chat, "And then?");
        Assert.Empty(_api.Asked);
    }

    /// <summary>The answer being given goes to who it was asked of, and can still be read and stopped.</summary>
    [Fact]
    public async Task A_new_notice_waits_for_the_answer_that_is_being_given()
    {
        _api.Notice = Due with { Accepted = true };
        var chat = Render<AssistantEntry>();
        await AskAsync(chat, "What next?");
        Assert.Equal("one", Assert.Single(_api.AskedUnder));
        _api.Tell("started", new { conversationId = Guid.NewGuid(), reminder = "Another model." });
        await chat.WaitForAssertionAsync(() => Assert.Equal("Another model.", chat.Find(".assistant__reminder").TextContent), Time);

        _api.Notice = Due with { Id = "two" };
        await _api.SaveSettingsAsync(chat);
        Assert.Empty(chat.FindAll(".assistant__notice"));
        Assert.Equal("Stop", Button(chat).GetAttribute("title"));
        _api.Tell("text", new { text = "The dragon." });
        _api.Tell("done", new { });
        _api.End();
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__notice")), Time);
        Assert.Equal("The dragon.", chat.Find(".assistant__said").TextContent);
    }

    [Fact]
    public async Task Accepting_one_notice_accepts_no_other()
    {
        _api.Notice = Due;
        _api.Accepting = new TaskCompletionSource();
        var chat = Render<AssistantEntry>();
        await AcceptAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Equal(["one"], _api.Accepted), Time);
        _api.Notice = Due with { Id = "two", Points = ["Sent to OpenAI."] };
        await _api.SaveSettingsAsync(chat);
        await chat.InvokeAsync(() => _api.Accepting.SetResult());
        Assert.Contains("OpenAI", chat.Find(".assistant__notice").TextContent);
        Assert.Empty(chat.FindAll(".assistant__reminder"));
    }

    [Fact]
    public async Task What_went_wrong_with_one_notice_is_not_said_of_the_next()
    {
        _api.Notice = Due;
        _api.Accepting = new TaskCompletionSource();
        var chat = Render<AssistantEntry>();
        await AcceptAsync(chat);
        await chat.InvokeAsync(() => _api.Accepting.SetException(new HttpRequestException("Offline")));
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__notice [role=alert]")), Time);
        _api.Notice = Due with { Id = "two" };
        await _api.SaveSettingsAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Empty(chat.FindAll(".assistant__notice [role=alert]")), Time);
        Assert.Single(chat.FindAll(".assistant__notice"));
    }

    /// <summary>Asked before the change and answered after it.</summary>
    [Fact]
    public async Task What_was_asked_first_and_is_answered_last_changes_nothing()
    {
        _api.Notice = Due with { Accepted = true };
        var chat = Render<AssistantEntry>();
        var late = _api.Late = new TaskCompletionSource();
        await _api.SaveSettingsAsync(chat);
        _api.Late = null;
        _api.Notice = Due with { Id = "two", Points = ["Sent to OpenAI."] };
        await _api.SaveSettingsAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Contains("OpenAI", chat.Find(".assistant__notice").TextContent), Time);

        late.SetResult();
        await chat.InvokeAsync(() => { });
        await Task.Delay(100);
        Assert.Contains("OpenAI", chat.Find(".assistant__notice").TextContent);
    }

    /// <summary>It was accepted on another device, but this page still says that somebody else answers.</summary>
    [Fact]
    public async Task A_question_under_an_old_notice_comes_back_with_the_new_one()
    {
        _api.Notice = Due with { Accepted = true };
        var chat = Render<AssistantEntry>();
        _api.Notice = Due with { Id = "two", Accepted = true, Reminder = "Another provider." };
        _api.Refusal = new SoloApiException(HttpStatusCode.PreconditionRequired, "The Assistant changed", "Ask again.");
        await AskAsync(chat, "What next?");
        await chat.WaitForAssertionAsync(() => Assert.Equal("Another provider.", chat.Find(".assistant__reminder").TextContent), Time);
        Assert.Equal("What next?", chat.Find("textarea").GetAttribute("value"));
        Assert.Equal("Ask again.", chat.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task An_answer_shows_what_was_looked_up_and_then_the_words()
    {
        var chat = Render<AssistantEntry>();
        await AskAsync(chat, "What next?");
        Assert.Equal("Stop", Button(chat).GetAttribute("title"));
        Assert.All(chat.FindAll(".assistant__side button"), b => Assert.True(b.HasAttribute("disabled")));

        _api.Tell("started", new { conversationId = Guid.NewGuid() });
        _api.Tell("tool", new { id = "1", tool = "get_project_overview", text = "Reading Red Keep", done = false });
        _api.Tell("tool", new { id = "1", tool = "get_project_overview", text = "Read Red Keep", done = true });
        _api.Tell("tool", new { id = "2", tool = "list_task_comments", text = "Read the comments", done = true });
        _api.Tell("text", new { text = "Finish the dragon." });
        _api.Tell("done", new { });
        _api.End();
        await chat.WaitForAssertionAsync(() => Assert.Equal("Send", Button(chat).GetAttribute("title")), Time);

        Assert.Equal(["Read Red Keep", "Read the comments"], chat.FindAll(".assistant__step").Select(s => s.TextContent.Trim()));
        Assert.Equal(2, chat.FindAll(".assistant__step svg").Select(s => s.InnerHtml).Distinct().Count());
        Assert.Equal("Finish the dragon.", chat.Find(".assistant__said").TextContent);
        Assert.Empty(chat.FindAll(".assistant__greeting"));
        Assert.Contains(chat.FindAll(".assistant__side button"), b => b.GetAttribute("title") == "New chat");
    }

    [Fact]
    public async Task Something_added_waits_until_it_is_taken_in_or_is_asked_next()
    {
        var chat = Render<AssistantEntry>();
        await AskAsync(chat, "What next?");
        _api.Tell("started", new { conversationId = Guid.NewGuid() });
        await WriteAsync(chat, "Only the boss");
        Assert.Equal("Add to what you asked", Button(chat).GetAttribute("title"));
        await SendAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Contains("Only the boss", Assert.Single(_api.Steered)), Time);
        Assert.Equal("Only the boss", chat.Find(".assistant__turn--waiting").TextContent);
        _api.Tell("steered", new { text = "Only the boss" });
        await chat.WaitForAssertionAsync(() => Assert.Empty(chat.FindAll(".assistant__turn--waiting")), Time);
        Assert.Equal(2, chat.FindAll(".assistant__turn--mine").Count);

        // This one comes too late for the answer, and becomes the next question by itself.
        _api.TooLate = true;
        await AskAsync(chat, "And then?");
        _api.Tell("text", new { text = "The dragon." });
        _api.Tell("done", new { });
        _api.End();
        // Not by what is drawn: the question goes out just after the last of that.
        for (var tries = 0; _api.Asked.Count < 2 && tries < 100; tries++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(["What next?", "And then?"], _api.Asked);
        Assert.Empty(chat.FindAll(".assistant__turn--waiting"));
    }

    [Fact]
    public async Task Stopping_ends_it_and_gives_back_what_it_never_heard()
    {
        var chat = Render<AssistantEntry>();
        await AskAsync(chat, "What next?");
        await AskAsync(chat, "Only the boss");
        await SendAsync(chat);
        await chat.WaitForAssertionAsync(() => Assert.Equal("Send", Button(chat).GetAttribute("title")), Time);
        Assert.Contains("Stopped.", chat.Find(".assistant__words").TextContent);
        Assert.Equal("Only the boss", chat.Find("textarea").GetAttribute("value"));
        Assert.Single(_api.Asked);
    }

    [Fact]
    public async Task A_question_that_was_refused_goes_back_in_the_box()
    {
        _api.Refusal = new SoloApiException(HttpStatusCode.TooManyRequests, "That's all for today", "You have used today's share.");
        var chat = Render<AssistantEntry>();
        await AskAsync(chat, "What next?");
        await chat.WaitForAssertionAsync(() => Assert.Equal("You have used today's share.", chat.Find("[role=alert]").TextContent), Time);
        Assert.Equal("What next?", chat.Find("textarea").GetAttribute("value"));
        Assert.Empty(chat.FindAll(".assistant__turn--mine"));
    }

    /// <summary>
    /// In a chat that has begun there is somewhere to add it to before the server says it has the question.
    /// Added then and again when it does, it would be in the answer twice.
    /// </summary>
    [Fact]
    public async Task Something_added_early_is_added_once()
    {
        var chat = Render<AssistantEntry>();
        var conversation = Guid.NewGuid();
        await AskAsync(chat, "What next?");
        _api.Tell("started", new { conversationId = conversation });
        _api.Tell("done", new { });
        _api.End();
        await chat.WaitForAssertionAsync(() => Assert.Equal("Send", Button(chat).GetAttribute("title")), Time);

        await AskAsync(chat, "And then?");
        await AskAsync(chat, "Only the boss");
        Assert.Equal("Only the boss", chat.Find(".assistant__turn--waiting").TextContent);
        _api.Tell("started", new { conversationId = conversation });
        // Told in order: once this shows, whatever was to be added has been.
        _api.Tell("text", new { text = "The dragon." });
        await chat.WaitForAssertionAsync(() => Assert.Equal("The dragon.", chat.Find(".assistant__said").TextContent), Time);
        Assert.Contains("Only the boss", Assert.Single(_api.Steered));
    }

    [Fact]
    public async Task Two_things_taken_in_at_once_leave_no_blank_answer_between_them()
    {
        var chat = Render<AssistantEntry>();
        var answer = Guid.NewGuid();
        await AskAsync(chat, "What next?");
        _api.Tell("started", new { conversationId = Guid.NewGuid(), messageId = answer });
        _api.Tell("text", new { text = "The dragon." });
        await chat.WaitForAssertionAsync(() => Assert.Equal("The dragon.", chat.Find(".assistant__said").TextContent), Time);
        await AskAsync(chat, "Only the boss");
        await AskAsync(chat, "No swords");
        Assert.All(_api.Steered, s => Assert.Contains(answer.ToString(), s));
        _api.Tell("steered", new { text = "Only the boss", messageId = Guid.NewGuid() });
        _api.Tell("steered", new { text = "No swords", messageId = Guid.NewGuid() });
        _api.Tell("text", new { text = "The boss." });
        _api.Tell("done", new { });
        _api.End();
        await chat.WaitForAssertionAsync(() => Assert.Equal("Send", Button(chat).GetAttribute("title")), Time);
        Assert.Equal(["What next?", "The dragon.", "Only the boss", "No swords", "The boss."],
            chat.FindAll(".assistant__turn").Select(t => t.TextContent.Trim()));
    }

    [Fact]
    public async Task A_question_that_is_too_long_stays_in_the_box()
    {
        var chat = Render<AssistantEntry>();
        var text = new string('a', 20_001);
        await AskAsync(chat, text);
        await chat.WaitForAssertionAsync(() => Assert.Contains("too long", chat.Find("[role=alert]").TextContent), Time);
        Assert.Equal(text, chat.Find("textarea").GetAttribute("value"));
        Assert.Empty(_api.Asked);
        await AskAsync(chat, text[1..]);
        await chat.WaitForAssertionAsync(() => Assert.Empty(chat.FindAll("[role=alert]")), Time);
        Assert.Single(_api.Asked);
    }

    /// <summary>
    /// The page is still showing what was added when its answer ends and the next begins. It was for the
    /// first, and is asked next by itself: added to the second as well, it would be answered twice.
    /// </summary>
    [Fact]
    public async Task What_was_added_is_for_the_answer_it_was_added_to()
    {
        var module = JSInterop.SetupModule(call => call.Identifier == "import");
        module.Mode = JSRuntimeMode.Loose;
        var face = module.SetupModule(call => call.Identifier == "create");
        face.Mode = JSRuntimeMode.Loose;
        var chat = Render<AssistantEntry>();
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await AskAsync(chat, "What next?");
        _api.Tell("started", new { conversationId = Guid.NewGuid(), messageId = first });
        _api.Tell("text", new { text = "The dragon." });
        await chat.WaitForAssertionAsync(() => Assert.Equal("The dragon.", chat.Find(".assistant__said").TextContent), Time);

        // Only this once: the next time it goes at once.
        var slow = true;
        var down = face.SetupVoid(call => slow && call.Identifier == "bottom");
        await AskAsync(chat, "Only the boss");
        slow = false;
        Assert.Empty(_api.Steered);
        _api.Tell("done", new { });
        _api.End();
        _api.Tell("started", new { conversationId = Guid.NewGuid(), messageId = second });
        _api.Tell("text", new { text = "The boss." });
        await chat.WaitForAssertionAsync(() => Assert.Contains("The boss.", chat.Markup), Time);
        down.SetVoidResult();
        await chat.WaitForAssertionAsync(() => Assert.Contains(first.ToString(), Assert.Single(_api.Steered)), Time);
    }

    /// <summary>Selected, and then left for the chat that was there: it isn't what is being looked at any more.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_chat_that_opens_late_leaves_the_one_being_answered_alone(bool opened)
    {
        var chat = Render<AssistantEntry>();
        _api.Opening = new TaskCompletionSource();
        await chat.InvokeAsync(() => { _ = chat.Find("button[title=History]").ClickAsync(new()); });
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__past")), Time);
        await chat.InvokeAsync(() => { _ = chat.Find(".assistant__past > button").ClickAsync(new()); });
        await chat.InvokeAsync(() => { _ = chat.Find("[data-back]").ClickAsync(new()); });
        await AskAsync(chat, "What next?");
        var conversation = Guid.NewGuid();
        _api.Tell("started", new { conversationId = conversation });
        await chat.InvokeAsync(() => opened ? _api.Opening.TrySetResult() : _api.Opening.TrySetException(new HttpRequestException()));
        _api.Tell("text", new { text = "The dragon." });
        _api.Tell("done", new { });
        _api.End();
        await chat.WaitForAssertionAsync(() => Assert.Equal("Send", Button(chat).GetAttribute("title")), Time);
        Assert.Equal(["What next?", "The dragon."], chat.FindAll(".assistant__turn").Select(t => t.TextContent.Trim()));
        Assert.DoesNotContain("couldn't be opened", chat.Markup);
        await AskAsync(chat, "And then?");
        await chat.WaitForAssertionAsync(() => Assert.Equal(conversation.ToString(), _api.AskedIn[^1]), Time);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_question_asked_while_the_chat_before_it_is_deleted_begins_another(bool deleted)
    {
        var dialogs = Render<MudDialogProvider>();
        var chat = Render<AssistantEntry>();
        await OpenPastAsync(chat);
        var deleting = await DeleteAsync(dialogs, chat);

        await chat.InvokeAsync(() => { _ = chat.Find("[data-back]").ClickAsync(new()); });
        await AskAsync(chat, "What next?");
        await chat.InvokeAsync(() => deleted ? deleting.TrySetResult() : deleting.TrySetException(new HttpRequestException()));
        _api.Tell("started", new { conversationId = Guid.NewGuid() });
        _api.Tell("text", new { text = "The dragon." });
        _api.Tell("done", new { });
        _api.End();
        await chat.WaitForAssertionAsync(() => Assert.Equal("Send", Button(chat).GetAttribute("title")), Time);
        Assert.Null(Assert.Single(_api.AskedIn));
        Assert.Equal("The dragon.", chat.Find(".assistant__said").TextContent);
        Assert.Single(chat.FindAll(".assistant__turn--mine"));
    }

    [Fact]
    public async Task A_chat_deleted_while_it_is_being_opened_does_not_open()
    {
        var dialogs = Render<MudDialogProvider>();
        var chat = Render<AssistantEntry>();
        _api.Opening = new TaskCompletionSource();
        await chat.InvokeAsync(() => { _ = chat.Find("button[title=History]").ClickAsync(new()); });
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__past")), Time);
        await chat.InvokeAsync(() => { _ = chat.Find(".assistant__past > button").ClickAsync(new()); });
        var deleting = await DeleteAsync(dialogs, chat);
        await chat.InvokeAsync(() => deleting.TrySetResult());
        await chat.WaitForAssertionAsync(() => Assert.Empty(chat.FindAll(".assistant__past")), Time);
        await chat.InvokeAsync(() => _api.Opening.TrySetResult());
        Assert.Empty(chat.FindAll(".assistant__turn"));
        await AskAsync(chat, "What next?");
        Assert.Null(Assert.Single(_api.AskedIn));
    }

    [Fact]
    public async Task A_chat_that_could_not_be_deleted_is_still_there()
    {
        var dialogs = Render<MudDialogProvider>();
        var chat = Render<AssistantEntry>();
        await OpenPastAsync(chat);
        var deleting = await DeleteAsync(dialogs, chat);
        await chat.InvokeAsync(() => deleting.TrySetException(new HttpRequestException()));
        await chat.WaitForAssertionAsync(() => Assert.Equal("Rest.", chat.Find(".assistant__said").TextContent), Time);
        Assert.Contains("couldn't be deleted", chat.Find(".assistant__empty").TextContent);
    }

    [Theory]
    [InlineData("See ||RED-SP-1|| now", 7, "See ||RED-SP-1||")]
    [InlineData("See [the board](/b) now", 8, "See [the board](/b)")]
    [InlineData("It is **very important** now", 14, "It is **very i**")]
    [InlineData("Set `a_b` now", 7, "Set `a`")]
    [InlineData("Plain words", 5, "Plain")]
    public void Words_said_halfway_never_show_their_markup(string text, int by, string said)
    {
        var bit = new AssistantBit { Text = text };
        bit.Advance(by);
        Assert.Equal(said, bit.Said);
        bit.Advance(100);
        Assert.Equal(text, bit.Said);
    }

    [Fact]
    public void There_are_greetings_and_never_the_same_twice_running() =>
        Assert.All(AssistantGreetings.All, g => Assert.NotEqual(g, AssistantGreetings.Any(g)));

    // -----------------------------------------------------------------------

    private static readonly TimeSpan Time = TimeSpan.FromSeconds(8);

    private static IElement Button(IRenderedComponent<AssistantEntry> chat) => chat.Find(".assistant__send button");

    private static readonly AssistantNoticeDto Due = new("one", "Before you ask", ["An AI.", "Sent to Anthropic."], "Can be wrong.", false);

    private static Task AcceptAsync(IRenderedComponent<AssistantEntry> chat) =>
        chat.InvokeAsync(() => { _ = chat.Find(".assistant__notice button").ClickAsync(new()); });

    private static Task WriteAsync(IRenderedComponent<AssistantEntry> chat, string text) => chat.InvokeAsync(() => chat.Find("textarea").Input(text));

    /// <summary>
    /// Found and pressed in one step on the renderer's own thread, as the chat may be drawn again between the
    /// two. Not waited for: it goes on for as long as the answer does.
    /// </summary>
    private static Task SendAsync(IRenderedComponent<AssistantEntry> chat) => chat.InvokeAsync(() => { _ = chat.Find("form").SubmitAsync(); });

    private static async Task AskAsync(IRenderedComponent<AssistantEntry> chat, string text)
    {
        await WriteAsync(chat, text);
        await SendAsync(chat);
    }

    /// <summary>Opens the chat from before out of the history, and goes back to the history.</summary>
    private async Task OpenPastAsync(IRenderedComponent<AssistantEntry> chat)
    {
        await chat.InvokeAsync(() => { _ = chat.Find("button[title=History]").ClickAsync(new()); });
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__past")), Time);
        await chat.InvokeAsync(() => { _ = chat.Find(".assistant__past > button").ClickAsync(new()); });
        await chat.WaitForAssertionAsync(() => Assert.Equal("Rest.", chat.Find(".assistant__said").TextContent), Time);
        await chat.InvokeAsync(() => { _ = chat.Find("button[title=History]").ClickAsync(new()); });
        await chat.WaitForAssertionAsync(() => Assert.Single(chat.FindAll(".assistant__past")), Time);
    }

    /// <summary>Has it deleted, as far as the server being asked to. What is given back is the server's answer.</summary>
    private async Task<TaskCompletionSource> DeleteAsync(IRenderedComponent<MudDialogProvider> dialogs, IRenderedComponent<AssistantEntry> chat)
    {
        _api.Deleting = new TaskCompletionSource();
        await chat.InvokeAsync(() => { _ = chat.Find("[aria-label='Delete Before']").ClickAsync(new()); });
        await dialogs.WaitForAssertionAsync(() => Assert.Equal(2, dialogs.FindAll(".mud-dialog-actions button").Count), Time);
        await dialogs.InvokeAsync(() => { _ = dialogs.FindAll(".mud-dialog-actions button")[1].ClickAsync(new()); });
        await chat.WaitForAssertionAsync(() => Assert.True(_api.DeleteAsked), Time);
        return _api.Deleting;
    }

    private sealed class PlainRenderer : ISoloMarkdownRenderer
    {
        public RenderFragment Render(string? markdown, SoloMarkdownOptions? options = null)
        {
            Assert.False(options?.Images);
            return builder => builder.AddContent(0, markdown);
        }
    }

    private sealed class FakeApi : ISoloClientApi
    {
        private Channel<SoloServerEvent> _events = Channel.CreateUnbounded<SoloServerEvent>();

        public bool Available { get; set; } = true;
        public AssistantNoticeDto? Notice { get; set; }
        public List<string> Accepted { get; } = [];
        public TaskCompletionSource? Accepting { get; set; }
        /// <summary>What the next status waits for. It is that of when it was asked.</summary>
        public TaskCompletionSource? Late { get; set; }
        public List<string?> AskedUnder { get; } = [];
        public bool TooLate { get; set; }
        public SoloApiException? Refusal { get; set; }
        public TaskCompletionSource? Deleting { get; set; }
        public bool DeleteAsked { get; private set; }
        public TaskCompletionSource? Opening { get; set; }
        public List<string> Asked { get; } = [];
        public List<string?> AskedIn { get; } = [];
        public List<string> Steered { get; } = [];

        public void Tell(string type, object data) =>
            _events.Writer.TryWrite(new SoloServerEvent(type, JsonSerializer.Serialize(data, JsonSerializerOptions.Web)));

        public void End()
        {
            var ended = _events;
            _events = Channel.CreateUnbounded<SoloServerEvent>();
            ended.Writer.Complete();
        }

        public async IAsyncEnumerable<SoloServerEvent> StreamAsync(
            HttpMethod method, string path, object? body = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var question = JsonSerializer.SerializeToElement(body);
            Asked.Add(question.GetProperty("text").GetString()!);
            AskedIn.Add(question.GetProperty("conversationId").GetString());
            AskedUnder.Add(question.GetProperty("notice").GetString());
            if (Refusal is not null)
            {
                throw Refusal;
            }

            await foreach (var next in _events.Reader.ReadAllAsync(ct))
            {
                yield return next;
            }
        }

        public Uri Resolve(string relativePath) => new("https://solo.test/" + relativePath);
        public Uri ResolveExternal(string relativePath) => Resolve(relativePath);

        private static readonly AssistantConversationDto Before = new(Guid.NewGuid(), "Before", DateTimeOffset.UtcNow);

        public async Task<T> GetAsync<T>(string path, CancellationToken ct = default)
        {
            if (Opening is not null && path.EndsWith($"/{Before.Id}"))
            {
                await Opening.Task;
            }

            var answer = (T)Answer(path);
            if (answer is AssistantStatusDto && Late is not null)
            {
                await Late.Task;
            }

            return answer;
        }

        private object Answer(string path) =>
            path.EndsWith("/conversations") ? new List<AssistantConversationDto> { Before }
            : path.EndsWith($"/{Before.Id}") ? new AssistantConversationDetailDto(Before.Id, Before.Title,
            [
                new(Guid.NewGuid(), true, [new("What next?")], AssistantMessageState.Complete, null, DateTimeOffset.UtcNow),
                new(Guid.NewGuid(), false, [new("Rest.")], AssistantMessageState.Complete, null, DateTimeOffset.UtcNow),
            ])
            : new AssistantStatusDto(Available, 1000, DateTimeOffset.UtcNow, Notice);

        public Task SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
        {
            if (method == HttpMethod.Delete)
            {
                DeleteAsked = true;
                return Deleting?.Task ?? Task.CompletedTask;
            }

            if (path.EndsWith("/consent"))
            {
                var notice = JsonSerializer.SerializeToElement(body).GetProperty("notice").GetString()!;
                if (notice != Notice?.Id)
                {
                    return Task.FromException(new SoloApiException(HttpStatusCode.Conflict, "The notice changed", "Read it again."));
                }

                Accepted.Add(notice);
                return Accepting?.Task ?? Task.CompletedTask;
            }

            Steered.Add(JsonSerializer.Serialize(body));
            return TooLate ? Task.FromException(new SoloApiException(HttpStatusCode.Conflict, "No answer is being made", null)) : Task.CompletedTask;
        }

        /// <summary>As an admin does on another page of the same tab, which is heard of at once.</summary>
        public Task SaveSettingsAsync(IRenderedComponent<AssistantEntry> chat) => chat.InvokeAsync(() =>
            new AssistantApi(this).SaveSettingsAsync(new(AssistantProvider.OpenAI, null, null, "gpt-5.2", null, 1000, [], 1)));

        public Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default) =>
            path.EndsWith("/settings") ? Task.FromResult(default(T)!) : throw new NotSupportedException();
        public Task<SoloBinary> GetBytesAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<T> SendBytesAsync<T>(HttpMethod method, string path, byte[] content, string contentType, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
