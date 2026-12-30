using Solo.Extensions;
using Solo.Shared.Extensibility;

namespace Solo.Extension.PackageCheck;

/// <summary>
/// What would stop a server installing a packed extension, found by the code a
/// server runs.
/// </summary>
/// <remarks>
/// Each check is the host's own: <see cref="ExtensionPackageLoader.LoadZip"/> is
/// what an instance loads a package with and what the updater validates a
/// download with; <see cref="SemanticVersion"/> is what the updater reads a
/// feed entry's version with before it offers anything; <see cref="VersionRange"/>
/// and <see cref="ContractVersion"/> are what both hold the manifest's ranges
/// to. A rule that changes there changes here with it, which is the point: the
/// release scripts are not a place for a second copy of them.
///
/// <para>This is about one package and says nothing of the version a server
/// already has. A server is offered an update only when the feed's version is
/// above its own, so a package that passes here can still be one nobody is
/// offered: rebuilt at the version the last release published. That is asked
/// when the release is assembled, where the last release's manifest is at hand
/// (<c>progress</c> in build/release-manifest.mjs).</para>
/// </remarks>
public static class InstallableUpdate
{
    /// <summary>
    /// The reasons a server could not install <paramref name="path"/>, in
    /// words for a build log. Empty when it could.
    /// </summary>
    public static IReadOnlyList<string> Problems(string path)
    {
        ExtensionPackage package;
        try
        {
            package = ExtensionPackageLoader.LoadZip(path);
        }
        catch (Exception e) when (e is ExtensionPackageException or InvalidDataException or IOException)
        {
            // Nothing else can be said of a package that does not load.
            return [$"the loader refuses it: {e.Message}"];
        }

        var problems = new List<string>();
        var manifest = package.Manifest;

        // The feed entry carries the manifest's version, and the updater offers
        // nothing for an entry whose version it cannot read. The loader's own
        // rule for a version is looser, so a package can load and still never
        // be offered.
        if (!SemanticVersion.TryParse(manifest.Version, out _))
        {
            problems.Add(
                $"its version '{manifest.Version}' loads but is not one the updater can read " +
                "(up to three numbers, then an optional -prerelease and +build), so no server would be offered it");
        }

        // build/pack-extension.sh names the package from the manifest, and the
        // release describes it under that name. A package under another name
        // was not made from the manifest inside it.
        var expected = $"solo-{manifest.Id}-{manifest.Version}.zip";
        var name = Path.GetFileName(path);
        if (!string.Equals(name, expected, StringComparison.Ordinal))
        {
            problems.Add($"it is named {name}, and {manifest.Id} {manifest.Version} is packaged as {expected}");
        }

        // A range that leaves out the contract this very checkout implements
        // is refused by the server the package ships beside.
        Range(manifest.SoloApiVersion, "soloApiVersion", package.ServerAssembly is not null, problems);
        Range(manifest.SoloClientVersion, "soloClientVersion", package.ClientAssembly is not null, problems);

        return problems;
    }

    private static void Range(string? declared, string field, bool present, List<string> problems)
    {
        // The loader has already required the range of a half that is there,
        // and refused one it cannot parse.
        if (present && VersionRange.TryParse(declared, out var range, out _) && !range.Includes(ContractVersion.Parsed))
        {
            problems.Add(
                $"its {field} is {range}, which leaves out the contract this build implements ({ContractVersion.Current})");
        }
    }
}
