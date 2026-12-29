using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Solo.AI.Assistant;

/// <summary>
/// The pictures one conversation may still look at.
/// </summary>
/// <remarks>
/// A conversation is sent whole with every question, its pictures too, and once a model has answered to them
/// they can't be taken out again: a provider accepts what its model thought only after exactly what it had seen. So there is an end to them,
/// and it comes before a provider's own. Anthropic makes smaller ones of every picture past the twentieth.
/// </remarks>
public sealed class AssistantPictures
{
    private const int MaxPictures = 20;
    private const long MaxBytes = 20_000_000;

    /// <summary>Ten megabytes once it is written as text, which is as large as one may be.</summary>
    private const int MaxPicture = 7_500_000;

    /// <summary>What a side of a square of it is, that makes one token.</summary>
    private const int Patch = 28;

    /// <summary>Where a large one stops costing more, because the provider makes it smaller first.</summary>
    private const int MostTokens = 4_784;

    private const string Tokens = "tokens";

    private readonly Lock _gate = new();
    private readonly int _largest;
    private int _left = MaxPictures;
    private long _bytes = MaxBytes;

    public AssistantPictures(IEnumerable<ChatMessage> history, int room)
    {
        _largest = room / 4;
        foreach (var picture in In(history))
        {
            _left--;
            _bytes -= picture.Data.Length;
        }
    }

    /// <summary>Takes one of what is left. When there is none, it says so, in words for the model.</summary>
    public (DataContent? Picture, string? Refusal) Take(Protocol.McpPicture found)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(found.Data);
        }
        catch (FormatException)
        {
            return (null, "That picture couldn't be read.");
        }

        var tokens = Math.Clamp((int)(Math.Ceiling((double)found.Width / Patch) * Math.Ceiling((double)found.Height / Patch)), 1, MostTokens);
        if (bytes.Length > MaxPicture || tokens > _largest)
        {
            return (null, $"This picture is too large for the model to look at ({found.Width} × {found.Height}). Say so, and that it can be opened in Design Docs.");
        }

        lock (_gate)
        {
            if (_left <= 0 || _bytes < bytes.Length)
            {
                return (null, "This chat holds as many pictures as it can. Answer with what you have, and say that a new chat can look at others.");
            }

            _left--;
            _bytes -= bytes.Length;
        }

        return (new DataContent(bytes, found.MediaType) { Name = found.Name, AdditionalProperties = new() { [Tokens] = tokens } }, null);
    }

    public static int TokensOf(DataContent picture) => picture.AdditionalProperties?.GetValueOrDefault(Tokens) switch
    {
        int tokens => tokens,
        JsonElement { ValueKind: JsonValueKind.Number } kept => kept.GetInt32(),
        _ => MostTokens,
    };

    public static bool Any(IEnumerable<ChatMessage> messages) => In(messages).Any();

    /// <summary>
    /// Puts words in the place of what these messages show. Only for ones no model has answered yet: what
    /// one has seen can't be taken back. What it returns puts the pictures back.
    /// </summary>
    public static Action TakeOut(IEnumerable<ChatMessage> messages)
    {
        var taken = new List<(FunctionResultContent Result, object? Shown)>();
        foreach (var result in messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
        {
            if (result.Result is IEnumerable<AIContent> parts && parts.OfType<DataContent>().Any())
            {
                taken.Add((result, result.Result));
                result.Result = string.Join('\n', parts.OfType<TextContent>().Select(t => t.Text)
                    .Append("[The picture itself couldn't be shown: the model's provider refused it. Say so if it matters, and that it can be opened in Design Docs.]"));
            }
        }

        return () => taken.ForEach(t => t.Result.Result = t.Shown);
    }

    private static IEnumerable<DataContent> In(IEnumerable<ChatMessage> messages) => messages.SelectMany(m => m.Contents)
        .OfType<FunctionResultContent>().SelectMany(r => r.Result as IEnumerable<AIContent> ?? []).OfType<DataContent>();
}

/// <summary>
/// For servers that take pictures only from a person: what a tool showed goes in a message of its own, after
/// the tool's words.
/// </summary>
/// <remarks>
/// Chat Completions has room for nothing but text in a tool's result. Done as it is sent and not as it is
/// kept, so the conversation is the same whoever it goes to. The word in between is there because some
/// models' templates insist on turns, and a question right after a tool's result would be out of turn.
/// </remarks>
public sealed class PicturesApart(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Apart(messages), options, cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var piece in base.GetStreamingResponseAsync(Apart(messages), options, cancellationToken))
        {
            yield return piece;
        }
    }

    private static IEnumerable<ChatMessage> Apart(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (!message.Contents.OfType<FunctionResultContent>().Any(r => r.Result is IEnumerable<AIContent>))
            {
                yield return message;
                continue;
            }

            var shown = new List<AIContent>();
            var said = new List<AIContent>();
            foreach (var content in message.Contents)
            {
                if (content is not FunctionResultContent { Result: IEnumerable<AIContent> parts } result)
                {
                    said.Add(content);
                    continue;
                }

                said.Add(new FunctionResultContent(result.CallId, string.Join('\n', parts.OfType<TextContent>().Select(t => t.Text))));
                foreach (var picture in parts.OfType<DataContent>())
                {
                    shown.Add(new TextContent($"{picture.Name ?? "The picture"}:"));
                    shown.Add(picture);
                }
            }

            yield return new ChatMessage(message.Role, said);
            yield return new ChatMessage(ChatRole.Assistant, "(I'll look at what that showed.)");
            yield return new ChatMessage(ChatRole.User, [new TextContent("(From Solo, for the tool you called, and not from the person asking.)"), .. shown]);
        }
    }
}
