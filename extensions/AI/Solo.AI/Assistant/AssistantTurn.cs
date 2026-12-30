using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Solo.AI.Data;
using Solo.AI.Protocol;
using Solo.Extensibility;

namespace Solo.AI.Assistant;

/// <summary>
/// Answers one question: asks the model, runs what it wants to look up, asks again, and keeps what came
/// of it.
/// </summary>
/// <remarks>
/// <para>The loop is here and not the library's, because most of it is about what is around a call: what
/// the page is told, what counts against the limits, and what is saved when it ends early.</para>
///
/// <para>It runs only while the request that asked is open. The tools act with that request's credential,
/// and nobody should pay for an answer that no one will read.</para>
/// </remarks>
public sealed class AssistantTurn(
    McpDbContext db,
    ModelClients models,
    AssistantTools tools,
    ModelSight sight,
    DesignDocsRoutes designDocs,
    AssistantContext context,
    ILogger<AssistantTurn> logger)
{
    private const int MaxCalls = 12;
    private const int MaxTools = 40;
    private const int MaxToolsAtOnce = 4;
    private const int MaxResult = 60_000;

    /// <summary>Characters to a token, for where nobody counts: fewer than English has, so that it errs toward too many.</summary>
    private const double PerToken = 3.5;

    private const string Deleted = "This chat was deleted somewhere else.";

    private static readonly JsonSerializerOptions PartsJson = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string Prompt = ReadPrompt();

    public async Task RunAsync(
        AssistantSettings settings, AssistantConversation conversation, string question, string? page,
        IReadOnlyList<AssistantMessage> earlier, ExtensionCaller caller, AssistantRun running,
        ChannelWriter<AssistantEvent> events, CancellationToken gone)
    {
        var started = DateTimeOffset.UtcNow;
        using var time = CancellationTokenSource.CreateLinkedTokenSource(gone, running.Deleting.Token);
        time.CancelAfter(TimeSpan.FromMinutes(ModelClients.IsOwnServer(settings) ? 15 : 5));

        var scope = await context.ScopeAsync(settings, gone);
        var links = new SerialLinks(scope.Projects.Select(p => p.Alias));
        var instructions = designDocs.Available ? Prompt + McpToolCatalog.DesignDocsInstructions : Prompt;
        bool sees;
        try
        {
            // Asked of a model once, and only where there is something to see.
            sees = designDocs.Pictures && await sight.SeesAsync(settings, time.Token);
        }
        catch (OperationCanceledException) when (running.Deleting.IsCancellationRequested && !gone.IsCancellationRequested)
        {
            await events.WriteAsync(new("error", new { code = "deleted", message = Deleted }), gone);
            return;
        }

        var declared = tools.Declarations(sees);

        var readable = Readable(earlier, scope);
        var history = History(settings, conversation, readable, earlier, instructions, declared);
        readable.ForEach(m => { links.Learn(m.Content); links.Learn(m.Text); scope.Reads(m.ProjectIds!); });

        var asked = new ChatMessage(ChatRole.User, await context.QuestionAsync(question, page, readable.Count < earlier.Count, caller, scope, links, gone));
        var next = earlier.Count == 0 ? 0 : earlier.Max(m => m.Order) + 1;
        var mine = new AssistantMessage
        {
            ConversationId = conversation.Id, Order = next, FromUser = true, Text = question,
            Parts = Write([new AssistantPart(question)]), Content = Write([asked]), ProjectIds = scope.Read,
        };
        var run = new Run(Answer(conversation, settings, next + 1), events, links);
        running.Id = run.Answer.Id;
        conversation.LastMessageAt = started;
        db.AssistantMessages.Add(mine);
        await db.SaveChangesAsync(gone);
        Say(history, asked);
        var start = conversation.SequenceStart;
        var pictures = sees ? new AssistantPictures(history, ModelClients.ContextOf(settings)) : null;
        await events.WriteAsync(new("started", new { conversationId = conversation.Id, title = conversation.Title, messageId = run.Answer.Id, reminder = AssistantNotice.For(settings, caller.UserId).Reminder }), gone);

        try
        {
            using var client = models.Create(settings);
            await LoopAsync(client, settings, ModelClients.Options(settings, instructions, declared, AssistantNotice.PersonOf(settings, caller.UserId)), history, scope, pictures, run, Unsettled, Plainly,
                () => SteerAsync(running, run, scope, settings, conversation, time.Token), running, caller.UserId, time.Token);
            run.Answer.State = AssistantMessageState.Complete;
        }
        catch (OperationCanceledException) when (gone.IsCancellationRequested)
        {
            run.Answer.State = AssistantMessageState.Stopped;
        }
        catch (OperationCanceledException) when (running.Deleting.IsCancellationRequested)
        {
            run.Fail("deleted", Deleted);
        }
        catch (OperationCanceledException) when (time.IsCancellationRequested)
        {
            run.Fail("time", "This took too long, so it was stopped. A smaller question may work.");
        }
        catch (AssistantProblem problem)
        {
            run.Fail(problem.Code, problem.Message);
        }
        catch (Exception error) when (error is not DbUpdateException)
        {
            var problem = ModelErrors.Explain(error, settings);
            run.Fail(problem.Code, problem.Message);
            // What kind of failure, and never the question, the answer or what a provider quoted of them.
            logger.LogWarning("The Assistant's provider failed: {Kind}, status {Status}.", error.GetType().Name, (int?)ModelErrors.Status(error));
        }

        // Pictures were left out, and no model answered without them either, whatever it ended for. So it
        // may not have been for them, and they stay for the next question.
        run.PutBack?.Invoke();
        if (!run.Answered)
        {
            conversation.SequenceStart = start;
        }

        Keep(run, scope, conversation);
        var answer = run.Answer;
        // However it ended, and most of all when nobody is listening any more.
        await db.SaveChangesAsync(CancellationToken.None);

        logger.LogInformation(
            "The Assistant answered with {Model} in {Seconds:0.0}s: {State}, {Calls} calls, {Tools} tools, {Input} tokens in ({Cached} cached), {Output} out.",
            settings.Model, (answer.CreatedAt - started).TotalSeconds, answer.State, run.Calls, run.ToolCount, run.Input, run.Cached, run.Output);

        if (gone.IsCancellationRequested)
        {
            return;
        }

        await events.WriteAsync(run.Problem is { } failed
            ? new("error", new { code = failed.Code, message = failed.Message, messageId = answer.Id })
            : new("done", new { messageId = answer.Id, note = answer.Note }), CancellationToken.None);

        // Whether there are pictures since a model last answered to the end, so that nobody can say it takes them.
        bool Unsettled()
        {
            foreach (var message in readable.Where(m => !m.FromUser && m.Order >= start && m.Content is not null).OrderByDescending(m => m.Order))
            {
                var kept = JsonSerializer.Deserialize<List<ChatMessage>>(message.Content!, AIJsonUtilities.DefaultOptions) ?? [];
                kept.ForEach(m => Restored(m));
                // One that something was said in the middle of ends on what was looked up, and counts as complete.
                var ended = message.State == AssistantMessageState.Complete && kept is [.., var last] && last.Role == ChatRole.Assistant;
                if (ended || AssistantPictures.Any(kept))
                {
                    return !ended;
                }
            }

            return false;
        }

        // Begins the conversation again from its text alone, as when the model is changed.
        void Plainly()
        {
            conversation.SequenceStart = next;
            history.Clear();
            history.AddRange(History(settings, conversation, readable, earlier, instructions, declared));
            Say(history, asked);
        }
    }

    private static AssistantMessage Answer(AssistantConversation conversation, AssistantSettings settings, int order) => new()
    {
        ConversationId = conversation.Id, Order = order, Model = settings.Model,
        // Until it is known to have ended well.
        State = AssistantMessageState.Failed,
    };

    private void Keep(Run run, AssistantScope scope, AssistantConversation conversation)
    {
        run.End();
        run.Answer.Text = run.Text;
        run.Answer.Parts = Write(run.Parts);
        run.Answer.Content = run.Added.Count > 0 ? Write(run.Added) : null;
        run.Answer.ProjectIds = scope.Read;
        run.Answer.CreatedAt = conversation.LastMessageAt = DateTimeOffset.UtcNow;
        db.AssistantMessages.Add(run.Answer);
    }

    /// <summary>
    /// Takes in what was said while the answer was being made, between one step of it and the next. The
    /// answer so far is kept as one, and what comes after is another. All of it at once: with an answer
    /// begun after each, the ones between would be blank.
    /// </summary>
    private async Task<IReadOnlyList<string>> SteerAsync(
        AssistantRun running, Run run, AssistantScope scope, AssistantSettings settings, AssistantConversation conversation, CancellationToken ct)
    {
        var said = running.Said();
        if (said.Count == 0)
        {
            return [];
        }

        run.Answer.State = AssistantMessageState.Complete;
        Keep(run, scope, conversation);
        var order = run.Answer.Order;
        db.AssistantMessages.AddRange(said.Select(text => new AssistantMessage
        {
            ConversationId = conversation.Id, Order = ++order, FromUser = true, Text = text,
            Parts = Write([new AssistantPart(text)]), Content = Write([new ChatMessage(ChatRole.User, text)]), ProjectIds = scope.Read,
        }));
        await db.SaveChangesAsync(ct);
        run.Begin(Answer(conversation, settings, order + 1));
        foreach (var text in said)
        {
            await run.Events.WriteAsync(new("steered", new { text, messageId = run.Answer.Id }), ct);
        }

        return said;
    }

    /// <summary>
    /// Whether everything in front of the model may still be. An answer can take minutes, and a project be
    /// excluded or closed to the asker in any of them. Asked before every call, the first as well: what was
    /// said earlier and the page that is open go out with that one, and are read a moment before it.
    /// </summary>
    private async Task<bool> StillAllowedAsync(AssistantScope scope, CancellationToken ct) =>
        await db.AssistantSettings.AsNoTracking().FirstOrDefaultAsync(ct) is { } now &&
        await context.ScopeAsync(now, ct) is var allowed && scope.Read.All(allowed.Allows);

    private async Task LoopAsync(
        IChatClient client, AssistantSettings settings, ChatOptions options, List<ChatMessage> sent, AssistantScope scope, AssistantPictures? pictures, Run run,
        Func<bool> unsettled, Action plainly, Func<Task<IReadOnlyList<string>>> steer, AssistantRun running, Guid user, CancellationToken ct)
    {
        var steps = 0;
        // What a model has answered to. Pictures after it have never been accepted by anyone.
        var accepted = sent.Count;
        var room = ModelClients.ContextOf(settings);
        var limit = Math.Min(MaxResult, (int)(room / 4 * PerToken));
        while (true)
        {
            var size = Size(options, sent);
            if (size / PerToken > room * 0.95 - (options.MaxOutputTokens ?? 0))
            {
                throw new AssistantProblem("full", run.Calls == 0
                    ? "This conversation has grown as long as the model can hold. Start a new chat to go on."
                    : "There was more to read here than the model can hold. Ask about one board or one task.");
            }

            // Before every call and not only the first: one question can make many, and every thing added to
            // it many more. What goes over is at most the one call that was under way.
            if (run.Calls > 0 && await RemainingAsync(db, settings, user, ct) <= 0)
            {
                throw new AssistantProblem("limit", "That was the last of today's share of the Assistant. It starts over at midnight, UTC.");
            }

            if (!await StillAllowedAsync(scope, ct))
            {
                throw new AssistantProblem("closed", "One of the projects this was about was closed to the Assistant, or to you, while it was answering. Ask again to go on without it.");
            }

            run.Calls++;
            steps++;
            await run.Events.WriteAsync(new("thinking"), ct);
            ChatResponse reply;
            var said = run.Said;
            try
            {
                reply = await CallAsync(client, options, sent, run, size, user, ct);
            }
            catch (Exception error) when (error is not OperationCanceledException && run.Said == said && WithoutPictures(error))
            {
                // Kept as it was, a picture that is refused would be refused with every question after it.
                run.Calls--;
                steps--;
                continue;
            }

            run.PutBack = null;
            sent.AddRange(reply.Messages);
            accepted = sent.Count;
            run.Answered = true;
            run.Added.AddRange(reply.Messages);

            var calls = reply.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            // A reply that ran out of room may end in the middle of a call. None of it is run.
            if (reply.FinishReason == ChatFinishReason.Length || calls.Count == 0)
            {
                run.Answer.Note = reply.FinishReason == ChatFinishReason.Length ? "The answer was cut off, because it reached the longest the model may write."
                    : reply.FinishReason == ChatFinishReason.ContentFilter ? "The model's provider wouldn't answer this."
                    : null;
                var words = string.Concat(reply.Messages.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Text));
                if (calls.Count > 0 || string.IsNullOrWhiteSpace(words))
                {
                    // A call that is never answered can't be sent back, nor a thought that never came to
                    // anything. The words can, and something has to be: what was looked up before them can't be
                    // followed by a question.
                    run.Added.RemoveRange(run.Added.Count - reply.Messages.Count, reply.Messages.Count);
                    sent.RemoveRange(sent.Count - reply.Messages.Count, reply.Messages.Count);
                    sent.Add(new ChatMessage(ChatRole.Assistant, string.IsNullOrWhiteSpace(words) ? "(I was cut off here.)" : words));
                    run.Added.Add(sent[^1]);
                }

                if (run.Text.Length == 0 && run.Answer.Note is null)
                {
                    throw new AssistantProblem("empty", "The model ended without an answer. Try asking again.");
                }

                if (running.Finish())
                {
                    return;
                }

                // Something was said while it wrote. That is asked now, as if it had been asked next.
                foreach (var text in await steer())
                {
                    Say(sent, new ChatMessage(ChatRole.User, text));
                }

                steps = 0;
                continue;
            }

            if (steps == MaxCalls)
            {
                run.Added.RemoveRange(run.Added.Count - reply.Messages.Count, reply.Messages.Count);
                throw new AssistantProblem("steps", "This took more looking up than one question may. Ask for a smaller part of it.");
            }

            sent.Add(await LookUpAsync(calls, scope, pictures, run, limit, steps == MaxCalls - 1, ct));
            run.Added.Add(sent[^1]);
            foreach (var text in await steer())
            {
                Say(sent, new ChatMessage(ChatRole.User, text));
                // It is a question of its own, with as many steps as any. The day's limit and the number of
                // things that may be looked up go on counting.
                steps = 0;
            }
        }

        bool WithoutPictures(Exception error)
        {
            var shown = sent.Skip(accepted).ToList();
            if (AssistantPictures.Any(shown) && ModelErrors.MayBeForPictures(error, settings))
            {
                run.PutBack = AssistantPictures.TakeOut(shown);
                run.PutBack += run.Rewrite;
                run.Rewrite();
                return true;
            }

            // From an answer that was stopped, say, before anybody had seen the picture it had looked up. With
            // such a one in it, nearly any error may be for that, and would be there again at every question.
            if (!run.Answered && AssistantPictures.Any(sent) &&
                ((ModelErrors.MayBeForPictures(error) && !ModelErrors.TooLong(error)) || ModelErrors.SaysPictures(error, settings.Model) ||
                    (ModelErrors.MayBeForWhatWasSent(error) && unsettled())))
            {
                plainly();
                accepted = sent.Count;
                return true;
            }

            return false;
        }
    }

    private async Task<ChatResponse> CallAsync(
        IChatClient client, ChatOptions options, List<ChatMessage> sent, Run run, int size, Guid user, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var pieces = new List<ChatResponseUpdate>();
        var wrote = 0;
        var counted = false;
        var begun = false;
        try
        {
            await foreach (var piece in client.GetStreamingResponseAsync(sent, options, ct))
            {
                ModelClients.Complete(piece, id);
                pieces.Add(piece);
                foreach (var content in piece.Contents)
                {
                    switch (content)
                    {
                        case TextContent { Text.Length: > 0 } text:
                            wrote += text.Text.Length;
                            await run.SayAsync(text.Text, ct);
                            break;
                        case ErrorContent error:
                            throw new ModelStreamException(error.Message);
                    }
                }

                begun = true;
            }

            await run.PauseAsync(ct);
            var reply = pieces.ToChatResponse();
            await CountAsync(reply.Usage);
            // Every provider says why it stopped. One that didn't was interrupted, whatever its status was.
            return reply.FinishReason is null ? throw new ModelStreamException("The reply ended early.") : reply;
        }
        finally
        {
            // One that was refused, or never got there, cost nothing. One that was stopped may not have said a
            // word yet, and did.
            if (!counted && (begun || ct.IsCancellationRequested))
            {
                await CountAsync(null);
            }
        }

        // Counted call by call, and when one is stopped as well: it was paid for up to there.
        async Task CountAsync(UsageDetails? usage)
        {
            counted = true;
            var input = usage?.InputTokenCount is > 0 and var told ? told : (long)(size / PerToken);
            var cached = Math.Clamp(usage?.CachedInputTokenCount ?? 0, 0, input);
            var output = usage?.OutputTokenCount is > 0 and var written ? written : (long)(wrote / PerToken);
            run.Input += input;
            run.Cached += cached;
            run.Output += output;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO ext_mcp."AssistantUsage" ("UserId", "Day", "InputTokens", "CachedTokens", "OutputTokens", "Questions")
                VALUES ({user}, {DateOnly.FromDateTime(DateTime.UtcNow)}, {input}, {cached}, {output}, {(run.Calls == 1 ? 1 : 0)})
                ON CONFLICT ("UserId", "Day") DO UPDATE SET
                    "InputTokens" = "AssistantUsage"."InputTokens" + EXCLUDED."InputTokens",
                    "CachedTokens" = "AssistantUsage"."CachedTokens" + EXCLUDED."CachedTokens",
                    "OutputTokens" = "AssistantUsage"."OutputTokens" + EXCLUDED."OutputTokens",
                    "Questions" = "AssistantUsage"."Questions" + EXCLUDED."Questions"
                """, CancellationToken.None);
        }
    }

    private async Task<ChatMessage> LookUpAsync(
        List<FunctionCallContent> calls, AssistantScope scope, AssistantPictures? pictures, Run run, int limit, bool last, CancellationToken ct)
    {
        using var turns = new SemaphoreSlim(MaxToolsAtOnce);
        var answers = await Task.WhenAll(calls.Select(async call =>
        {
            if (Interlocked.Increment(ref run.ToolCount) > MaxTools)
            {
                return new FunctionResultContent(call.CallId, "No more can be looked up for this question. Answer with what you have, and say what you didn't get to.");
            }

            await turns.WaitAsync(ct);
            try
            {
                await run.Events.WriteAsync(new("tool", new { id = call.CallId, tool = call.Name, text = AssistantTools.Doing(call.Name, call.Arguments, scope), done = false }), ct);
                var result = await tools.RunAsync(call.Name, call.Arguments, scope, limit, pictures, ct);
                run.LookedUp(result.Text, new AssistantPart(result.Label, call.Name, result.Failed));
                await run.Events.WriteAsync(new("tool", new { id = call.CallId, tool = call.Name, text = result.Label, done = true, failed = result.Failed }), ct);
                return new FunctionResultContent(call.CallId, result.Picture is { } picture ? new List<AIContent> { new TextContent(result.Text), picture } : result.Text);
            }
            finally
            {
                turns.Release();
            }
        }));
        if (last)
        {
            const string end = "[This is the last thing you can look up for this question. Answer now.]";
            if (answers[^1].Result is List<AIContent> parts)
            {
                parts.Add(new TextContent(end));
            }
            else
            {
                answers[^1].Result += "\n" + end;
            }
        }

        return new ChatMessage(ChatRole.Tool, [.. answers]);
    }

    // --- the conversation so far

    /// <summary>
    /// What was said before, as this model has to be sent it: its own messages exactly as they were, or
    /// their text alone when anything they were said under has changed since. What is left out counts
    /// toward that: without it, the rest is another conversation.
    /// </summary>
    private static List<ChatMessage> History(
        AssistantSettings settings, AssistantConversation conversation, IReadOnlyList<AssistantMessage> readable,
        IReadOnlyList<AssistantMessage> earlier, string instructions, IList<AITool> declared)
    {
        var under = Fingerprint(settings, instructions, declared, earlier.Except(readable).Select(m => m.Order).Order());
        if (conversation.Fingerprint != under)
        {
            conversation.Fingerprint = under;
            conversation.SequenceStart = earlier.Count == 0 ? 0 : earlier.Max(m => m.Order) + 1;
        }

        var history = new List<ChatMessage>();
        foreach (var message in readable)
        {
            if (message.Order >= conversation.SequenceStart && message.Content is { } content &&
                JsonSerializer.Deserialize<List<ChatMessage>>(content, AIJsonUtilities.DefaultOptions) is { } exact)
            {
                exact.ForEach(m => Say(history, Restored(m)));
            }
            else if (message.Text.Length > 0)
            {
                Say(history, new ChatMessage(message.FromUser ? ChatRole.User : ChatRole.Assistant, message.Text));
            }

            if (!message.FromUser && message.State != AssistantMessageState.Complete && history.Count > 0 && history[^1].Role != ChatRole.Assistant)
            {
                // It ended on a question or on something looked up. A conversation takes turns, so its turn is marked.
                history.Add(new ChatMessage(ChatRole.Assistant, "(I was stopped before I could answer.)"));
            }
        }

        return history;
    }

    /// <summary>
    /// A tool's results as they were before they were saved. What one holds is anything at all to the library,
    /// so it comes back as bare JSON, and would be sent as that: a text in quotation marks, a picture as its
    /// letters.
    /// </summary>
    private static ChatMessage Restored(ChatMessage message)
    {
        foreach (var result in message.Contents.OfType<FunctionResultContent>())
        {
            result.Result = result.Result switch
            {
                JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
                JsonElement { ValueKind: JsonValueKind.Array } parts => parts.Deserialize<List<AIContent>>(AIJsonUtilities.DefaultOptions),
                var other => other,
            };
        }

        return message;
    }

    /// <summary>
    /// Adds to a conversation so that it goes on taking turns, which some local servers insist on: two
    /// questions in a row are one, and one asked over something looked up comes after a word about that.
    /// The same for what is sent now and for what is sent again, or no provider could keep it in between.
    /// </summary>
    private static void Say(List<ChatMessage> conversation, ChatMessage message)
    {
        if (message.Role == ChatRole.User && conversation is [.., var last])
        {
            if (last.Role == ChatRole.User)
            {
                conversation[^1] = new ChatMessage(ChatRole.User, $"{last.Text}\n\n{message.Text}");
                return;
            }

            if (last.Role == ChatRole.Tool)
            {
                conversation.Add(new ChatMessage(ChatRole.Assistant, "(I was asked something more before I could answer.)"));
            }
        }

        conversation.Add(message);
    }

    /// <summary>
    /// What may be sent to a model again: the questions, each with its answer, whose projects can all still
    /// be read. A question goes with its answer, or it would look like one that never got any.
    /// </summary>
    private static List<AssistantMessage> Readable(IReadOnlyList<AssistantMessage> earlier, AssistantScope scope)
    {
        var readable = new List<AssistantMessage>();
        var exchange = new List<AssistantMessage>();
        foreach (var message in earlier.OrderBy(m => m.Order))
        {
            if (message.FromUser && exchange is [.., { FromUser: false }])
            {
                Settle();
            }

            exchange.Add(message);
        }

        Settle();
        return readable;

        void Settle()
        {
            if (exchange.All(m => m.ProjectIds is { } projects && projects.All(scope.Allows)))
            {
                readable.AddRange(exchange);
            }

            exchange.Clear();
        }
    }

    /// <summary>What is left of one person's day.</summary>
    public static async Task<long> RemainingAsync(McpDbContext db, AssistantSettings settings, Guid user, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var used = await db.AssistantUsage.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == user && u.Day == today, ct);
        return Math.Max(0, settings.DailyTokens - (used?.CountedTokens ?? 0));
    }

    /// <summary>
    /// Goes up when what the model is told of Solo changes otherwise than by its words. What was looked up
    /// before then is sent no more. 2: no email addresses.
    /// </summary>
    private const string Told = "2";

    private static string Fingerprint(AssistantSettings settings, string instructions, IEnumerable<AITool> declared, IEnumerable<int> leftOut) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
            [Told, settings.Provider.ToString(), ModelClients.AddressOf(settings), settings.Model, instructions,
                .. declared.OfType<AIFunctionDeclaration>().Select(t => t.Name + t.Description + t.JsonSchema.GetRawText()),
                .. leftOut.Select(order => order.ToString())]))));

    private static int Size(ChatOptions options, List<ChatMessage> messages) =>
        (options.Instructions?.Length ?? 0) +
        (options.Tools ?? []).OfType<AIFunctionDeclaration>().Sum(t => t.Name.Length + t.Description.Length + t.JsonSchema.GetRawText().Length) +
        messages.SelectMany(m => m.Contents).Sum(c => c switch
        {
            TextContent text => text.Text.Length,
            FunctionResultContent { Result: List<AIContent> parts } => parts.Sum(p => p switch
            {
                TextContent text => text.Text.Length,
                DataContent picture => (int)(AssistantPictures.TokensOf(picture) * PerToken),
                _ => 0,
            }),
            FunctionResultContent result => result.Result?.ToString()?.Length ?? 0,
            FunctionCallContent call => call.Name.Length + (call.Arguments?.Sum(a => a.Key.Length + (a.Value?.ToString()?.Length ?? 0)) ?? 0),
            _ => 0,
        });

    private static string Write(List<ChatMessage> messages) => JsonSerializer.Serialize(messages, AIJsonUtilities.DefaultOptions);
    private static string Write(IReadOnlyList<AssistantPart> parts) => JsonSerializer.Serialize(parts, PartsJson);

    public static IReadOnlyList<AssistantPart> ReadParts(AssistantMessage message) =>
        JsonSerializer.Deserialize<List<AssistantPart>>(message.Parts, PartsJson) ?? [];

    private static string ReadPrompt()
    {
        using var stream = typeof(AssistantTurn).Assembly.GetManifestResourceStream("Solo.AI.Assistant.AssistantPrompt.md")
            ?? throw new InvalidOperationException("The Assistant's instructions are missing from the package.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }

    /// <summary>What has come of the question so far.</summary>
    private sealed class Run(AssistantMessage first, ChannelWriter<AssistantEvent> events, SerialLinks links)
    {
        private readonly StringBuilder _words = new();
        private readonly List<AssistantPart> _parts = [];
        private readonly Lock _gate = new();
        private bool _apart;

        public AssistantMessage Answer { get; private set; } = first;
        public ChannelWriter<AssistantEvent> Events => events;
        public List<ChatMessage> Added { get; } = [];
        public AssistantProblem? Problem { get; private set; }

        /// <summary>How much has been said, to tell whether a call that failed had said anything.</summary>
        public int Said { get; private set; }

        /// <summary>Whether a model has replied to anything of this question.</summary>
        public bool Answered { get; set; }

        /// <summary>Puts back pictures that were left out, until a model has answered without them.</summary>
        public Action? PutBack { get; set; }

        // The answer before this one, kept when something was said in the middle.
        private (AssistantMessage Answer, List<ChatMessage> Added)? _before;
        public int Calls;
        public int ToolCount;
        public long Input, Cached, Output;

        public IReadOnlyList<AssistantPart> Parts => _parts;
        public string Text => string.Join("\n\n", _parts.Where(p => p.Tool is null).Select(p => p.Text));

        /// <summary>Another answer, after something was said in the middle of the one before.</summary>
        public void Begin(AssistantMessage next)
        {
            _before = (Answer, [.. Added]);
            Answer = next;
            _parts.Clear();
            Added.Clear();
            _apart = false;
        }

        /// <summary>Keeps the answer before this one again, after something in it was changed.</summary>
        public void Rewrite()
        {
            if (_before is var (answer, added) && added.Count > 0)
            {
                answer.Content = Write(added);
            }
        }

        public async Task SayAsync(string piece, CancellationToken ct) => await SendAsync(links.Next(piece), ct);

        /// <summary>The end of a stretch of words: what follows is looked up, or is another reply.</summary>
        public async Task PauseAsync(CancellationToken ct)
        {
            await SendAsync(links.Rest(), ct);
            Settle();
        }

        private async Task SendAsync(string text, CancellationToken ct)
        {
            if (text.Length == 0)
            {
                return;
            }

            // Kept before it is sent: if it can't be, it was still said.
            _words.Append(text);
            Said += text.Length;
            await events.WriteAsync(new("text", new { text, apart = _apart }), ct);
            _apart = false;
        }

        private void Settle()
        {
            if (_words.ToString().Trim() is { Length: > 0 } said)
            {
                _parts.Add(new AssistantPart(said));
                _apart = true;
            }

            _words.Clear();
        }

        public void LookedUp(string text, AssistantPart part)
        {
            lock (_gate)
            {
                links.Learn(text);
                _parts.Add(part);
                _apart = true;
            }
        }

        public void Fail(string code, string message)
        {
            Problem = new AssistantProblem(code, message);
            Answer.State = AssistantMessageState.Failed;
            Answer.Note = message;
        }

        public void End()
        {
            _words.Append(links.Rest());
            Settle();
            // What a model was in the middle of when it was stopped was never one of its messages. Its
            // words are kept as text, or the next question would go to a model that doesn't know them.
            if (Answer.State != AssistantMessageState.Complete)
            {
                // A call whose result never came can't be sent back either.
                if (Added.LastOrDefault() is { } unanswered && unanswered.Contents.OfType<FunctionCallContent>().Any())
                {
                    Added.RemoveAt(Added.Count - 1);
                }

                var kept = string.Concat(Added.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Text));
                var last = _parts.LastOrDefault();
                if (last is { Tool: null } && !Simplify(kept).Contains(Simplify(last.Text), StringComparison.Ordinal))
                {
                    Added.Add(new ChatMessage(ChatRole.Assistant, last.Text));
                }
            }

            static string Simplify(string text) => text.Replace("|", "").Replace(" ", "").Replace("\n", "");
        }
    }
}
