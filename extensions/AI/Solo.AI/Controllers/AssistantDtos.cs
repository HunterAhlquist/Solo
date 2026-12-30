using System.ComponentModel.DataAnnotations;
using Solo.AI.Assistant;
using Solo.AI.Data;

namespace Solo.AI.Controllers;

/// <param name="Available">Whether there is an Assistant at all. The page shows nothing of it otherwise.</param>
/// <param name="ResetsAt">When the day's limit starts over.</param>
/// <param name="Notice">What has to be accepted before the first question. Null where there is no Assistant.</param>
public sealed record AssistantStatusDto(bool Available, long RemainingTokens, DateTimeOffset ResetsAt, AssistantNoticeDto? Notice = null);

/// <param name="Points">Its paragraphs, as plain text.</param>
/// <param name="Reminder">What the chat keeps in view once it is accepted.</param>
public sealed record AssistantNoticeDto(string Id, string Title, IReadOnlyList<string> Points, string Reminder, bool Accepted);

/// <param name="Notice">The one that was shown, by its id.</param>
public sealed record AcceptAssistantNoticeRequest([Required, StringLength(64, MinimumLength = 1)] string Notice);

public sealed record AssistantConversationDto(Guid Id, string Title, DateTimeOffset LastMessageAt);

public sealed record AssistantMessageDto(
    Guid Id, bool FromUser, IReadOnlyList<AssistantPart> Parts, AssistantMessageState State, string? Note, DateTimeOffset CreatedAt);

public sealed record AssistantConversationDetailDto(Guid Id, string Title, IReadOnlyList<AssistantMessageDto> Messages);

/// <param name="ConversationId">Null to begin one.</param>
/// <param name="Page">The page the question is asked from, as its path in the app.</param>
/// <param name="Notice">
/// The one the app has in view, by its id. When it is no longer the one that holds, the question isn't asked:
/// the app says it goes to somebody it doesn't. Null from an app that doesn't say.
/// </param>
public sealed record AskAssistantRequest(
    Guid? ConversationId,
    [Required, StringLength(20_000, MinimumLength = 1)] string Text,
    [StringLength(500)] string? Page,
    [StringLength(64)] string? Notice = null);

/// <param name="MessageId">
/// The answer it is for, as <c>started</c> named it. One that comes in late is then refused, and not added
/// to the next answer, which has already been asked it. Null from an app that doesn't say.
/// </param>
public sealed record SteerAssistantRequest(
    Guid ConversationId,
    [Required, StringLength(20_000, MinimumLength = 1)] string Text,
    Guid? MessageId = null);

/// <param name="HasKey">Whether one is stored or set in the environment. What it is, is never told.</param>
/// <param name="KeyProblem">Why the environment's key can't be used with these settings.</param>
public sealed record AssistantSettingsDto(
    AssistantProvider Provider, string? Address, bool HasKey, bool KeyFromEnvironment, string? KeyProblem,
    string Model, int? ContextTokens, int DailyTokens, IReadOnlyList<Guid> ExcludedProjectIds, bool Configured, uint Version);

/// <param name="Key">Null leaves the stored one, unless the address it was for has changed. Empty removes it.</param>
public sealed record SaveAssistantSettingsRequest(
    [EnumDataType(typeof(AssistantProvider))] AssistantProvider Provider,
    [StringLength(500)] string? Address,
    [StringLength(1000)] string? Key,
    [StringLength(200)] string? Model,
    [Range(2048, 10_000_000)] int? ContextTokens,
    [Range(1000, 1_000_000_000)] int DailyTokens,
    IReadOnlyList<Guid>? ExcludedProjectIds,
    uint Version);

/// <param name="Said">The provider's own words, when it had any.</param>
public sealed record AssistantTestDto(bool Works, string Message, string? Said = null);

public sealed record AssistantUsageDto(Guid UserId, DateOnly Day, int Questions, long InputTokens, long CachedTokens, long OutputTokens, long CountedTokens);
