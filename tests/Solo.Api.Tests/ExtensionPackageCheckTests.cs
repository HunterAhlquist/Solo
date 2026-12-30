using System.IO.Compression;
using System.Text;
using Solo.Extension.PackageCheck;
using Solo.Shared.Extensibility;
using Xunit;

namespace Solo.Api.Tests;

/// <summary>
/// The check CI runs on every packed extension before it can reach a release
/// (tests/Solo.Extension.PackageCheck). It asks the host's own code, so these
/// are not the loader's rules over again: they are the cases where a package
/// would be published and no server could take it, which is what the check is
/// there to stop.
/// </summary>
public sealed class ExtensionPackageCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solo-package-check-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void A_package_named_for_its_manifest_that_loads_is_one_a_server_could_install()
    {
        Assert.Empty(InstallableUpdate.Problems(Package("solo-roadmap-1.9.0.zip")));
        Assert.Empty(InstallableUpdate.Problems(Package("solo-roadmap-1.9.0-rc.2.zip", version: "1.9.0-rc.2")));
    }

    // Every one of these is a version the loader takes, so the package loads and
    // its own tests pass. The updater reads a feed entry's version with
    // SemanticVersion and offers nothing for one it cannot read.
    [Theory]
    [InlineData("kit-1.0")]
    [InlineData("1.0.0.0")]
    [InlineData("1.x")]
    [InlineData("release")]
    [InlineData("1.0-")]
    public void A_version_the_updater_cannot_read_is_a_problem_though_the_loader_takes_it(string version)
    {
        var problem = Assert.Single(InstallableUpdate.Problems(Package($"solo-roadmap-{version}.zip", version: version)));
        Assert.Contains("updater", problem);
        Assert.Contains(version, problem);
    }

    [Fact]
    public void A_package_under_another_name_than_its_manifests_is_a_problem()
    {
        var problem = Assert.Single(InstallableUpdate.Problems(Package("solo-design-docs-1.9.0.zip")));
        Assert.Contains("solo-roadmap-1.9.0.zip", problem);

        // Another version's name, and a name that differs only in case.
        Assert.Single(InstallableUpdate.Problems(Package("solo-roadmap-1.9.1.zip")));
        Assert.Single(InstallableUpdate.Problems(Package("Solo-Roadmap-1.9.0.zip")));
    }

    [Fact]
    public void A_range_that_leaves_out_this_builds_contract_is_a_problem()
    {
        var next = new Version(ContractVersion.Parsed.Major + 1, 0);
        var problem = Assert.Single(InstallableUpdate.Problems(Package("solo-roadmap-1.9.0.zip", api: $">={next}")));
        Assert.Contains("soloApiVersion", problem);
        Assert.Contains(ContractVersion.Current, problem);
    }

    [Theory]
    [InlineData("Roadmap", "1.9.0")]
    [InlineData("roadmap", "1..9")]
    public void What_the_loader_refuses_is_reported_as_the_loaders_refusal(string id, string version)
    {
        var problem = Assert.Single(InstallableUpdate.Problems(Package($"solo-{id}-{version}.zip", id, version)));
        Assert.StartsWith("the loader refuses it", problem);
    }

    [Fact]
    public void A_file_that_is_no_package_is_a_problem_and_not_an_exception()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "solo-roadmap-1.9.0.zip");
        File.WriteAllText(path, "not a zip");
        Assert.StartsWith("the loader refuses it", Assert.Single(InstallableUpdate.Problems(path)));

        // A manifest that names an assembly the package does not hold.
        var hollow = Path.Combine(_root, "hollow");
        Directory.CreateDirectory(hollow);
        var missing = Path.Combine(hollow, "solo-roadmap-1.9.0.zip");
        using (var archive = ZipFile.Open(missing, ZipArchiveMode.Create))
        {
            Write(archive, "extension.json", Manifest("roadmap", "1.9.0", ">=1.0 <2.0"));
        }

        Assert.StartsWith("the loader refuses it", Assert.Single(InstallableUpdate.Problems(missing)));
    }

    private string Package(
        string fileName, string id = "roadmap", string version = "1.9.0", string api = ">=1.0 <2.0")
    {
        // A folder of its own, so that two packages of one name can exist in a test.
        var folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(archive, "extension.json", Manifest(id, version, api));
        Write(archive, "server/Thing.dll", "MZ-ish"u8.ToArray());
        return path;
    }

    private static byte[] Manifest(string id, string version, string api) =>
        Encoding.UTF8.GetBytes($$"""
        {
          "id": "{{id}}",
          "name": "Roadmap",
          "version": "{{version}}",
          "soloApiVersion": "{{api}}",
          "server": "server/Thing.dll"
        }
        """);

    private static void Write(ZipArchive archive, string entryPath, byte[] bytes)
    {
        using var stream = archive.CreateEntry(entryPath).Open();
        stream.Write(bytes);
    }
}
