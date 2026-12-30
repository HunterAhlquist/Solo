using System.Text.Json;
using System.Text.Json.Serialization;
using Solo.Shared.Extensibility;

namespace Solo.AI.Client;

/// <summary>The Assistant's own endpoints, as its page parts call them. The same thin layer as <see cref="McpApi"/>.</summary>
public sealed class AssistantApi(ISoloClientApi api)
{
    private const string Root = $"{McpApi.EndpointPath}/assistant";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// Raised when the settings were saved, so that the Assistant appears or goes at once for whoever did
    /// it. Everybody else sees it with their next page load.
    /// </summary>
    public static event Action? SettingsSaved;

    public Task<AssistantStatusDto> StatusAsync(CancellationToken ct = default) => api.GetAsync<AssistantStatusDto>(Root, ct);

    /// <param name="notice">The one that was read, by its id. Refused when it is no longer the one to accept.</param>
    public Task AcceptAsync(string notice) => api.SendAsync(HttpMethod.Post, $"{Root}/consent", new { notice });

    public Task<List<AssistantConversationDto>> ConversationsAsync() => api.GetAsync<List<AssistantConversationDto>>($"{Root}/conversations");

    public Task<AssistantConversationDetailDto> ConversationAsync(Guid id) =>
        api.GetAsync<AssistantConversationDetailDto>($"{Root}/conversations/{id}");

    public Task DeleteAsync(Guid id) => api.SendAsync(HttpMethod.Delete, $"{Root}/conversations/{id}");

    /// <summary>Asks, and yields what the server tells of the answer as it is made. Leaving the loop stops it.</summary>
    /// <param name="notice">The one in view, by its id. Refused with a 428 when the question would go to somebody it doesn't name.</param>
    public async IAsyncEnumerable<AssistantEvent> AskAsync(
        Guid? conversationId, string text, string? page, string? notice, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var next in api.StreamAsync(HttpMethod.Post, $"{Root}/ask", new { conversationId, text, page, notice }, ct))
        {
            if (next.Type != "ping")
            {
                yield return (JsonSerializer.Deserialize<AssistantEvent>(next.Data, Json) ?? new AssistantEvent()) with { Type = next.Type };
            }
        }
    }

    /// <param name="messageId">The answer it is for, as <c>started</c> named it.</param>
    public Task SteerAsync(Guid conversationId, Guid? messageId, string text) =>
        api.SendAsync(HttpMethod.Post, $"{Root}/steer", new { conversationId, text, messageId });

    public Task<AssistantSettingsDto> SettingsAsync() => api.GetAsync<AssistantSettingsDto>($"{Root}/settings");

    public async Task<AssistantSettingsDto> SaveSettingsAsync(SaveAssistantSettingsRequest settings)
    {
        var saved = await api.SendAsync<AssistantSettingsDto>(HttpMethod.Put, $"{Root}/settings", settings);
        SettingsSaved?.Invoke();
        return saved;
    }

    public Task<AssistantTestDto> TestAsync(SaveAssistantSettingsRequest settings) =>
        api.SendAsync<AssistantTestDto>(HttpMethod.Post, $"{Root}/settings/test", settings);

    public Task<List<string>> ModelsAsync(SaveAssistantSettingsRequest settings) =>
        api.SendAsync<List<string>>(HttpMethod.Post, $"{Root}/settings/models", settings);

    public Task<List<AssistantUsageDto>> UsageAsync() => api.GetAsync<List<AssistantUsageDto>>($"{Root}/settings/usage");
}

// The server half's shapes, restated for the browser, as in McpApi.

public sealed record AssistantStatusDto(bool Available, long RemainingTokens, DateTimeOffset ResetsAt, AssistantNoticeDto? Notice = null);

/// <summary>What someone has to be told, and accept, before they ask anything. The words are the server's.</summary>
public sealed record AssistantNoticeDto(string Id, string Title, IReadOnlyList<string> Points, string Reminder, bool Accepted);

public sealed record AssistantConversationDto(Guid Id, string Title, DateTimeOffset LastMessageAt);

public sealed record AssistantPartDto(string Text, string? Tool = null, bool Failed = false);

public enum AssistantMessageState { Complete, Stopped, Failed }

public sealed record AssistantMessageDto(
    Guid Id, bool FromUser, IReadOnlyList<AssistantPartDto> Parts, AssistantMessageState State, string? Note, DateTimeOffset CreatedAt);

public sealed record AssistantConversationDetailDto(Guid Id, string Title, IReadOnlyList<AssistantMessageDto> Messages);

/// <summary>Any one of the events of an answer. Which of these it carries goes with its type.</summary>
public sealed record AssistantEvent
{
    public string Type { get; init; } = "";
    public Guid? ConversationId { get; init; }
    public Guid? MessageId { get; init; }
    public string? Id { get; init; }
    public string? Tool { get; init; }
    public string? Text { get; init; }
    public bool Apart { get; init; }
    public bool Done { get; init; }
    public bool Failed { get; init; }
    public string? Note { get; init; }
    public string? Message { get; init; }
    public string? Reminder { get; init; }
}

public enum AssistantProvider { Anthropic, OpenAI, Compatible }

public sealed record AssistantSettingsDto(
    AssistantProvider Provider, string? Address, bool HasKey, bool KeyFromEnvironment, string? KeyProblem,
    string Model, int? ContextTokens, int DailyTokens, IReadOnlyList<Guid> ExcludedProjectIds, bool Configured, uint Version);

public sealed record SaveAssistantSettingsRequest(
    AssistantProvider Provider, string? Address, string? Key, string? Model, int? ContextTokens, int DailyTokens,
    IReadOnlyList<Guid> ExcludedProjectIds, uint Version);

public sealed record AssistantTestDto(bool Works, string Message, string? Said = null);

public sealed record AssistantUsageDto(Guid UserId, DateOnly Day, int Questions, long InputTokens, long CachedTokens, long OutputTokens, long CountedTokens);
