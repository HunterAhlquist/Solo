using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Solo.Extensions;
using Solo.Shared.Extensibility;
using Xunit;

namespace Solo.Api.Tests;

/// <summary>
/// Manifest validation and the zip hardening. These are not a sandbox — a
/// server extension runs in-process with the connection string — they are what
/// stops a malformed drop-in taking the instance down and what turns a failure
/// into a sentence naming the reason.
/// </summary>
public sealed class ExtensionPackageLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solo-ext-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void LoadsAValidPackage()
    {
        var path = Zip(("extension.json", Manifest()), ("server/Thing.dll", "MZ-ish"u8.ToArray()));

        var package = ExtensionPackageLoader.LoadZip(path);

        Assert.Equal("roadmap", package.Id);
        Assert.Equal("ext_roadmap", package.Manifest.Schema);
        Assert.NotNull(package.ServerAssembly);
    }

    [Fact]
    public void RejectsAPackageWithNoManifest()
    {
        var path = Zip(("server/Thing.dll", "MZ"u8.ToArray()));

        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("extension.json", error.Message);
    }

    [Theory]
    [InlineData("Roadmap")]
    [InlineData("road map")]
    [InlineData("road/map")]
    [InlineData("")]
    public void RejectsAnInvalidId(string id)
    {
        var path = Zip(("extension.json", Manifest(id: id)), ("server/Thing.dll", "MZ"u8.ToArray()));

        Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
    }

    /// <summary>
    /// The schema name reaches a CREATE SCHEMA and a DROP SCHEMA, so it is
    /// pinned to the extension's own id rather than trusted from the manifest —
    /// an extension cannot name a schema it does not own, and a purge can never
    /// be pointed at core's data.
    /// </summary>
    [Theory]
    [InlineData("public")]
    [InlineData("ext_something_else")]
    public void RejectsASchemaThatIsNotDerivedFromTheId(string schema)
    {
        var path = Zip(("extension.json", Manifest(schema: schema)), ("server/Thing.dll", "MZ"u8.ToArray()));

        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("ext_roadmap", error.Message);
    }

    [Fact]
    public void RejectsAnUnknownHookOperation()
    {
        var path = Zip(
            ("extension.json", Manifest(hooks: "\"task.explode\"")),
            ("server/Thing.dll", "MZ"u8.ToArray()));

        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("task.explode", error.Message);
    }

    [Fact]
    public void RejectsAnEntryThatEscapesThePackage()
    {
        var path = Path.Combine(_root, "evil.zip");
        Directory.CreateDirectory(_root);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write(archive, "extension.json", Manifest());
            Write(archive, "../../../etc/passwd", "pwned"u8.ToArray());
        }

        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("unsafe path", error.Message);
    }

    [Theory]
    [InlineData("/server/Thing.dll")]
    [InlineData(@"\server\Thing.dll")]
    [InlineData("server/Thing.dll\n")]
    [InlineData("server//thing.dll")]
    [InlineData("EXTENSION.JSON")]
    public void Rejects_absolute_unsafe_or_duplicate_paths(string entry)
    {
        var path = Zip(("extension.json", Manifest()), ("server/Thing.dll", [1]), (entry, [2]));
        Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
    }

    [Theory]
    [InlineData("//other.example/page")]
    [InlineData(@"/\other.example/page")]
    [InlineData("/\t/other.example/page")]
    public void Navigation_stays_on_the_client(string route)
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["nav"] = new JsonArray(new JsonObject { ["route"] = route, ["label"] = "Page" });
        var path = Zip(("extension.json", Encoding.UTF8.GetBytes(manifest.ToJsonString())), ("server/Thing.dll", [1]));
        Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
    }

    [Theory]
    [InlineData("name", 201)]
    [InlineData("schema", 64)]
    public void Oversized_registry_fields_are_rejected_at_load_time(string field, int length)
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest[field] = new string('a', length);
        var path = Zip(("extension.json", Encoding.UTF8.GetBytes(manifest.ToJsonString())), ("server/Thing.dll", [1]));
        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("registry limits", error.Message);
    }

    [Fact]
    public void Accepts_59_character_id_with_63_byte_schema()
    {
        var id = new string('a', 59);
        var schema = ExtensionPackageLoader.ExpectedSchema(id);
        Assert.Equal(63, schema.Length);

        var path = Zip(("extension.json", Manifest(id: id, schema: schema)), ("server/Thing.dll", "MZ"u8.ToArray()));
        var package = ExtensionPackageLoader.LoadZip(path);
        Assert.Equal(schema, package.Manifest.Schema);
    }

    [Fact]
    public void Rejects_60_character_id_whose_schema_exceeds_postgres_limit()
    {
        var id = new string('a', 60);
        var schema = ExtensionPackageLoader.ExpectedSchema(id);
        Assert.Equal(64, schema.Length);

        var path = Zip(("extension.json", Manifest(id: id, schema: schema)), ("server/Thing.dll", "MZ"u8.ToArray()));
        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("registry limits", error.Message);
    }

    [Fact]
    public void Rejects_a_trailing_newline_in_the_extension_id()
    {
        var path = Zip(("extension.json", Manifest(@"roadmap\n", @"ext_roadmap\n")), ("server/Thing.dll", [1]));
        Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
    }

    [Fact]
    public void Rejects_a_version_longer_than_32_characters_with_matching_limit_message()
    {
        var version = "1.2.3+" + new string('a', 27);
        Assert.Equal(33, version.Length);
        var path = Zip(("extension.json", Manifest(version: version)), ("server/Thing.dll", "MZ"u8.ToArray()));
        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("1-32 characters", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../1.0.0")]
    [InlineData("1.0.0/evil")]
    [InlineData("1.0..0")]
    [InlineData("1.0.0\n2.0.0")]
    public void RejectsAnInvalidVersion(string version)
    {
        var path = Zip(("extension.json", Manifest(version: version)), ("server/Thing.dll", "MZ"u8.ToArray()));
        Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
    }

    [Fact]
    public void RejectsACorruptZipArchive()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "corrupt.zip");
        File.WriteAllText(path, "not a zip file");
        Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
    }

    [Fact]
    public void RejectsAManifestNamingAnAssemblyThatIsNotInThePackage()
    {
        var path = Zip(("extension.json", Manifest()));

        var error = Assert.Throws<ExtensionPackageException>(() => ExtensionPackageLoader.LoadZip(path));
        Assert.Contains("not in the package", error.Message);
    }

    [Fact]
    public void ExpectedSchema_TurnsHyphensIntoUnderscores()
    {
        Assert.Equal("ext_my_thing", ExtensionPackageLoader.ExpectedSchema("my-thing"));
    }

    private static byte[] Manifest(
        string id = "roadmap", string? schema = "ext_roadmap", string hooks = "", string version = "1.0.0") =>
        Encoding.UTF8.GetBytes($$"""
        {
          "id": "{{id}}",
          "name": "Roadmap",
          "version": "{{version}}",
          "soloApiVersion": ">=1.0 <2.0",
          "server": "server/Thing.dll",
          "schema": "{{schema}}",
          "hooks": [{{hooks}}]
        }
        """);

    private string Zip(params (string Path, byte[] Bytes)[] entries)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryPath, bytes) in entries)
        {
            Write(archive, entryPath, bytes);
        }

        return path;
    }

    private static void Write(ZipArchive archive, string path, byte[] bytes)
    {
        using var stream = archive.CreateEntry(path).Open();
        stream.Write(bytes);
    }
}

public sealed class VersionRangeTests
{
    [Theory]
    [InlineData(">=1.0 <2.0", "1.0.0", true)]
    [InlineData(">=1.0 <2.0", "1.9.9", true)]
    [InlineData(">=1.0 <2.0", "2.0.0", false)]
    [InlineData(">=1.0 <2.0", "0.9.0", false)]
    [InlineData(">=1", "3.0.0", true)]
    [InlineData("<2", "1.0.0", true)]
    public void EvaluatesRanges(string range, string version, bool expected)
    {
        Assert.True(VersionRange.TryParse(range, out var parsed, out _));
        Assert.Equal(expected, parsed.Includes(Version.Parse(version)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.0")]
    [InlineData("~>1.0")]
    [InlineData(">=banana")]
    public void RejectsWhatItCannotUnderstand(string range)
    {
        // Never silently permissive: unparseable input is a load failure with
        // the reason, not an empty range that matches everything.
        Assert.False(VersionRange.TryParse(range, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}

/// <summary>
/// The contract package cannot reference Solo.Api, so it restates the policy
/// names. A drift between the two is invisible at compile time and shows up as
/// a 500 on every extension endpoint that authorizes — which is exactly how it
/// was found the first time.
/// </summary>
public sealed class ExtensionPolicyNamesTests
{
    [Fact]
    public void ContractPolicyNames_MatchCore()
    {
        Assert.Equal(Solo.Api.Auth.AuthConstants.ProjectReadPolicy, Solo.Extensibility.SoloPolicies.ProjectRead);
        Assert.Equal(Solo.Api.Auth.AuthConstants.ProjectWritePolicy, Solo.Extensibility.SoloPolicies.ProjectWrite);
        Assert.Equal(Solo.Api.Auth.AuthConstants.ProjectOwnerPolicy, Solo.Extensibility.SoloPolicies.ProjectOwner);
        Assert.Equal(Solo.Api.Auth.AuthConstants.SuperAdminPolicy, Solo.Extensibility.SoloPolicies.SuperAdmin);
    }

    [Fact]
    public void CoreCredentialNames_MatchCore()
    {
        Assert.Equal(Solo.Api.Auth.AuthConstants.OidcAuthenticationType, Solo.Extensions.CoreCredentials.ProviderSignIn);
        Assert.Equal(Solo.Api.Auth.AuthConstants.SessionScheme, Solo.Extensions.CoreCredentials.Session);
    }
}
