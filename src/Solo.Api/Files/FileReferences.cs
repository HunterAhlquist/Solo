using Solo.Extensibility;
using Solo.Extensions;

namespace Solo.Api.Files;

/// <summary>Which extensions keep files, and which of those files each still uses.</summary>
public sealed class FileReferences(IServiceProvider services, ExtensionState state)
{
    /// <summary>
    /// Whether files may be uploaded for this extension: it is running, and it
    /// can say later what it still uses. One that can't would never have
    /// anything cleaned up.
    /// </summary>
    public bool Accepts(string extensionId) => TypesFor(extensionId).Any();

    /// <summary>
    /// Those of these files the extension uses, or null when it can't be asked,
    /// because it isn't loaded or is disabled. Never read null as "none".
    /// </summary>
    public async Task<IReadOnlySet<Guid>?> InUseAsync(
        string extensionId, IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        var types = TypesFor(extensionId).ToList();
        if (types.Count == 0)
        {
            return null;
        }

        var used = new HashSet<Guid>();
        foreach (var type in types)
        {
            used.UnionWith(await ((ISoloFileReferences)services.GetRequiredService(type)).InUseAsync(fileIds, ct));
        }
        return used;
    }

    private IEnumerable<Type> TypesFor(string extensionId) =>
        state.Enabled.FirstOrDefault(p => p.Id == extensionId)?.LoadedAssembly is { } assembly
            ? services.GetServices<FileReferencesRegistration>()
                .Select(r => r.ReferencesType).Where(t => t.Assembly == assembly)
            : [];
}
