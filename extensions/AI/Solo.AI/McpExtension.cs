using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Solo.AI.Assistant;
using Solo.Extensibility;
using Solo.AI.Auth;
using Solo.AI.Auditing;
using Solo.AI.Data;
using Solo.AI.Protocol;
using Solo.AI.Rest;

namespace Solo.AI;

/// <summary>
/// The package's entry point — the one type the host looks for.
/// </summary>
/// <remarks>
/// Everything this feature needs is registered here: its own schema and
/// migrations, its own credential and the authentication that accepts it, and
/// the endpoints that serve MCP and manage tokens. Nothing about it exists in
/// core, so removing the package removes the feature and its attack surface
/// with it — the schema is then reported as data without a package and can be
/// purged from Admin settings.
/// </remarks>
public sealed class McpExtension : ISoloExtension
{
    public void ConfigureServices(IServiceCollection services, IExtensionContext context)
    {
        // The context pins its migrations history into the manifest's schema, so
        // the two disagreeing would put tables and history in different places.
        if (!string.Equals(context.Schema, McpDbContext.Schema, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"extension.json declares schema \"{context.Schema}\" but {nameof(McpDbContext)} " +
                $"is built for \"{McpDbContext.Schema}\".");
        }

        services.AddExtensionDbContext<McpDbContext>(context);
        services.AddScoped<ISoloAuditContributor, McpAuditContributor>();
        // Signing a user out everywhere in Admin settings revokes their token too.
        services.AddCredentialIssuer<McpCredentialIssuer>();

        // The credential. A scheme so the handler is a normal one, plus a
        // startup filter that runs it at the front of the pipeline — core
        // resolves the user from HttpContext.User before authorization, so a
        // principal produced any later would be invisible to every policy.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, McpTokenAuthenticationHandler>(
                McpAuthentication.Scheme, null);
        services.AddSingleton<IStartupFilter, McpAuthenticationStartupFilter>();
        // That position is ahead of core's rate limiter, so neither the lookup
        // nor the usage count may cost the database a statement per request.
        services.AddSingleton<McpTokenCache>();
        services.AddSingleton<McpUsageCounter>();
        services.AddHostedService<McpUsageFlusher>();

        services.AddHttpClient(SoloRestClient.HttpClientName, client =>
        {
            // Long enough for a board read on a cold connection, short enough
            // that a wedged call fails the tool instead of the conversation.
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Solo-MCP/1.0");
        })
        // These handlers are pooled and shared. One that kept cookies could send the session of one person
        // with the request of another; each request says for itself whose it is (see SoloRestClient).
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });

        services.AddScoped<SoloRestClient>();
        services.AddScoped<McpToolCatalog>();
        // Singleton: the guides are embedded resources, read once and identical
        // for every caller, unlike the tool catalog which closes over a
        // per-request REST client.
        services.AddSingleton<McpPromptCatalog>();
        // Singleton: it reads the host's routes once.
        services.AddSingleton<DesignDocsRoutes>();
        services.AddScoped<McpServer>();

        // The Assistant: the same tools, asked for by a model this instance has a key to.
        services.AddSingleton<AssistantKey>();
        services.AddSingleton<ModelClients>();
        services.AddSingleton<AssistantRuns>();
        services.AddScoped<ModelSight>();
        services.AddScoped<AssistantTools>();
        services.AddScoped<AssistantContext>();
        services.AddScoped<AssistantTurn>();
        services.AddHostedService<AssistantCleaner>();
    }
}
