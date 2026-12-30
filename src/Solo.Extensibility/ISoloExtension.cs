using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Solo.Extensibility;

/// <summary>
/// Server-side entry point for an extension assembly (exactly one implementation per assembly).
/// Invoked before <c>builder.Build()</c>; throwing disables the extension without stopping the host.
/// </summary>
public interface ISoloExtension
{
    void ConfigureServices(IServiceCollection services, IExtensionContext context);
}

/// <summary>Host metadata and services provided to an extension at startup.</summary>
public interface IExtensionContext
{
    ExtensionManifest Manifest { get; }

    /// <summary>Manifest id used for route prefixing, schema naming, and logs.</summary>
    string Id { get; }

    /// <summary>
    /// Postgres schema owned by this extension, or null if none was declared.
    /// Required by <see cref="ExtensionServiceCollectionExtensions.AddExtensionDbContext{TContext}"/>.
    /// </summary>
    string? Schema { get; }

    /// <summary>Database connection string for the instance.</summary>
    string ConnectionString { get; }

    ILoggerFactory LoggerFactory { get; }
}
