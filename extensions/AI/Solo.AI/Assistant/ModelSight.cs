using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Solo.AI.Data;

namespace Solo.AI.Assistant;

/// <summary>Whether a model can see pictures.</summary>
/// <remarks>
/// It is shown one and asked what is on it. Only Anthropic would say so if it were asked outright, and a
/// server of one's own may take a picture, drop it, and answer as if there had been none. The answer is kept
/// for each model at each address, and pressing Test in the settings asks again.
/// </remarks>
public sealed class ModelSight(McpDbContext db, ModelClients models, ILogger<ModelSight> logger)
{
    /// <summary>What is on SightTest.png. Nobody guesses it.</summary>
    private const string Number = "4729";

    private static readonly byte[] Picture = ReadPicture();

    /// <summary>What is known, or what comes of asking when nothing is. No, where even that told nothing.</summary>
    public async Task<bool> SeesAsync(AssistantSettings settings, CancellationToken ct)
    {
        var (provider, address, model) = (settings.Provider, Address(settings), settings.Model);
        return await db.AssistantModels.AsNoTracking()
                .Where(m => m.Provider == provider && m.Address == address && m.Model == model).Select(m => (bool?)m.Sees).FirstOrDefaultAsync(ct)
            ?? await AskAsync(settings, ct) ?? false;
    }

    /// <summary>Shows it the picture, and keeps the answer. Null when it can't be told, as when nobody answers.</summary>
    public async Task<bool?> AskAsync(AssistantSettings settings, CancellationToken ct)
    {
        if (await LookAsync(settings, ct) is not { } sees)
        {
            return null;
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext_mcp."AssistantModels" ("Provider", "Address", "Model", "Sees", "AskedAt")
            VALUES ({(int)settings.Provider}, {Address(settings)}, {settings.Model}, {sees}, {DateTimeOffset.UtcNow})
            ON CONFLICT ("Provider", "Address", "Model") DO UPDATE SET "Sees" = EXCLUDED."Sees", "AskedAt" = EXCLUDED."AskedAt"
            """, ct);
        logger.LogInformation("The Assistant's model {Model} {Sees} see pictures.", settings.Model, sees ? "can" : "can't");
        return sees;
    }

    private async Task<bool?> LookAsync(AssistantSettings settings, CancellationToken ct)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The first question to a server of one's own is also what loads the model.
        time.CancelAfter(TimeSpan.FromSeconds(ModelClients.IsOwnServer(settings) ? 180 : 30));
        try
        {
            using var client = models.Create(settings);
            var said = "";
            await foreach (var piece in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, [new TextContent("Which number is on this picture? Answer with the number alone."), new DataContent(Picture, "image/png")])],
                ModelClients.Options(settings, null, null), time.Token))
            {
                if (piece.Contents.OfType<ErrorContent>().FirstOrDefault() is { } error)
                {
                    throw new ModelStreamException(error.Message);
                }

                said += piece.Text;
            }

            return string.IsNullOrWhiteSpace(said) ? null : said.Contains(Number, StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Refusing it for being a picture is an answer. Anything else may be over in a minute.
            return ModelErrors.Said(e) is { } why && new[] { "image", "multimodal", "multi-modal", "vision", "mmproj" }
                .Any(word => why.Contains(word, StringComparison.OrdinalIgnoreCase)) ? false : null;
        }
    }

    private static string Address(AssistantSettings settings) => ModelClients.AddressOf(settings) ?? "";

    private static byte[] ReadPicture()
    {
        using var stream = typeof(ModelSight).Assembly.GetManifestResourceStream("Solo.AI.Assistant.SightTest.png")
            ?? throw new InvalidOperationException("The picture a model is tested with is missing from the package.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
