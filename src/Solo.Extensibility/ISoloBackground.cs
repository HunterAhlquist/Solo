namespace Solo.Extensibility;

/// <summary>
/// Keyed singleton (<c>[FromKeyedServices("your-id")]</c>) for running scheduled or
/// background work on behalf of users who explicitly granted permission (contract 1.8).
/// Background scopes inherit the user's current project memberships and never super-admin privileges.
/// </summary>
public interface ISoloBackground
{
    /// <summary>Records a grant for the current authenticated HTTP caller. Idempotent.</summary>
    /// <exception cref="InvalidOperationException">Thrown outside a user HTTP request or from background work.</exception>
    Task GrantAsync(CancellationToken ct = default);

    /// <summary>Revokes a user's grant. Returns true if an active grant was removed.</summary>
    Task<bool> RevokeAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Returns true if the user currently holds an active grant for this extension.</summary>
    Task<bool> IsGrantedAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Executes <paramref name="work"/> in a dedicated DI scope acting as <paramref name="userId"/>.
    /// Returns false without executing when the grant or user is absent or the extension is disabled.
    /// </summary>
    Task<bool> RunAsAsync(
        Guid userId, Func<SoloBackgroundScope, CancellationToken, Task> work, CancellationToken ct = default);
}

/// <summary>Services scoped to a single background execution acting as one user.</summary>
public sealed class SoloBackgroundScope
{
    /// <summary>The user this scope acts as (<see cref="ExtensionCaller.IsSuperAdmin"/> is always false).</summary>
    public required ExtensionCaller Caller { get; init; }

    /// <summary>Core query service pre-scoped to <see cref="Caller"/>.</summary>
    public required ISoloQuery Query { get; init; }

    /// <summary>
    /// Authenticated <see cref="HttpClient"/> targeting core's REST API as <see cref="Caller"/>.
    /// Serialize enums as strings; do not retain the client past the scope lifetime.
    /// </summary>
    public required HttpClient Api { get; init; }

    /// <summary>Scoped service provider for resolving the extension's own services and DbContext.</summary>
    public required IServiceProvider Services { get; init; }
}

/// <summary>Claims attached by core to background-work requests.</summary>
public static class SoloBackgroundClaims
{
    /// <summary>Extension id from the active grant, trusted for audit attribution.</summary>
    public const string ExtensionId = "solo:ext";
}
