namespace Solo.AI.Data;

/// <summary>Whose API the Assistant's questions go to.</summary>
public enum AssistantProvider
{
    Anthropic = 0,
    OpenAI = 1,

    /// <summary>Anything that speaks OpenAI's Chat Completions: LM Studio, Ollama, vLLM, OpenRouter.</summary>
    Compatible = 2,
}

/// <summary>How the Assistant reaches a model, for the whole instance. One row, or none before it is set up.</summary>
public sealed class AssistantSettings
{
    public const int OnlyId = 1;

    public int Id { get; set; } = OnlyId;

    public AssistantProvider Provider { get; set; }

    /// <summary>Only for <see cref="AssistantProvider.Compatible"/>; the other two have an address of their own.</summary>
    public string? Address { get; set; }

    /// <summary>Sealed by <see cref="Assistant.AssistantKey"/>. The API says whether there is one, never what it is.</summary>
    public string? ProtectedKey { get; set; }

    public string Model { get; set; } = "";

    /// <summary>
    /// How much the model can hold, in tokens. Asked for where the server is somebody's own: what it
    /// was started with is theirs to know, and most don't say.
    /// </summary>
    public int? ContextTokens { get; set; }

    /// <summary>What one person may use in a day.</summary>
    public int DailyTokens { get; set; } = 1_000_000;

    /// <summary>Projects that may not leave the instance.</summary>
    public Guid[] ExcludedProjectIds { get; set; } = [];

    /// <summary>
    /// Made up by the database once and never changed or told: what people's IDs for a provider are hashed
    /// with (see <see cref="Assistant.AssistantNotice"/>). With another, everyone would be somebody new to it.
    /// </summary>
    public Guid IdKey { get; set; }

    public Guid UpdatedBy { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public uint Version { get; set; }
}

/// <summary>
/// What was found out about a model by trying it. Beside the settings and not in them: it is nobody's
/// choice, and writing it down must not make a form someone has open out of date.
/// </summary>
public sealed class AssistantModel
{
    public AssistantProvider Provider { get; set; }

    public string Address { get; set; } = "";

    public string Model { get; set; } = "";

    /// <summary>Whether it can see pictures.</summary>
    public bool Sees { get; set; }

    public DateTimeOffset AskedAt { get; set; }
}

/// <summary>That someone accepted a notice, which is asked of them before their first question.</summary>
public sealed class AssistantConsent
{
    public Guid UserId { get; set; }

    /// <summary>Which one, as <see cref="Assistant.AssistantNotice.Id"/>.</summary>
    public string Notice { get; set; } = "";

    /// <summary>Whom it was about, for someone who reads this table. The notice's id doesn't say.</summary>
    public AssistantProvider Provider { get; set; }

    public DateTimeOffset AcceptedAt { get; set; }
}

/// <summary>One person's conversation. Nobody else is shown it, a super admin included.</summary>
public sealed class AssistantConversation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid UserId { get; set; }

    public required string Title { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset LastMessageAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// What the messages from <see cref="SequenceStart"/> on were said under: the provider, the model,
    /// the instructions and the tools. A provider takes its own thinking back only in the conversation
    /// it was had in, so once any of them changes, what came before is sent as its text alone.
    /// </summary>
    public string Fingerprint { get; set; } = "";

    public int SequenceStart { get; set; }

    public List<AssistantMessage> Messages { get; set; } = [];
}

public enum AssistantMessageState
{
    Complete = 0,

    /// <summary>The person stopped it, or went away.</summary>
    Stopped = 1,

    Failed = 2,
}

public sealed class AssistantMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid ConversationId { get; set; }

    public int Order { get; set; }

    public bool FromUser { get; set; }

    /// <summary>What was said, without what was looked up on the way.</summary>
    public string Text { get; set; } = "";

    /// <summary>What to show, in order: text, and the tools between.</summary>
    public string Parts { get; set; } = "[]";

    /// <summary>
    /// The provider's own messages, thinking and tool results included, as they have to be sent again.
    /// </summary>
    /// <remarks>
    /// <c>json</c> and not <c>jsonb</c>, which puts a document's properties in an order of its own: the
    /// property that says what kind of content follows has to be read first.
    /// </remarks>
    public string? Content { get; set; }

    /// <summary>
    /// Every project this was said with something of in view. It is sent to a model again only while all of
    /// them may be read: one can be excluded, or its asker taken out of it, after the fact. Null where it was
    /// never written down, which is as good as no.
    /// </summary>
    public Guid[]? ProjectIds { get; set; }

    public string? Model { get; set; }

    public AssistantMessageState State { get; set; }

    /// <summary>Why it ended, in a sentence, when it isn't complete.</summary>
    public string? Note { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>What one person used in one day, by UTC. It outlives the conversations: it is what the limit counts.</summary>
public sealed class AssistantUsage
{
    public Guid UserId { get; set; }

    public DateOnly Day { get; set; }

    public long InputTokens { get; set; }

    /// <summary>The part of the input the provider had kept from the call before, and charges a fraction for.</summary>
    public long CachedTokens { get; set; }

    public long OutputTokens { get; set; }

    public int Questions { get; set; }

    /// <summary>
    /// What counts toward the limit. A long conversation sends itself again with every call, nearly all
    /// of it from the provider's cache at about a tenth of the price, and a limit that is there for the
    /// bill has to count it that way.
    /// </summary>
    public static long Counted(long input, long cached, long output) => input - cached + cached / 10 + output;

    public long CountedTokens => Counted(InputTokens, CachedTokens, OutputTokens);
}
