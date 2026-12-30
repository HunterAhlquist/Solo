using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Solo.Api;
using Solo.Api.Auth;
using Solo.Api.Controllers;
using Solo.Api.Email;
using Solo.Api.Files;
using Solo.Api.Realtime;
using Solo.Api.Services;
using Solo.Api.Theming;
using Solo.Api.Updates;
using Solo.Data;
using Solo.Data.Auditing;
using Solo.Data.Domain;
using Solo.Data.Entities;
using Solo.Extensibility;
using Solo.Extensions;
using Solo.Shared.Extensibility;
using Solo.Shared.Hubs;

var builder = WebApplication.CreateBuilder(args);

// The first line of the startup log says which build this is, so "did the new
// image actually start?" is answered by the log alone. Its own logger because
// the host's doesn't exist yet, the same way extension loading logs below.
using (var startupLogging = LoggerFactory.Create(logging => logging.AddConsole()))
{
    startupLogging.CreateLogger("Solo.Api").LogInformation(
        "Solo server {Version}, extension contract {Contract}.", SoloVersion.Server, ContractVersion.Current);
}

// ---------------------------------------------------------------------------
// Extensions. First, because MVC application parts and filters cannot be added
// after Build(): an extension's controllers and hooks have to be registered
// before the container is built. Nothing here throws — a package that fails to
// load is recorded and skipped, and the instance starts without it, the same
// way a bad theme package is reported rather than fatal.
// ---------------------------------------------------------------------------
var extensions = builder.AddSoloExtensions();

// ---------------------------------------------------------------------------
// Persistence
// ---------------------------------------------------------------------------
builder.Services.AddScoped<CurrentUserAccessor>();
builder.Services.AddScoped<ICurrentUserProvider>(sp => sp.GetRequiredService<CurrentUserAccessor>());
builder.Services.AddScoped<AuditSaveChangesInterceptor>();
builder.Services.AddDbContext<SoloDbContext>((sp, options) =>
{
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default"));
    options.AddInterceptors(sp.GetRequiredService<AuditSaveChangesInterceptor>(),
        sp.GetRequiredService<ExtensionAuditInterceptor>());
});

// ---------------------------------------------------------------------------
// Authentication. The default "Bearer" scheme validates OIDC ID tokens, but
// forwards solo_ tokens to the session scheme — long-lived sessions minted by
// POST api/auth/sessions for clients that can't renew provider tokens
// silently (the desktop app) — and hub tickets and extensions' background
// tokens to theirs. Plus the setup-only static-credential scheme used until
// first-run handoff.
// ---------------------------------------------------------------------------
var authority = builder.Configuration["Auth:Authority"];
var clientId = builder.Configuration["Auth:ClientId"];

var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = AuthConstants.BearerScheme;
});
authBuilder.AddScheme<AuthenticationSchemeOptions, SetupAuthenticationHandler>(
    AuthConstants.SetupScheme, null);
authBuilder.AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(
    AuthConstants.SessionScheme, null);
authBuilder.AddScheme<AuthenticationSchemeOptions, HubTicketAuthenticationHandler>(
    AuthConstants.HubTicketScheme, null);
// Extensions' background work, calling back in as a user who granted it.
// Forwarded to like sessions; never super admin (see CurrentUserAccessor).
authBuilder.AddScheme<AuthenticationSchemeOptions, BackgroundAuthenticationHandler>(
    AuthConstants.BackgroundScheme, null);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HubTickets>();
// What an app hands the web client it hosts, in place of its own session.
builder.Services.AddSingleton<HostedSessions>();
if (!string.IsNullOrEmpty(authority))
{
    authBuilder.AddJwtBearer(AuthConstants.BearerScheme, options =>
    {
        options.Authority = authority;
        options.MapInboundClaims = false;
        options.TokenValidationParameters.ValidAudience = clientId;
        options.TokenValidationParameters.NameClaimType = "name";
        // Marks a provider sign-in as such, for the endpoints that mint Solo
        // credentials and must accept nothing else (see CredentialKind).
        options.TokenValidationParameters.AuthenticationType = AuthConstants.OidcAuthenticationType;
        // Sessions and hub tickets are Solo's, not JWTs — hand them to their schemes.
        options.ForwardDefaultSelector = BearerForwarding.Select;
        // No OnMessageReceived reading access_token off the hub URL: an ID
        // token there lands in proxy access logs. The hub URL carries a ticket.
    });
}

// The CSP completes itself from the provider's discovery document, read
// through the bearer scheme's configuration manager (see ContentSecurityPolicies).
builder.Services.AddSingleton(services => new ContentSecurityPolicies(
    builder.Configuration["Auth:Provider"],
    authority,
    string.IsNullOrEmpty(authority)
        ? null
        : ct => services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(AuthConstants.BearerScheme).ConfigurationManager!.GetConfigurationAsync(ct),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ILogger<ContentSecurityPolicies>>()));

builder.Services.AddSingleton<SetupAccount>();
builder.Services.AddScoped<UserProvisioningService>();
// A profile picture the ID token doesn't carry, from the provider's UserInfo (see ProviderPictures).
builder.Services.AddSingleton(services => new ProviderDiscovery(string.IsNullOrEmpty(authority)
    ? null
    : async ct => (await services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
        .Get(AuthConstants.BearerScheme).ConfigurationManager!.GetConfigurationAsync(ct)).UserInfoEndpoint));
builder.Services.AddScoped<ProviderPictures>();
// Desktop shell browser sign-in: pending PKCE loopback flows (see DesktopAuthController).
builder.Services.AddSingleton<DesktopSignInFlows>();
builder.Services.AddScoped<SoloDbContextRoleLookup>();
builder.Services.AddScoped<IExtensionCallerAccessor, ExtensionCallerAccessor>();
builder.Services.AddScoped<IAuthorizationHandler, ProjectAccessHandler>();
builder.Services.AddScoped<IAuthorizationHandler, SuperAdminHandler>();
builder.Services.AddScoped<IAuthorizationHandler, SoloUserHandler>();
// "Signed in" means a provisioned Solo user, not a valid token: any Google
// account can get one of those from the sign-in page (see SoloUserRequirement).
// It has to be both policies. A bare [Authorize] uses the default, and an
// endpoint with no attribute at all uses the fallback — setting only one left
// the other open to identities nobody invited. CurrentUserMiddleware runs
// before UseAuthorization, so the user is resolved by the time this is checked.
var soloUser = new AuthorizationPolicyBuilder()
    .RequireAuthenticatedUser()
    .AddRequirements(new SoloUserRequirement())
    .Build();
builder.Services.AddAuthorizationBuilder()
    .SetDefaultPolicy(soloUser)
    // Endpoints carrying no authorization metadata of their own fail closed
    // instead of shipping as an anonymous hole. The handful of genuinely public
    // endpoints say so with [AllowAnonymous], which still wins over this.
    .SetFallbackPolicy(soloUser)
    .AddPolicy(AuthConstants.SetupPolicy, p => p
        .AddAuthenticationSchemes(AuthConstants.SetupScheme)
        .RequireRole(AuthConstants.SetupAdminRole))
    .AddPolicy(AuthConstants.SuperAdminPolicy, p => p
        .RequireAuthenticatedUser()
        .AddRequirements(new SuperAdminRequirement()))
    .AddPolicy(AuthConstants.ProjectReadPolicy, p => p
        .RequireAuthenticatedUser()
        .AddRequirements(new ProjectAccessRequirement(ProjectAccessLevel.Read)))
    .AddPolicy(AuthConstants.ProjectWritePolicy, p => p
        .RequireAuthenticatedUser()
        .AddRequirements(new ProjectAccessRequirement(ProjectAccessLevel.Write)))
    .AddPolicy(AuthConstants.ProjectOwnerPolicy, p => p
        .RequireAuthenticatedUser()
        .AddRequirements(new ProjectAccessRequirement(ProjectAccessLevel.Owner)));

// ---------------------------------------------------------------------------
// Web stack
// ---------------------------------------------------------------------------
builder.Services.AddControllers()
    .AddExtensionControllers(extensions)
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddSignalR().AddHubOptions<BoardHub>(options => options.MaximumReceiveMessageSize = 64 * 1024);
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();

// Themes: built-ins from the image plus whatever is in the themes volume, read
// once into memory at startup (see ThemeCatalog) and re-read on admin request.
builder.Services.Configure<ThemeOptions>(builder.Configuration.GetSection(ThemeOptions.Section));
builder.Services.AddSingleton<ThemeCatalog>();
// Server-side avatar fetch: SSO picture CDNs (Google) rate-limit direct browser
// hotlinking at board-render volume (429), so the API fetches each avatar once and
// caches it, and the browser only ever loads from our own origin.
builder.Services.AddHttpClient(AvatarConstants.HttpClient, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    // Only UserInfo is buffered. Pictures stream under AvatarBytes' separate limit.
    client.MaxResponseContentBufferSize = 256 * 1024;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Solo-Avatar-Proxy/1.0");
})
    // The picture claim out of an OIDC token is a URL the server did not choose,
    // so it only ever connects to a public address. See PublicOnlyHttpHandler
    // for why the guard is on the socket and not on the URL.
    .ConfigurePrimaryHttpMessageHandler(PublicOnlyHttpHandler.Create);

// Update checks: the release manifest of this repository's newest release, plus
// the feed any third-party extension names in its own manifest. Same handler as
// the avatar proxy, and for the same reason — an extension author chooses one of
// those URLs. Disabled entirely by Updates__Enabled=false.
builder.Services.Configure<UpdateOptions>(builder.Configuration.GetSection(UpdateOptions.Section));
builder.Services.AddHttpClient(UpdateOptions.HttpClient, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Solo-Update-Check/1.0");
})
    .ConfigurePrimaryHttpMessageHandler(PublicOnlyHttpHandler.Create);
builder.Services.AddSingleton<ReleaseFeedClient>();
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddSingleton<ExtensionUpdateInstaller>();
builder.Services.AddSingleton<UpdateActivity>();
builder.Services.AddSingleton<PresenceRegistry>();
builder.Services.AddSingleton<TopicRegistry>();
builder.Services.AddSingleton<LiveMessageLimits>();
builder.Services.AddSingleton<SessionConnections>();
builder.Services.AddScoped<LiveAccess>();
builder.Services.AddScoped<IBoardNotifier, BoardNotifier>();
builder.Services.AddScoped<Solo.Extensibility.ISoloLiveUpdates, LiveUpdates>();
builder.Services.AddScoped<IExtensionFieldNotifier, ExtensionFieldNotifier>();
builder.Services.AddHostedService<AuditRetentionService>();
// Files extensions keep outside the database. Off until Files:Directory names a volume.
builder.Services.Configure<FileStorageOptions>(builder.Configuration.GetSection(FileStorageOptions.Section));
builder.Services.AddSingleton<FileStore>();
builder.Services.AddSingleton<FileTickets>();
builder.Services.AddScoped<FileReferences>();
builder.Services.AddSingleton<FileSweepService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FileSweepService>());
foreach (var package in extensions.Packages)
{
    // Bound to the extension's own id, as its field store is (AddSoloExtensions).
    var id = package.Id;
    builder.Services.AddKeyedScoped<ISoloFiles>(id, (sp, _) =>
        ActivatorUtilities.CreateInstance<ExtensionFiles>(sp, id));
}
builder.Services.AddDataProtection().SetApplicationName("Solo");
builder.Services.AddOptions<KeyManagementOptions>()
    .Configure<IServiceScopeFactory>((options, scopes) => options.XmlRepository = new DbXmlRepository(scopes));
builder.Services.AddSingleton<SmtpPassword>();
builder.Services.AddSingleton<IEmailTransport, MailKitTransport>();
builder.Services.AddSingleton<EmailOutbox>();
builder.Services.AddSingleton<EmailSender>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EmailSender>());
builder.Services.AddSingleton<DigestService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DigestService>());
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton<DeadlineReminderService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeadlineReminderService>());
builder.Services.AddHealthChecks().AddDbContextCheck<SoloDbContext>();

// ---------------------------------------------------------------------------
// Rate limiting. Production sits behind Nginx Proxy Manager, so per-IP
// partitions need X-Forwarded-For applied first. Limits are config-overridable
// mainly so tests can tighten them.
//
// X-Forwarded-For is only honoured from a peer we expect to be a reverse proxy:
// loopback, or a private/link-local address (the container network the proxy
// and the app share). A caller that reaches the app from a public address gets
// its header ignored and is metered on the connection address instead —
// otherwise anyone on the internet could rotate the header and hand themselves
// an unlimited number of rate-limit partitions, which is the difference between
// "10 setup-password guesses a minute" and "as many as you like". Deployments
// whose proxy sits on a public address can name it in
// ForwardedHeaders:KnownProxies (comma-separated).
// ---------------------------------------------------------------------------
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var network in TrustedProxies.Networks)
    {
        options.KnownIPNetworks.Add(network);
    }

    foreach (var proxy in TrustedProxies.Configured(builder.Configuration))
    {
        options.KnownProxies.Add(proxy);
    }

    // Chains longer than one hop (proxy in front of a tunnel) need this raised
    // to match, or the near end of the chain is all that's read.
    options.ForwardLimit = builder.Configuration.GetValue("ForwardedHeaders:ForwardLimit", 1);
});
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.OnRejected = (context, _) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        return ValueTask.CompletedTask;
    };

    // Everything under /api shares one generous bucket per caller — enough for
    // a board render's burst of avatar/image loads, but a runaway client gets
    // cut off. The rest of the host is exempt: the WASM client pulls dozens of
    // framework files per cold load, the SignalR hub holds one long-lived
    // connection, and /healthz answers infrastructure probes.
    var apiBurst = builder.Configuration.GetValue("RateLimiting:Api:Burst", 300);
    var apiTokensPerPeriod = builder.Configuration.GetValue("RateLimiting:Api:TokensPerPeriod", 100);
    var apiPeriod = TimeSpan.FromSeconds(builder.Configuration.GetValue("RateLimiting:Api:PeriodSeconds", 10));
    limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/api")
            ? RateLimitPartition.GetTokenBucketLimiter(RateLimitPartitions.Client(context),
                _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = apiBurst,
                    TokensPerPeriod = apiTokensPerPeriod,
                    ReplenishmentPeriod = apiPeriod,
                    QueueLimit = 0,
                })
            : RateLimitPartition.GetNoLimiter("exempt"));

    var authPermits = builder.Configuration.GetValue("RateLimiting:Auth:PermitLimit", 10);
    var authWindow = TimeSpan.FromSeconds(builder.Configuration.GetValue("RateLimiting:Auth:WindowSeconds", 60));
    limiter.AddPolicy(RateLimitPolicies.Auth, context =>
        RateLimitPartition.GetFixedWindowLimiter(RateLimitPartitions.Ip(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = authPermits,
                Window = authWindow,
                QueueLimit = 0,
            }));

    var invitePermits = builder.Configuration.GetValue("RateLimiting:Invites:PermitLimit", 60);
    var inviteWindow = TimeSpan.FromSeconds(builder.Configuration.GetValue("RateLimiting:Invites:WindowSeconds", 3600));
    limiter.AddPolicy(RateLimitPolicies.Invites, context =>
        RateLimitPartition.GetFixedWindowLimiter(RateLimitPartitions.Client(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = invitePermits,
                Window = inviteWindow,
                QueueLimit = 0,
            }));

});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseSoloSecurityHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();

// Code-first migrations applied automatically on startup — acceptable for the
// single-instance, small-team target. Also guarantees the settings row exists.
if (app.Configuration.GetValue("Database:AutoMigrate", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<SoloDbContext>();
    await db.Database.MigrateAsync();
    if (!await db.InstanceSettings.AnyAsync(s => s.Id == InstanceSettings.SingletonId))
    {
        db.InstanceSettings.Add(new InstanceSettings());
        await db.SaveChangesAsync();
    }

    // A setup account with a guessable password refuses to exist (see
    // SetupAccount). Say so here, where an operator looks when the wizard turns
    // them away, but only while setup is pending: afterwards the account is dead
    // whatever its password, and an error on every restart would be noise.
    if (app.Services.GetRequiredService<SetupAccount>().DisabledReason is { } setupDisabled
        && !await db.InstanceSettings.AnyAsync(s => s.Id == InstanceSettings.SingletonId && s.SetupCompleted))
    {
        app.Logger.LogError(
            "The first-run setup account is disabled, so this instance can't be set up yet. {Reason}",
            setupDisabled);
    }
}

// Extension schemas, after core's and gated on the same AutoMigrate flag. A
// failure here disables only its own extension: its routes and hooks were
// registered before Build(), so without this it would serve requests against
// tables that do not exist. Also reconciles the registry, which is what lets an
// extension whose package has been deleted still be named — and its surviving
// data offered for purge — rather than becoming an orphan schema.
await app.MigrateExtensionsAsync(extensions);

// File storage checks that its folder is this instance's before anything uses it.
// Like a theme that can't be read, a folder that can't be used is reported and
// the instance runs without it.
if (app.Services.GetRequiredService<FileStore>() is { IsConfigured: true } files)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<SoloDbContext>();
    try
    {
        var settings = await db.InstanceSettings.SingleAsync(s => s.Id == InstanceSettings.SingletonId);
        await files.StartAsync(settings.FileStorageId, async id =>
        {
            settings.FileStorageId = id;
            await db.SaveChangesAsync();
        });
    }
    catch (Exception e)
    {
        // Migrations run by hand and not run yet, most likely. The store stays unavailable.
        app.Logger.LogError(e, "File storage could not start.");
    }
}

// Build the theme catalog now rather than on whichever request first asks for a
// theme. It reads the filesystem, so anything wrong with the themes volume
// belongs in the startup log next to the migration, where an operator looks —
// not in the middle of an unrelated request. Rescan() handles its own failures.
app.Services.GetRequiredService<ThemeCatalog>();

// Serves the Blazor WASM client: framework files (_framework/*) first, then the
// client's own wwwroot assets, with index.html as the SPA fallback below.
app.UseBlazorFrameworkFiles();
var revalidatedFiles = new StaticFileOptions
{
    // index.html, css/app.css and js/solo-interop.js carry no fingerprint, and
    // ASP.NET sends them with an ETag but no Cache-Control — which lets a browser
    // serve a stale copy without revalidating. "no-cache" still allows caching;
    // it just requires an If-None-Match round trip, which the ETag answers with a
    // 304. (_framework/* is fingerprinted and handled by UseBlazorFrameworkFiles.)
    OnPrepareResponse = context =>
        context.Context.Response.Headers.CacheControl = "no-cache",
};
app.UseStaticFiles(revalidatedFiles);

app.UseAuthentication();
// After authentication so authenticated callers are metered per user, before
// CurrentUserMiddleware so a throttled request never costs a database lookup.
app.UseRateLimiter();
app.UseMiddleware<CurrentUserMiddleware>();
app.UseAuthorization();

app.MapControllers();
app.MapHub<BoardHub>(BoardHubConstants.Path);
app.MapHealthChecks("/healthz").AllowAnonymous();
// Whether this process is serving: true once startup has finished, and 503
// false while it installs extension updates (see UpdateActivity) and from the
// moment it begins to stop. The client polls it while the instance restarts
// after an extension update, and reloads on the first true. Kestrel only
// listens once the migrations and extension loading above are done, so an
// answer at all means startup is over; the rest is what keeps the process on
// its way out from passing for the one coming back.
// Deliberately not /healthz, which queries the database on every call, and
// under /api so the desktop shell proxies it to the instance.
app.MapGet("/api/ready", (IHostApplicationLifetime lifetime, UpdateActivity updates, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return lifetime.ApplicationStarted.IsCancellationRequested
           && !lifetime.ApplicationStopping.IsCancellationRequested
           && !updates.Active
        ? Results.Ok(true)
        : Results.Json(false, statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();
// An unknown route under the API namespace is a 404, not the SPA shell: a
// client calling a route that doesn't exist should get JSON it can read, not a
// 200 of index.html that masks the mistake. This is more specific than the SPA
// fallback below, so it wins for /api paths; the rest still boot the client.
// Anonymous so a genuinely-missing route answers 404 rather than the fallback
// policy's 401 — real endpoints match first and keep enforcing their own auth.
app.MapFallback("/api/{**_}", () => Results.Problem(statusCode: StatusCodes.Status404NotFound))
    .AllowAnonymous();
// The SPA shell itself is public — the client boots, then authenticates. With
// the same options as the static files: this is how /, /signin and every other
// client route reach index.html, and a heuristically cached copy names the
// previous release's client files, so a browser kept booting the old app after
// an update.
app.MapFallbackToFile("index.html", revalidatedFiles).AllowAnonymous();

app.Run();

/// <summary>Exposed for WebApplicationFactory-based integration tests.</summary>
public partial class Program;
