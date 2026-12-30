using System.Security.Cryptography;
using System.Text;

namespace Solo.Api.Auth;

/// <summary>
/// The static first-run account (Setup:Username / Setup:Password), read once at
/// startup. It refuses to exist with a password anyone could guess: the compose
/// template's placeholder is public along with the repo, and until the wizard
/// hands off, a per-IP rate limit is all that stands in front of this pair. An
/// instance deployed without editing it would belong to whoever typed the
/// template's values into its wizard first, and the rate limit is no help when
/// the first guess is right.
/// </summary>
public sealed class SetupAccount
{
    /// <summary>
    /// Long enough that ten guesses a minute never get anywhere. Anything an
    /// operator generates (<c>openssl rand -base64 32</c> is 44) clears it; a
    /// word they made up usually doesn't.
    /// </summary>
    public const int MinimumPasswordLength = 20;

    /// <summary>How every placeholder in deploy/docker-compose.yml and the README starts.</summary>
    private const string PlaceholderPrefix = "CHANGE_ME";

    private static readonly string Remedy =
        $"Set it to a random value of at least {MinimumPasswordLength} characters "
        + "(openssl rand -base64 32 makes one) and restart.";

    private readonly byte[] _usernameHash;
    private readonly byte[] _passwordHash;

    public SetupAccount(IConfiguration config)
    {
        var username = config["Setup:Username"] ?? "";
        var password = config["Setup:Password"] ?? "";
        _usernameHash = SHA256.HashData(Encoding.UTF8.GetBytes(username));
        _passwordHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        // Named the way an operator sets them: compose environment variables.
        DisabledReason =
            string.IsNullOrWhiteSpace(username) ? "Setup__Username is not set. Set it and restart."
            : string.IsNullOrWhiteSpace(password) ? $"Setup__Password is not set. {Remedy}"
            : password.StartsWith(PlaceholderPrefix, StringComparison.OrdinalIgnoreCase)
                ? $"Setup__Password is still the template's {PlaceholderPrefix} placeholder. {Remedy}"
            : password.Length < MinimumPasswordLength
                ? $"Setup__Password is shorter than {MinimumPasswordLength} characters. {Remedy}"
            : null;
    }

    /// <summary>
    /// Why the account can't be used, naming the setting to fix; null when it
    /// can. A disabled account accepts nothing, the right pair included.
    /// </summary>
    public string? DisabledReason { get; }

    public bool Accepts(string? username, string? password)
    {
        if (username is null || password is null)
        {
            return false;
        }

        // Fixed-size digest comparison avoids leaking configured credential lengths,
        // and non-short-circuiting evaluation checks both fields uniformly.
        var userMatches = HashEquals(username, _usernameHash);
        var passwordMatches = HashEquals(password, _passwordHash);
        return DisabledReason is null && (userMatches & passwordMatches);
    }

    private static bool HashEquals(string candidate, ReadOnlySpan<byte> expectedHash)
    {
        Span<byte> candidateHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(candidate), candidateHash);
        return CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash);
    }
}
