namespace Solo.Extensibility;

/// <summary>
/// Keyed service (<c>[FromKeyedServices("your-id")]</c>) for storing per-extension JSON
/// metadata on core entities. Each extension can only read and write its own key.
/// </summary>
public interface IExtensionFieldStore
{
    Task<T?> GetAsync<T>(ExtensionEntity entity, Guid entityId, CancellationToken ct = default)
        where T : class;

    Task SetAsync<T>(ExtensionEntity entity, Guid entityId, T value, CancellationToken ct = default)
        where T : class;

    /// <summary>Save against the core entity version; throws DbUpdateConcurrencyException on conflict.</summary>
    Task SetVersionedAsync<T>(ExtensionEntity entity, Guid entityId, T value, uint version,
        CancellationToken ct = default) where T : class;

    Task ClearAsync(ExtensionEntity entity, Guid entityId, CancellationToken ct = default);
}

/// <summary>Core entities carrying an extension field bag.</summary>
public enum ExtensionEntity
{
    Task = 0,
    Epic = 1,
    Board = 2,
}
