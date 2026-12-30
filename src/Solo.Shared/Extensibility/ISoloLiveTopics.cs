using Solo.Shared.Hubs;

namespace Solo.Shared.Extensibility;

/// <summary>
/// Realtime topic subscriptions and presence over the host's SignalR connection.
/// Subscriptions and presence are automatically restored across reconnects.
/// </summary>
public interface ISoloLiveTopics
{
    /// <summary>Sends a message to a subscribed project topic's extension handler (contract 1.10).</summary>
    Task<LiveSendResult> SendAsync(Guid projectId, string topic, string kind, string? data = null,
        CancellationToken ct = default);

    bool IsConnected { get; }

    /// <summary>Raised when the realtime connection drops or reconnects.</summary>
    event Func<Task>? ConnectionChanged;

    /// <summary>
    /// Subscribes to a project topic (requires project read access). Dispose the returned
    /// handle to unsubscribe and clear presence on the topic.
    /// </summary>
    Task<IAsyncDisposable> SubscribeAsync(
        Guid projectId,
        string topic,
        Func<TopicMessage, Task> onMessage,
        Func<IReadOnlyList<TopicPresenceEntry>, Task>? onPresence = null);

    /// <summary>Sets the signed-in user's presence state on a subscribed project topic.</summary>
    Task SetPresenceAsync(Guid projectId, string topic, PresenceMode mode);

    /// <summary>
    /// Subscribes to a user-scoped topic published via <c>ISoloLiveUpdates.PublishToUserAsync</c>
    /// (contract 1.8). Messages carry an empty <c>ProjectId</c>. Dispose to unsubscribe.
    /// </summary>
    Task<IAsyncDisposable> SubscribeUserAsync(string topic, Func<TopicMessage, Task> onMessage);
}
