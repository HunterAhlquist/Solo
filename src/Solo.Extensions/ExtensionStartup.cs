using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Solo.Extensibility;

namespace Solo.Extensions;

/// <summary>Wires the extension system into the host, on both sides of <c>builder.Build()</c>.</summary>
public static class ExtensionStartup
{
    /// <summary>
    /// Discovers and activates extensions. Must run before <c>Build()</c>:
    /// application parts and MVC filters cannot be added afterwards, which is
    /// why extension loading is the first thing in Program.cs.
    /// </summary>
    public static ExtensionState AddSoloExtensions(this WebApplicationBuilder builder)
    {
        var options = new ExtensionOptions();
        builder.Configuration.GetSection(ExtensionOptions.Section).Bind(options);
        builder.Services.Configure<ExtensionOptions>(
            builder.Configuration.GetSection(ExtensionOptions.Section));

        // A logger factory before the host exists, so package failures land in
        // the startup log next to the migration rather than nowhere.
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddConsole());
        var connectionString = builder.Configuration.GetConnectionString("Default") ?? string.Empty;

        var state = ExtensionLoader.Load(builder.Services, options, connectionString, loggerFactory);

        builder.Services.AddSingleton(state);
        builder.Services.AddScoped<ExtensionAuditContributions>();
        builder.Services.AddScoped<ExtensionCredentialIssuers>();
        builder.Services.AddScoped<ExtensionAuditInterceptor>();
        builder.Services.AddSingleton<HookCatalog>();
        builder.Services.AddSingleton<LiveHandlerCatalog>();
        // Scoped, not singleton: handlers are scoped (they hold the extension's
        // own DbContext), so the publisher has to resolve them from the request
        // scope. As a singleton it would resolve from the root provider, which
        // the container refuses outright.
        builder.Services.AddScoped<IDomainEventPublisher, DomainEventPublisher>();
        builder.Services.AddScoped<ExtensionRegistry>();
        builder.Services.AddScoped<ISoloQuery, SoloQuery>();
        builder.Services.AddScoped<ExtensionCallerOverride>();
        builder.Services.AddSingleton<BackgroundTokens>();
        builder.Services.AddHttpClient(ExtensionBackground.HttpClientName);

        // Each extension gets a field store bound to its own id, so "you may
        // only touch your own key" is structural rather than a convention.
        foreach (var package in state.Packages)
        {
            var id = package.Id;
            builder.Services.AddKeyedScoped<IExtensionFieldStore>(id, (sp, _) =>
                new ExtensionFieldStore(sp.GetRequiredService<Solo.Data.SoloDbContext>(), id,
                    sp.GetService<IExtensionFieldNotifier>()));

            // The same for background work: the id it may act under is the one
            // it was registered with, not one it passes in. A singleton, so an
            // extension's hosted service can take it in its constructor.
            builder.Services.AddKeyedSingleton<ISoloBackground>(id, (sp, _) =>
                ActivatorUtilities.CreateInstance<ExtensionBackground>(sp, id));
        }

        var assemblyMap = state.Packages
            .Where(p => p.LoadedAssembly is not null)
            .ToDictionary(
                p => p.LoadedAssembly!.GetName().Name!,
                p => p.Id,
                StringComparer.Ordinal);

        builder.Services.Configure<MvcOptions>(mvc =>
        {
            mvc.Conventions.Add(new ExtensionRouteConvention(assemblyMap));
            mvc.Filters.Add<ExtensionGateFilter>();
            mvc.Filters.Add<ExtensionHookFilter>();
        });

        return state;
    }

    /// <summary>
    /// Registers each extension's controllers. Separate from
    /// <see cref="AddSoloExtensions"/> only because it needs the
    /// <see cref="IMvcBuilder"/> that <c>AddControllers()</c> returns.
    /// </summary>
    public static IMvcBuilder AddExtensionControllers(this IMvcBuilder mvc, ExtensionState state)
    {
        foreach (var package in state.Packages.Where(p => p.LoadedAssembly is not null))
        {
            mvc.AddApplicationPart(package.LoadedAssembly!);
        }

        return mvc;
    }

    /// <summary>
    /// Checks for downgrades, applies automatic migrations when enabled, and records
    /// the result even if the last package has been removed.
    /// </summary>
    public static async Task MigrateExtensionsAsync(this WebApplication app, ExtensionState state)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ExtensionStartup));
        await using var scope = app.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ExtensionRegistry>();

        var autoMigrate = app.Configuration.GetValue("Database:AutoMigrate", true);
        foreach (var registration in app.Services.GetServices<ExtensionDbContextRegistration>())
        {
            var package = state.Find(registration.ExtensionId);
            if (package is null || state.IsDisabled(registration.ExtensionId, out _))
            {
                continue;
            }

            var downgrade = await registry.CheckDowngradeAsync(package);
            if (downgrade is not null)
            {
                logger.LogError("Extension '{Id}' refused: {Reason}", package.Id, downgrade);
                state.Disable(package.Id, downgrade);
                continue;
            }

            if (!autoMigrate)
            {
                continue;
            }

            try
            {
                logger.LogInformation(
                    "Extension '{Id}': applying migrations to schema {Schema}.",
                    registration.ExtensionId, registration.Schema);

                var context = (DbContext)scope.ServiceProvider.GetRequiredService(registration.ContextType);
                // Avoid Npgsql's failed history-table probe on first install.
                await context.GetService<IHistoryRepository>().CreateIfNotExistsAsync();
                await context.Database.MigrateAsync();
                logger.LogInformation(
                    "Extension '{Id}' migrated into schema {Schema}.",
                    registration.ExtensionId, registration.Schema);
            }
            catch (Exception e)
            {
                logger.LogError(
                    e, "Extension '{Id}' migration failed; the extension is disabled.",
                    registration.ExtensionId);
                // The gate returns this reason to callers. Keep database details in the log.
                state.Disable(registration.ExtensionId, "Its database migration failed. Check the server logs.");
            }
        }

        await registry.ReconcileAsync(state);
    }
}
