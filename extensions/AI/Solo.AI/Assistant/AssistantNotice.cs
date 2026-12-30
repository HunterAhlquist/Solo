using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Solo.AI.Data;

namespace Solo.AI.Assistant;

/// <summary>
/// What someone has to be told before they ask anything, and accept: that it is an AI, and who gets what.
/// </summary>
/// <param name="Id">
/// Of these words, of where the questions go and of who it is shown to. A change of the first two is something
/// nobody has accepted yet, so everybody is asked again, but not when it is changed back to what they had
/// accepted. The model isn't part of it: another one of the same provider's gets the same. The person is, so
/// that a page left open from one account can't accept for the next one signed in to in that browser.
/// </param>
/// <param name="Reminder">What stays in view beside the chat from then on.</param>
/// <remarks>The words are here and not in the apps, so that what was accepted is what every one of them showed.</remarks>
public sealed partial record AssistantNotice(string Id, string Title, IReadOnlyList<string> Points, string Reminder)
{
    [GeneratedRegex(@"^claude-(?<family>[a-z]+)-(?<major>\d{1,2})(?:-(?<minor>\d{1,2}))?(?:-\d{8})?$")]
    private static partial Regex Claude();

    private const string OwnServer = "the AI model server that your administrator chose";

    public static AssistantNotice For(AssistantSettings settings, Guid user)
    {
        var provider = ProviderOf(settings);
        const string title = "Before you ask";
        List<string> points =
        [
            "The Assistant is an AI. Its answers can be wrong, so check anything important.",
            $"What you ask goes to {provider ?? OwnServer}, with your name, the earlier messages of the chat and the page you have open, such as a task and its comments. " +
            "So does what the Assistant looks up to answer you, which can be anything you can read here." +
            (provider is null ? " That server may belong to another company." : ""),
        ];
        if (provider is not null)
        {
            points.Add(
                $"Each question also carries a hashed ID for you, so that {provider} can trace misuse to one person. " +
                "The hash doesn't contain your name or email address.");
        }

        var id = Hash(settings, string.Join('\n', ["notice", user.ToString("N"), ModelClients.Destination(settings), title, .. points]));
        return new(id, title, points,
            $"{NameOf(settings)} is an AI and can be wrong. Check anything important. What you ask goes to {provider ?? OwnServer}.");
    }

    /// <summary>
    /// Who is asking, for a provider that wants to tell one person's misuse from another's. Null for a server
    /// of one's own, which has no use for it.
    /// </summary>
    /// <remarks>
    /// Always the same for a person, or it would tell nothing. Keyed, so that nobody can find out whose it is
    /// by hashing every account there is, and different for each provider, so that they can't compare theirs.
    /// </remarks>
    public static string? PersonOf(AssistantSettings settings, Guid user) =>
        ProviderOf(settings) is { } provider ? Hash(settings, $"person\n{provider}\n{user:N}") : null;

    /// <summary>The provider's own name, where it is one that is sent an ID.</summary>
    private static string? ProviderOf(AssistantSettings settings) => settings.Provider switch
    {
        AssistantProvider.Anthropic => "Anthropic",
        AssistantProvider.OpenAI => "OpenAI",
        _ => null,
    };

    /// <summary>The model as its maker writes it, where that can be told from what it is asked for by.</summary>
    public static string NameOf(AssistantSettings settings)
    {
        var model = settings.Model;
        if (Claude().Match(model) is { Success: true } claude)
        {
            var family = claude.Groups["family"].Value;
            return $"Claude {char.ToUpperInvariant(family[0])}{family[1..]} {claude.Groups["major"].Value}" +
                   (claude.Groups["minor"] is { Success: true } minor ? $".{minor.Value}" : "");
        }

        // Only the numbered ones: theirs that anyone can run is "gpt-oss".
        return model.StartsWith("gpt-", StringComparison.Ordinal) && model.Length > 4 && char.IsAsciiDigit(model[4]) ? "GPT" + model[3..] : model;
    }

    // 64 characters, which is as long as OpenAI lets an ID be.
    private static string Hash(AssistantSettings settings, string what) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(settings.IdKey.ToByteArray(), Encoding.UTF8.GetBytes(what)));
}
