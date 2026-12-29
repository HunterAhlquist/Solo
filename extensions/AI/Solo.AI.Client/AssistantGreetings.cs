namespace Solo.AI.Client;

/// <summary>What a new chat opens with. It isn't part of the conversation, and goes when that begins.</summary>
public static class AssistantGreetings
{
    public static readonly IReadOnlyList<string> All =
    [
        "What's up?",
        "What's next?",
        "Hey! Need a hand?",
        "What are we making today?",
        "Stuck on something?",
        "Where were we?",
        "Looking for something?",
        "What's on the board?",
        "Ready when you are!",
        "Got a question?",
    ];

    public static string Any(string? but = null)
    {
        var left = All.Where(g => g != but).ToList();
        return left[Random.Shared.Next(left.Count)];
    }
}
