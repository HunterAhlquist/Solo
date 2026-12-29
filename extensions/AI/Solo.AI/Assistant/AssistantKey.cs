using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Solo.AI.Data;

namespace Solo.AI.Assistant;

/// <summary>
/// The model provider's key: sealed in the settings row, or named in the server's environment.
/// </summary>
/// <remarks>
/// <para>The same rules as core's SMTP password. A key goes only to the address it was given for:
/// changing the address drops the stored one, and one in the environment has to say which it is for.
/// Otherwise a super admin, who is never shown the key, could have it sent to a server of their own.</para>
///
/// <para>What seals it is kept in the same database, so this protects a leaked table and not a leaked
/// database. The environment is the place for a key that has to survive that.</para>
/// </remarks>
public sealed class AssistantKey(IDataProtectionProvider protection, IConfiguration configuration)
{
    public const string EnvironmentKey = "Mcp:Assistant:ApiKey";
    public const string EnvironmentAddressKey = "Mcp:Assistant:ApiKeyAddress";

    private readonly IDataProtector _protector = protection.CreateProtector("Solo.AI.AssistantKey");

    public bool FromEnvironment => !string.IsNullOrWhiteSpace(configuration[EnvironmentKey]);

    public string Protect(string key) => _protector.Protect(key);

    /// <summary>Why the environment's key can't be used with these settings, for whoever is editing them.</summary>
    public string? Refusal(AssistantSettings settings)
    {
        if (!FromEnvironment)
        {
            return null;
        }

        var named = ModelClients.Origin(configuration[EnvironmentAddressKey]);
        if (named is null)
        {
            return "The key is set in the server's environment, which must also name the address it is for. " +
                   $"Set Mcp__Assistant__ApiKeyAddress there, for example to {ModelClients.AnthropicAddress}.";
        }

        return named == ModelClients.Origin(ModelClients.AddressOf(settings))
            ? null
            : $"The key in the server's environment is for {named}. Use that address, or change Mcp__Assistant__ApiKeyAddress.";
    }

    public string? Resolve(AssistantSettings settings)
    {
        if (FromEnvironment)
        {
            return Refusal(settings) is null ? configuration[EnvironmentKey]!.Trim() : null;
        }

        if (settings.ProtectedKey is not { } sealedKey)
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(sealedKey);
        }
        catch (CryptographicException)
        {
            // Sealed under keys this database no longer has, after a partial restore for one. The same as
            // having none: the settings page then asks for it again.
            return null;
        }
    }

    /// <summary>Whether there is enough here to ask a question. Until then the Assistant is nowhere to be seen.</summary>
    public bool Configured(AssistantSettings? settings) =>
        settings is { Model.Length: > 0 } &&
        ModelClients.Origin(ModelClients.AddressOf(settings)) is not null &&
        (settings.Provider == AssistantProvider.Compatible
            ? settings.ContextTokens is > 0 && Refusal(settings) is null
            : Resolve(settings) is not null);
}
