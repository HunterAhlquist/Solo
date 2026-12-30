using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Solo.AI.Assistant;
using Solo.AI.Data;
using Solo.Extensibility;

namespace Solo.AI.Controllers;

/// <summary>
/// The Assistant's conversations, at <c>/api/ext/mcp/assistant</c>: the caller's own, and nobody else's.
/// </summary>
/// <remarks>
/// For a person at the app only. An MCP token is refused, because the model on the other side of one has
/// been paid for by whoever runs it, and could otherwise spend this instance's key.
/// </remarks>
[ApiController]
[Route("assistant")]
[Authorize]
public sealed class AssistantController(McpDbContext db, AssistantKey keys, ISoloQuery query, AssistantRuns runs, ILogger<AssistantController> logger) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Whether to show the Assistant. Asked by every page that loads, so it answers for everyone signed in.</summary>
    [HttpGet]
    public async Task<ActionResult<AssistantStatusDto>> Status(CancellationToken ct)
    {
        var settings = await SettingsAsync(ct);
        if (!IsPerson() || !keys.Configured(settings) || await CallerAsync(ct) is not { } caller)
        {
            return new AssistantStatusDto(false, 0, Tomorrow);
        }

        var notice = AssistantNotice.For(settings!, caller.UserId);
        return new AssistantStatusDto(true, await RemainingAsync(settings!, caller.UserId, ct), Tomorrow,
            new(notice.Id, notice.Title, notice.Points, notice.Reminder, await AcceptedAsync(notice, caller.UserId, ct)));
    }

    /// <summary>
    /// Accepts the notice, which nothing is asked without. It says which one was read: the provider may have
    /// been changed while it was on the screen, and then it is another that has to be. 409 tells of that.
    /// </summary>
    [HttpPost("consent")]
    public async Task<IActionResult> Accept(AcceptAssistantNoticeRequest request, CancellationToken ct)
    {
        if (await PersonAsync(ct) is not { } caller || await SettingsAsync(ct) is not { } settings)
        {
            return NotFound();
        }

        if (AssistantNotice.For(settings, caller.UserId).Id != request.Notice)
        {
            return Problem(statusCode: 409, title: "The notice changed", detail: "This has changed since you opened it. Read it again.");
        }

        // Accepted on two devices at once, it is accepted.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext_mcp."AssistantConsents" ("UserId", "Notice", "Provider", "AcceptedAt")
            VALUES ({caller.UserId}, {request.Notice}, {settings.Provider.ToString()}, {DateTimeOffset.UtcNow})
            ON CONFLICT ("UserId", "Notice") DO NOTHING
            """, ct);
        return NoContent();
    }

    [HttpGet("conversations")]
    public async Task<ActionResult<IReadOnlyList<AssistantConversationDto>>> List(CancellationToken ct)
    {
        if (await PersonAsync(ct) is not { } caller)
        {
            return NotFound();
        }

        return await db.AssistantConversations.AsNoTracking()
            .Where(c => c.UserId == caller.UserId)
            .OrderByDescending(c => c.LastMessageAt).Take(200)
            .Select(c => new AssistantConversationDto(c.Id, c.Title, c.LastMessageAt))
            .ToListAsync(ct);
    }

    [HttpGet("conversations/{id:guid}")]
    public async Task<ActionResult<AssistantConversationDetailDto>> Get(Guid id, CancellationToken ct)
    {
        if (await PersonAsync(ct) is not { } caller ||
            await db.AssistantConversations.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id && c.UserId == caller.UserId, ct) is not { } found)
        {
            return NotFound();
        }

        // Without what the model was sent, which nobody is shown, and which has every picture it looked at.
        var messages = await db.AssistantMessages.AsNoTracking().Where(m => m.ConversationId == id).OrderBy(m => m.Order)
            .Select(m => new AssistantMessage { Id = m.Id, FromUser = m.FromUser, Parts = m.Parts, State = m.State, Note = m.Note, CreatedAt = m.CreatedAt })
            .ToListAsync(ct);
        return new AssistantConversationDetailDto(found.Id, found.Title, messages
            .Select(m => new AssistantMessageDto(m.Id, m.FromUser, AssistantTurn.ReadParts(m), m.State, m.Note, m.CreatedAt)).ToList());
    }

    [HttpDelete("conversations/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (await PersonAsync(ct) is not { } caller)
        {
            return NotFound();
        }

        // It may be being answered on another device, which would go on to keep the answer in a chat that is gone.
        await runs.EndAsync(caller.UserId, id, ct);
        return await db.AssistantConversations.Where(c => c.Id == id && c.UserId == caller.UserId).ExecuteDeleteAsync(ct) > 0
            ? NoContent()
            : NotFound();
    }

    /// <summary>
    /// Asks, and answers with server-sent events as the answer is made: started, thinking, tool, text, steered,
    /// and last either done or error. Closing the connection stops it.
    /// </summary>
    [HttpPost("ask")]
    public async Task<IActionResult> Ask(AskAssistantRequest request, [FromServices] AssistantTurn turn, CancellationToken ct)
    {
        if (await PersonAsync(ct) is not { } caller)
        {
            return NotFound();
        }

        var question = request.Text.Trim();
        if (question.Length == 0)
        {
            return Problem(statusCode: 400, title: "Nothing was asked");
        }

        // Before anything is read: the answer before this one may still be being kept.
        var fresh = new AssistantConversation { UserId = caller.UserId, Title = Title(question) };
        using var running = await runs.StartAsync(caller.UserId, request.ConversationId ?? fresh.Id, ct);
        if (running is null)
        {
            return Problem(statusCode: 409, title: "Still answering", detail: "The Assistant is still answering you somewhere else. Wait for it, or stop it there.");
        }

        // The same settings as it is then asked with, so that nothing goes to anyone who wasn't named.
        var settings = (await SettingsAsync(ct))!;
        var notice = AssistantNotice.For(settings, caller.UserId);
        if (!await AcceptedAsync(notice, caller.UserId, ct))
        {
            // Shown by an app from before there was a notice, which can't ask for it.
            return Problem(statusCode: 428, title: "Not accepted yet",
                detail: "Before you ask, you have to accept who your questions are sent to. If Solo doesn't show you that, reload the page or update the app.");
        }

        if (request.Notice is not null && request.Notice != notice.Id)
        {
            // They have accepted this one too, but somewhere else or before, and the app says another gets it.
            return Problem(statusCode: 428, title: "The Assistant changed",
                detail: "Your questions go somewhere else now than when you opened this. Read the line below the chat, then ask again.");
        }

        if (await RemainingAsync(settings, caller.UserId, ct) <= 0)
        {
            return Problem(statusCode: 429, title: "That's all for today", detail: "You have used today's share of the Assistant. It starts over at midnight, UTC.");
        }

        var conversation = request.ConversationId is { } id
            ? await db.AssistantConversations.Include(c => c.Messages).FirstOrDefaultAsync(c => c.Id == id && c.UserId == caller.UserId, ct)
            : fresh;
        if (conversation is null)
        {
            return NotFound();
        }

        if (request.ConversationId is null)
        {
            db.AssistantConversations.Add(conversation);
        }

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        // Nginx holds an answer back until it has all of it, unless it is told not to.
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        // The writer never waits for the browser: what is on the other side of it has a clock running.
        var events = Channel.CreateUnbounded<AssistantEvent>();
        var earlier = conversation.Messages.OrderBy(m => m.Order).ToList();
        var answering = AnswerAsync();
        try
        {
            await SendAsync(events.Reader, ct);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException && ct.IsCancellationRequested)
        {
            // Gone. The turn sees the same, and saves what there was.
        }

        await answering;
        return new EmptyResult();

        async Task AnswerAsync()
        {
            try
            {
                await turn.RunAsync(settings, conversation, question, request.Page, earlier, caller, running, events.Writer, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (DbUpdateException e)
            {
                // Most likely deleted in the moment between. The page has begun to be told an answer, so this is told there too.
                logger.LogWarning(e, "An answer of the Assistant couldn't be kept.");
                events.Writer.TryWrite(new("error", new { code = "lost", message = "This chat couldn't be kept. It may have been deleted somewhere else." }));
            }
            finally
            {
                events.Writer.Complete();
            }
        }
    }

    /// <summary>
    /// Says something more while an answer is being made. It is taken in at the next step, and the open
    /// stream says when. 409 when the answer is already over: ask it as a question then.
    /// </summary>
    [HttpPost("steer")]
    public async Task<IActionResult> Steer(SteerAssistantRequest request, CancellationToken ct)
    {
        if (await PersonAsync(ct) is not { } caller)
        {
            return NotFound();
        }

        return request.Text.Trim() is { Length: > 0 } text && runs.Steer(caller.UserId, request.ConversationId, request.MessageId, text)
            ? Accepted()
            : Problem(statusCode: 409, title: "No answer is being made");
    }

    private async Task SendAsync(ChannelReader<AssistantEvent> events, CancellationToken ct)
    {
        var waiting = events.WaitToReadAsync(ct).AsTask();
        while (true)
        {
            // Something has to go by now and then, or a proxy takes a model that is thinking for one that is gone.
            if (await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(15), ct)) != waiting)
            {
                await WriteAsync(new AssistantEvent("ping"), ct);
                await Response.Body.FlushAsync(ct);
                continue;
            }

            if (!await waiting)
            {
                return;
            }

            while (events.TryRead(out var next))
            {
                await WriteAsync(next, ct);
            }

            await Response.Body.FlushAsync(ct);
            waiting = events.WaitToReadAsync(ct).AsTask();
        }
    }

    private Task WriteAsync(AssistantEvent next, CancellationToken ct) =>
        Response.WriteAsync($"event: {next.Type}\ndata: {JsonSerializer.Serialize(next.Data ?? new { }, Json)}\n\n", ct);

    // -----------------------------------------------------------------------

    /// <summary>The person asking, when there is an Assistant and they may use it. Otherwise it isn't here.</summary>
    private async Task<ExtensionCaller?> PersonAsync(CancellationToken ct) =>
        IsPerson() && keys.Configured(await SettingsAsync(ct)) ? await CallerAsync(ct) : null;

    /// <summary>
    /// Signed in themselves. Neither a token nor a background credential has either type, and nor has the
    /// stand-in for a session that the native app gives the pages it shows: the chat isn't on those, and
    /// something else that is there mustn't accept or ask in their name.
    /// </summary>
    private bool IsPerson() => User.Identity?.AuthenticationType is "SoloOidc" or "SoloSession";

    private async Task<ExtensionCaller?> CallerAsync(CancellationToken ct) =>
        await query.CallerAsync(ct) is { } caller && caller.UserId != Guid.Empty ? caller : null;

    private Task<AssistantSettings?> SettingsAsync(CancellationToken ct) =>
        db.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(ct);

    private Task<bool> AcceptedAsync(AssistantNotice notice, Guid user, CancellationToken ct) =>
        db.AssistantConsents.AsNoTracking().AnyAsync(c => c.UserId == user && c.Notice == notice.Id, ct);

    private static DateTimeOffset Tomorrow => new(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);

    private Task<long> RemainingAsync(AssistantSettings settings, Guid user, CancellationToken ct) =>
        AssistantTurn.RemainingAsync(db, settings, user, ct);

    /// <summary>The first line of what was asked, which is how someone will look for it later.</summary>
    private static string Title(string question)
    {
        var line = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= 80)
        {
            return line;
        }

        var end = line.LastIndexOf(' ', 79);
        if (end <= 40)
        {
            end = char.IsHighSurrogate(line[78]) ? 78 : 79;
        }

        return line[..end] + "…";
    }
}
