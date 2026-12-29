using System.Collections.Concurrent;
using System.Security.Cryptography;
using Solo.Api.Auth;

namespace Solo.Api.Files;

/// <summary>
/// Addresses that download one stored file, once. A plain link carries no
/// credential — the web session counts only beside a header a link can't send
/// (see <see cref="SessionCookie"/>), and the desktop app's is a bearer token —
/// and fetching the file in script to save it would hold all of it in memory.
/// So an authenticated POST asks for one of these, and the browser downloads
/// from it by itself.
/// </summary>
/// <remarks>
/// As <see cref="HubTickets"/>: the address ends up in access logs, so it is
/// short-lived and spent by its first use; and in memory, because the deployment
/// is one instance. It names who asked, whose access is checked again when it is
/// used.
/// </remarks>
public sealed class FileTickets(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    public sealed record Grant(Guid FileId, Guid UserId, string Name, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Grant> _grants = new();

    public (string Token, DateTimeOffset ExpiresAt) Issue(Guid fileId, Guid userId, string name)
    {
        var now = time.GetUtcNow();
        foreach (var (hash, grant) in _grants)
        {
            if (grant.ExpiresAt <= now)
            {
                _grants.TryRemove(hash, out _);
            }
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var issued = new Grant(fileId, userId, name, now + Lifetime);
        _grants[SessionTokens.Hash(token)] = issued;
        return (token, issued.ExpiresAt);
    }

    public Grant? Redeem(string token) =>
        _grants.TryRemove(SessionTokens.Hash(token), out var grant) && grant.ExpiresAt > time.GetUtcNow() ? grant : null;
}
