namespace Solo.AI.Assistant;

/// <summary>One line of what the page is told while a question is answered: an event's name and what it carries.</summary>
public sealed record AssistantEvent(string Type, object? Data = null);

/// <summary>A stretch of an answer as it is shown: words, or one thing that was looked up.</summary>
/// <param name="Tool">The tool's name, which picks the icon. Null for words.</param>
public sealed record AssistantPart(string Text, string? Tool = null, bool Failed = false);

/// <summary>Something that went wrong, in a sentence for whoever asked. The code is for the page.</summary>
public sealed class AssistantProblem(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
