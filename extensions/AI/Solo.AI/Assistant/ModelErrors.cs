using System.ClientModel;
using System.Net;
using Anthropic.Exceptions;
using Solo.AI.Data;

namespace Solo.AI.Assistant;

/// <summary>What a provider's error means to somebody who asked a question.</summary>
public static class ModelErrors
{
    private const string AskAdmin = "Someone who administers this instance can check it in Admin settings, under Solo AI.";

    public static AssistantProblem Explain(Exception error, AssistantSettings settings)
    {
        var own = ModelClients.IsOwnServer(settings);
        var who = settings.Provider switch
        {
            AssistantProvider.Anthropic => "Anthropic",
            AssistantProvider.OpenAI => "OpenAI",
            _ => "The model server",
        };
        var said = Said(error);
        if (TooLong(error))
        {
            return new("full", "This conversation is too long for the model. Start a new chat to go on.", error);
        }

        return Status(error) switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new("provider", $"{who} refused the key. {AskAdmin}", error),
            HttpStatusCode.PaymentRequired =>
                new("provider", $"{who} says the account has no credit left. {AskAdmin}", error),
            HttpStatusCode.NotFound =>
                new("provider", $"{who} has no model called {settings.Model}. {AskAdmin}", error),
            HttpStatusCode.TooManyRequests =>
                new("busy", $"{who} is taking no more questions just now. Try again in a minute.", error),
            HttpStatusCode.BadRequest when said?.Contains("credit balance", StringComparison.OrdinalIgnoreCase) == true =>
                new("provider", $"{who} says the account has no credit left. {AskAdmin}", error),
            { } status when (int)status >= 500 =>
                new("busy", $"{who} has a problem of its own just now ({(int)status}). Try again in a minute.", error),
            { } status => new("provider", $"{who} didn't accept the question ({(int)status}). {AskAdmin}", error),
            null when error is HttpRequestException or IOException and not HttpIOException || error.InnerException is HttpRequestException =>
                new("offline", own ? $"The model server isn't answering. Is it running? {AskAdmin}" : $"{who} can't be reached just now. Try again in a minute.", error),
            null => new("provider", $"{who} stopped before it had finished. Try again.", error),
        };
    }

    /// <summary>
    /// The provider's own message, for a super admin testing the settings. Never a raw response, and never
    /// the key: some servers repeat the one they refuse, and what is saved here is shown to nobody.
    /// </summary>
    public static string? Said(Exception error, string? key = null)
    {
        var said = error is ModelStreamException or AnthropicApiException or ClientResultException ? error.Message : null;
        return said is null ? null : Short(string.IsNullOrEmpty(key) ? said : said.Replace(key, "•••", StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether it may be for a picture that this was refused. Few say so: a server that reads PNG and not
    /// WebP, or a file that is damaged, comes back as any other bad request.
    /// </summary>
    public static bool MayBeForPictures(Exception error) =>
        (int?)Status(error) is 400 or 413 or 415 or 422 && Said(error)?.Contains("credit balance", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>
    /// The same from a server of one's own, where a picture it can't take is as often a fault of the server's,
    /// or the end of it: then there is no status at all.
    /// </summary>
    public static bool MayBeForPictures(Exception error, AssistantSettings settings) =>
        MayBeForPictures(error) || SaysPictures(error, settings.Model) ||
        (ModelClients.IsOwnServer(settings) && !IsBusy(error) && (Status(error) is null || (int?)Status(error) >= 500));

    /// <summary>Whether it can have come of what was asked: not of the key, the account, the model's name or how busy it is.</summary>
    public static bool MayBeForWhatWasSent(Exception error) =>
        !IsBusy(error) && Status(error) is not (HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden or HttpStatusCode.NotFound) &&
        Said(error)?.Contains("credit balance", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>Over in a minute, and the same for any question. 529 is Anthropic's own for it.</summary>
    private static bool IsBusy(Exception error) => (int?)Status(error) is 429 or 503 or 529;

    /// <summary>
    /// Whether an error is about pictures, whatever its status: llama.cpp has 500 for it, and OpenRouter 404.
    /// The model's own name is taken out first: one called llama-vision has the word in every error there is,
    /// also in one about memory.
    /// </summary>
    public static bool SaysPictures(Exception error, string model)
    {
        if (Said(error) is not { } why)
        {
            return false;
        }

        foreach (var name in new[] { model, model.Split('/')[^1] }.Where(n => n.Length > 0))
        {
            why = why.Replace(name, "", StringComparison.OrdinalIgnoreCase);
        }

        return new[] { "image", "multimodal", "multi-modal", "vision", "mmproj", "only text", "text only", "text-only" }
            .Any(word => why.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    public static HttpStatusCode? Status(Exception error) => error switch
    {
        AnthropicApiException e => e.StatusCode,
        ClientResultException { Status: > 0 } e => (HttpStatusCode)e.Status,
        HttpRequestException e => e.StatusCode,
        _ => null,
    };

    public static bool TooLong(Exception error) => Said(error) is { } said && new[]
    {
        "context length", "context_length", "context size", "context window", "prompt is too long", "maximum context", "n_ctx", "too many tokens",
    }.Any(phrase => said.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    private static string Short(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 300 ? line : line[..300] + "…";
    }
}
