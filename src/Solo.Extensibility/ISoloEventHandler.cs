using Solo.Shared;

namespace Solo.Extensibility;

/// <summary>
/// Post-commit, best-effort handler for core domain events (cannot veto; use
/// <see cref="ISoloOperationHook"/> to intercept writes). Failures are logged and isolated.
/// </summary>
public interface ISoloEventHandler
{
    /// <summary>Entity types this handler wants, from <c>Solo.Shared.Hubs.EntityTypes</c>. Empty means all.</summary>
    IReadOnlySet<string> EntityTypes => new HashSet<string>();

    ValueTask HandleAsync(SoloDomainEvent domainEvent, CancellationToken ct);
}

/// <summary>A committed change to a core entity.</summary>
public sealed record SoloDomainEvent(
    string EntityType,
    Guid EntityId,
    ChangeKind Kind,
    IReadOnlyList<string> ChangedFields,
    Guid ActorUserId,
    Guid? ProjectId,
    Guid? BoardId);
