using System.ComponentModel.DataAnnotations;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Solo.Api.Auth;
using Solo.Api.Services;
using Solo.Data;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

/// <summary>
/// Browser sign-in for desktop and native apps using PKCE and a one-time authorization code.
/// </summary>
[Route("api/auth/desktop")]
public sealed partial class DesktopAuthController(
    DesktopSignInFlows flows,
    IConfiguration config,
    ILogger<DesktopAuthController> logger) : ApiControllerBase
{
    private bool RedirectEnabled => config.GetValue<bool>("Auth:DesktopRedirect");

    /// <summary>Returns whether <c>/desktop-auth</c> uses redirect mode or popup mode.</summary>
    [HttpGet("options")]
    [AllowAnonymous]
    public ActionResult<DesktopAuthOptions> Options() => new DesktopAuthOptions(RedirectEnabled);

    [HttpPost("start")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public ActionResult<DesktopAuthFlowDto> Start([FromBody] DesktopAuthStartRequest request) =>
        StartFlow(request.Description, request.CodeChallenge, request.LoopbackPort);

    /// <summary>Starts a sign-in flow returning to <see cref="DesktopSignInFlows.AppCallbackUri"/>.</summary>
    [HttpPost("start-app")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public ActionResult<DesktopAuthFlowDto> StartApp([FromBody] AppAuthStartRequest request) =>
        StartFlow(request.Description, request.CodeChallenge, loopbackPort: null);

    private ActionResult<DesktopAuthFlowDto> StartFlow(string? description, string codeChallenge, int? loopbackPort)
    {
        // UseForwardedHeaders has already resolved the real client IP from trusted proxies.
        var clientKey = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (flows.Start(description, codeChallenge, loopbackPort, clientKey) is not { } flow)
        {
            return Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many pending sign-ins",
                detail: "Try again in a few minutes.");
        }

        return flow;
    }

    /// <summary>Serves the sign-in page for an active flow.</summary>
    [HttpGet("/desktop-auth")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public IActionResult SignInPage([FromQuery] string? state)
    {
        if (!flows.IsPending(state))
        {
            logger.LogInformation("Desktop sign-in page asked for an unknown, expired or finished flow.");
            return NotFound("This sign-in link has expired. Start again from the Solo app.");
        }

        logger.LogInformation("Desktop sign-in page served.");
        Response.Headers.CacheControl = "no-store";
        return File("desktop-auth.html", "text/html; charset=utf-8");
    }

    /// <summary>Receives the provider redirect POST and returns the sign-in page with validated meta tags.</summary>
    [HttpPost("/desktop-auth")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> RedirectReturn(
        [FromForm(Name = "id_token")] string? idToken,
        [FromForm] string? state,
        [FromForm] string? error,
        [FromServices] IWebHostEnvironment env,
        CancellationToken ct)
    {
        if (!RedirectEnabled)
        {
            logger.LogWarning("Desktop sign-in redirect refused: redirect mode is off.");
            return NotFound("Start sign-in again from the Solo app.");
        }

        if (error is not null && ErrorCodeShape().IsMatch(error))
        {
            // Cancelled on Google's page, or refused there. The code itself
            // is posted by the browser, so it goes to the page, not the log.
            logger.LogInformation("Desktop sign-in returned from Google with an error.");
            return await ServePageAsync(env, ct, ("solo-error", error));
        }

        if (idToken is null || !JwtShape().IsMatch(idToken) || state is null || !StateShape().IsMatch(state))
        {
            logger.LogWarning("Desktop sign-in redirect refused: no token or state came back.");
            return NotFound("Start sign-in again from the Solo app.");
        }

        logger.LogInformation("Desktop sign-in returned from Google's redirect.");
        return await ServePageAsync(env, ct, ("solo-credential", idToken), ("solo-state", state));
    }

    // The sign-in page with values for its script in meta tags: the CSP
    // allows no inline script.
    private async Task<IActionResult> ServePageAsync(
        IWebHostEnvironment env, CancellationToken ct, params (string Name, string Value)[] values)
    {
        var file = env.WebRootFileProvider.GetFileInfo("desktop-auth.html");
        string page;
        await using (var stream = file.CreateReadStream())
        using (var reader = new StreamReader(stream))
        {
            page = await reader.ReadToEndAsync(ct);
        }

        var tags = string.Concat(values.Select(v =>
            "<meta name=\"" + v.Name + "\" content=\"" + HtmlEncoder.Default.Encode(v.Value) + "\" />\n"));
        page = page.Replace("</head>", tags + "</head>", StringComparison.Ordinal);

        Response.Headers.CacheControl = "no-store";
        return Content(page, "text/html; charset=utf-8");
    }

    // Three base64url segments: anything else is not an ID token.
    [GeneratedRegex(@"^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$")]
    private static partial Regex JwtShape();

    // A flow's state as DesktopSignInFlows mints it, with room to spare.
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex StateShape();

    // An OAuth error code such as access_denied.
    [GeneratedRegex(@"^[a-z_]{1,64}$")]
    private static partial Regex ErrorCodeShape();

    /// <summary>Completes an active sign-in flow using a provider bearer token matching the flow state nonce.</summary>
    [HttpPost("complete")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public ActionResult<DesktopAuthCompletionDto> Complete(
        [FromBody] DesktopAuthCompleteRequest request,
        [FromServices] CurrentUserAccessor currentUser)
    {
        // Only a provider-issued credential proves the user is still who they
        // say they are; nothing Solo or an extension issued may buy a session
        // (see CredentialKind).
        if (!User.IsProviderSignIn())
        {
            return Forbid();
        }

        if (currentUser.User is not { } user)
        {
            return Forbid();
        }

        // The sign-in page asks Google to put the flow's state in the ID
        // token's nonce. A credential issued for any other sign-in — another
        // person's, posted into the redirect endpoint — cannot finish this one.
        if (User.FindFirst("nonce")?.Value != request.State)
        {
            logger.LogWarning("Desktop sign-in refused: the credential was issued for another flow.");
            return Forbid();
        }

        if (!flows.TryComplete(request.State, user.Id, out var completion))
        {
            logger.LogInformation("Desktop sign-in completion for an unknown, expired or finished flow.");
            return NotFound();
        }

        logger.LogInformation("Desktop sign-in completed for user {UserId}.", user.Id);
        return completion!;
    }

    [HttpPost("redeem")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<ActionResult<SessionDto>> Redeem(
        [FromBody] DesktopAuthRedeemRequest request,
        [FromServices] SoloDbContext db,
        [FromServices] IConfiguration config,
        CancellationToken ct)
    {
        if (!flows.TryRedeem(
                request.State,
                request.AuthorizationCode,
                request.CodeVerifier,
                out var userId,
                out var description))
        {
            return NotFound();
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            // Deprovisioned between browser completion and code redemption.
            return NotFound();
        }

        var (session, token) = AuthSessionMinter.Mint(user.Id, description, config);
        db.AuthSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return new SessionDto(token, session.ExpiresAt, user.ToDto());
    }
}

/// <summary>How <c>/desktop-auth</c> runs Google's button: in a popup, or by redirect.</summary>
public sealed record DesktopAuthOptions(bool Redirect);

/// <summary>
/// Opens the iPad app's sign-in. Only the app's native code sends it, so it
/// lives here rather than in Solo.Shared, where any change moves the published
/// extension contract.
/// </summary>
public sealed class AppAuthStartRequest
{
    [StringLength(200)]
    public string? Description { get; init; }

    [Required, StringLength(43, MinimumLength = 43)]
    [RegularExpression("^[A-Za-z0-9_-]+$")]
    public required string CodeChallenge { get; init; }
}
