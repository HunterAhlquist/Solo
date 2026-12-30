namespace Solo.Extensibility;

/// <summary>
/// Best-effort realtime notifications to clients subscribed via <c>ISoloLiveTopics</c>.
/// Call after committing changes; the originating connection is excluded automatically.
/// </summary>
public interface ISoloLiveUpdates
{
    /// <summary>Publishes a message to subscribers of a project topic. Prefix topic names with your extension id.</summary>
    Task PublishAsync(Guid projectId, string topic, string kind, string? data = null, CancellationToken ct = default);

    /// <summary>
    /// Publishes a message to a user-scoped topic across all of that user's open tabs (contract 1.8).
    /// Messages arrive with an empty <c>ProjectId</c>.
    /// </summary>
    Task PublishToUserAsync(Guid userId, string topic, string kind, string? data = null, CancellationToken ct = default);
}
