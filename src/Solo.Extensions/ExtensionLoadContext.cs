using System.Reflection;
using System.Runtime.Loader;

namespace Solo.Extensions;

/// <summary>
/// One load context per extension, so two extensions can carry different
/// versions of the same private dependency without colliding.
/// </summary>
/// <remarks>
/// <para><b>The load-bearing rule is <see cref="IsShared"/>.</b> Contract and
/// framework assemblies must resolve from the default context, never from a
/// private copy in the package. Load a private <c>Solo.Extensibility</c> and the
/// <c>ISoloOperationHook</c> the extension implements is not the
/// <c>ISoloOperationHook</c> the host dispatches — the classic plugin bug, and
/// it presents as a hook that silently never runs.</para>
///
/// <para>The rule names whole families, <c>System.*</c> and
/// <c>Microsoft.Extensions.*</c> among them, and libraries that are nobody's
/// framework live there too: <c>Microsoft.Extensions.AI</c>, say. For those the
/// package's copy is the only one there is, so it is used. The host still
/// decides first, and by name alone: when it has the library at <em>any</em>
/// version, the package gets that one or a load error saying the version is too
/// low, never a second copy whose types don't match the first's.</para>
///
/// <para>Non-collectible on purpose. Unloading would require every MVC and EF
/// reference into the extension to drop, which they will not, and the lifecycle
/// is restart-based anyway: there is no rescan for extensions.</para>
/// </remarks>
public sealed class ExtensionLoadContext(string extensionId, IReadOnlyDictionary<string, byte[]> dependencies)
    : AssemblyLoadContext($"solo-ext:{extensionId}", isCollectible: false)
{
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // null defers to the default context.
        if (assemblyName.Name is not { } name || IsContract(name) ||
            !dependencies.TryGetValue(name, out var bytes) ||
            (IsShared(name) && HostHas(name)))
        {
            return null;
        }

        return LoadFromStream(new MemoryStream(bytes, writable: false));
    }

    /// <summary>
    /// Asked without a version. A host copy older than the package wants fails a
    /// versioned request the same way a missing one does, and taking that for
    /// "missing" is how two copies of one library would end up loaded.
    /// </summary>
    private static bool HostHas(string name)
    {
        try
        {
            Default.LoadFromAssemblyName(new AssemblyName(name));
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// The host's or nothing: a package that carries these built itself wrong,
    /// and must not get its own even if the host's could not be found.
    /// </summary>
    private static bool IsContract(string name) => name is "Solo.Extensibility" or "Solo.Shared";

    /// <summary>
    /// Assemblies that must be the host's instance rather than the package's,
    /// wherever the host has one.
    /// Anything a type could cross the boundary on belongs here.
    /// </summary>
    internal static bool IsShared(string name) =>
        IsContract(name) ||
        name.StartsWith("System.", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) ||
        name.StartsWith("Npgsql", StringComparison.Ordinal) ||
        name is "netstandard" or "mscorlib";
}
