using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Solo.Extensions;
using Solo.Shared.Extensibility;
using Xunit;

namespace Solo.Api.Tests;

/// <summary>
/// Whose copy of a library an extension runs with. The host's, for anything a
/// type could cross the boundary on — and its own for what the host never had,
/// even under a name that looks like the framework's.
/// </summary>
public sealed class ExtensionLoadContextTests
{
    [Theory]
    [InlineData("Private.Library")]
    // Named like the framework, and in no host: Microsoft.Extensions.AI is the real case.
    [InlineData("Microsoft.Extensions.NobodyHasThis")]
    [InlineData("System.NobodyHasThis")]
    public void A_library_the_host_does_not_have_comes_from_the_package(string name)
    {
        var context = Context((name, Library(name, "1.0.0.0")));

        var loaded = context.LoadFromAssemblyName(new AssemblyName($"{name}, Version=1.0.0.0"));

        Assert.Same(context, AssemblyLoadContext.GetLoadContext(loaded));
        Assert.Equal("Marker", Assert.Single(loaded.GetTypes()).Name);
    }

    [Theory]
    [InlineData("Microsoft.Extensions.Logging.Abstractions")]
    [InlineData("System.Text.Json")]
    [InlineData("Solo.Shared")]
    [InlineData("Solo.Extensibility")]
    public void A_library_the_host_has_comes_from_the_host(string name)
    {
        var context = Context((name, Library(name, "1.0.0.0")));

        var loaded = context.LoadFromAssemblyName(new AssemblyName(name));

        Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(loaded));
        Assert.DoesNotContain(loaded.GetTypes(), t => t.Name == "Marker");
    }

    /// <summary>
    /// Built against a newer version than the host has. The package's own copy
    /// would load, and its <c>ILogger</c> would then be a different type from
    /// the one the host hands it, so this has to stay an error.
    /// </summary>
    [Fact]
    public void A_newer_copy_of_what_the_host_has_is_refused_rather_than_loaded_beside_it()
    {
        AssertNeverTheirs("Microsoft.Extensions.Logging.Abstractions");
    }

    [Theory, InlineData("Solo.Shared"), InlineData("Solo.Extensibility")]
    public void The_contract_is_never_taken_from_a_package_however_new_its_copy(string name) => AssertNeverTheirs(name);

    /// <remarks>
    /// Asserted on where it came from and not on the error, which is the
    /// runtime's: "file not found" in a host, for a version too old exactly as
    /// for a file that isn't there. A test runner resolves by name and gives
    /// back the older one instead. Neither may be the package's.
    /// </remarks>
    private static void AssertNeverTheirs(string name)
    {
        var context = Context((name, Library(name, "99.0.0.0")));
        try
        {
            var loaded = context.LoadFromAssemblyName(new AssemblyName($"{name}, Version=99.0.0.0"));
            Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(loaded));
        }
        catch (IOException)
        {
            // Refused, as a host does.
        }

        Assert.Empty(context.Assemblies);
    }

    [Fact]
    public void Two_packages_keep_their_own_copies_apart()
    {
        const string name = "Microsoft.Extensions.NobodyHasThis";
        var first = Context((name, Library(name, "1.0.0.0"))).LoadFromAssemblyName(new AssemblyName(name));
        var second = Context((name, Library(name, "2.0.0.0"))).LoadFromAssemblyName(new AssemblyName(name));

        Assert.Equal(["1.0.0.0", "2.0.0.0"], [first.GetName().Version!.ToString(), second.GetName().Version!.ToString()]);
    }

    private static ExtensionLoadContext Context(params (string Name, byte[] Bytes)[] dependencies) =>
        new($"test-{Guid.NewGuid():N}", dependencies.ToDictionary(d => d.Name, d => d.Bytes));

    /// <summary>An assembly with one type in it, written as a compiler would write it.</summary>
    private static byte[] Library(string name, string version)
    {
        var builder = new PersistedAssemblyBuilder(
            new AssemblyName(name) { Version = Version.Parse(version) }, typeof(object).Assembly);
        builder.DefineDynamicModule(name).DefineType("Marker", TypeAttributes.Public).CreateType();
        using var bytes = new MemoryStream();
        builder.Save(bytes);
        return bytes.ToArray();
    }
}
