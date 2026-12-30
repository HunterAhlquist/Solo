using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Solo.Api.Auth;
using Solo.Api.Services;
using Solo.Data;
using Solo.Extensions;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

public static class AvatarConstants
{
    public const string HttpClient = "avatar";
}

/// <summary>The access token a sign-in just got from the provider, for its UserInfo.</summary>
public sealed record ProviderPictureRequest(string AccessToken);

/// <summary>What became of a provider picture: updated, unchanged or unavailable, and why.</summary>
public sealed record ProviderPictureResult(string Outcome, string Detail);

[Route("api/users")]
[Authorize]
public sealed class UsersController : ApiControllerBase
{
    /// <summary>
    /// The provisioned profile of the signed-in user; the client's first call after
    /// sign-in. A valid token alone is not enough: an account that can reach nothing —
    /// no project membership and not super admin — is refused, which is the client's
    /// cue to sign the user back out. Pending invites have already been activated by
    /// provisioning when this runs, so an invited user's first sign-in still passes.
    /// </summary>
    [HttpGet("me")]
    public async Task<ActionResult<UserDto>> Me(
        [FromServices] CurrentUserAccessor currentUser,
        [FromServices] SoloDbContext db,
        CancellationToken ct)
    {
        if (currentUser.User is not { } user)
        {
            return Forbid();
        }

        var hasAnyAccess = currentUser.IsSuperAdmin ||
            await db.ProjectMembers.AsNoTracking().AnyAsync(m => m.UserId == user.Id, ct);
        return hasAnyAccess ? user.ToDto() : Forbid();
    }

    /// <summary>
    /// The signed-in user's work across every project: what the Your Tasks
    /// dashboard draws. No project in the route, so no project policy; the query
    /// scopes itself to the caller's memberships, as it does for extensions
    /// reading the same thing through <c>ISoloQuery.AssignedTasksAsync</c>.
    /// </summary>
    [HttpGet("me/tasks")]
    public async Task<ActionResult<AssignedTasksDto>> MyTasks(
        [FromServices] CurrentUserAccessor currentUser,
        [FromServices] SoloDbContext db,
        CancellationToken ct)
    {
        if (currentUser.User is not { } user)
        {
            return Forbid();
        }

        return await AssignedTasks.QueryAsync(db, user.Id, ct);
    }

    /// <summary>
    /// Proxies a user's SSO profile picture from our own origin. The client renders
    /// <c>&lt;img src="api/users/{id}/avatar"&gt;</c>, so the browser never touches the
    /// provider's CDN directly — which is what got it rate-limited (429) at board
    /// render volume. We fetch each picture once, cache the bytes, and serve them with
    /// a long cache header. Anonymous so a plain <c>&lt;img&gt;</c> resolves; the id is
    /// the only capability and a profile picture is not sensitive.
    /// </summary>
    [HttpGet("{id:guid}/avatar")]
    [AllowAnonymous]
    public async Task<IActionResult> Avatar(
        Guid id,
        [FromServices] SoloDbContext db,
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] IMemoryCache cache,
        CancellationToken ct)
    {
        var cacheKey = $"avatar:{id}";
        if (!cache.TryGetValue(cacheKey, out CachedAvatar? avatar))
        {
            avatar = await FetchAsync(id, db, httpClientFactory, ct);
            // Cache misses (no picture, or a failed fetch) too, briefly, so a broken
            // or missing avatar doesn't hammer the provider on every render.
            cache.Set(cacheKey, avatar,
                avatar is null ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(12));
        }

        if (avatar is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = SecurityHeaders.IsolationPolicy;
        return File(avatar.Bytes, avatar.ContentType);
    }

    private static async Task<CachedAvatar?> FetchAsync(
        Guid id, SoloDbContext db, IHttpClientFactory httpClientFactory, CancellationToken ct)
    {
        var url = await db.Users.AsNoTracking()
            .Where(u => u.Id == id).Select(u => u.AvatarUrl).FirstOrDefaultAsync(ct);

        // A picture kept here, from a provider that shows it only for a token (see ProviderPictures).
        if (ProviderPictures.StoredImageId(url) is { } imageId)
        {
            var image = await db.ImageAssets.AsNoTracking()
                .Where(a => a.Id == imageId).Select(a => new { a.Data, a.ContentType }).FirstOrDefaultAsync(ct);
            return image is not null && AvatarBytes.RasterTypes.Contains(image.ContentType)
                ? new CachedAvatar(image.Data, image.ContentType)
                : null;
        }

        // The URL comes from the trusted IdP token's picture claim, but stay strict:
        // https only, and only serve it back if it really is a raster image.
        if (string.IsNullOrEmpty(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        // A picture claim pointing at the instance's own network is refused at
        // the socket, by the handler this client is built with (see Program.cs).
        var picture = await AvatarBytes.FetchAsync(
            httpClientFactory.CreateClient(AvatarConstants.HttpClient), uri, bearer: null, ct);
        return picture is null ? null : new CachedAvatar(picture.Bytes, picture.ContentType);
    }

    /// <summary>
    /// Takes the signed-in person's picture from their provider's UserInfo, with the
    /// access token they signed in with: for a provider whose ID token has no
    /// <c>picture</c> — Microsoft Entra ID — which is how one comes to show at all.
    /// Called by the sign-in itself, right after it, and only with the ID token it
    /// just got: a Solo session has no provider account to read, and no token for one.
    /// </summary>
    [HttpPost("me/avatar/provider")]
    public async Task<IActionResult> ImportProviderPicture(
        [FromBody] ProviderPictureRequest request,
        [FromServices] CurrentUserAccessor currentUser,
        [FromServices] ProviderPictures pictures,
        CancellationToken ct)
    {
        if (currentUser.User is not { } user || !User.IsProviderSignIn())
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.AccessToken))
        {
            return BadRequest();
        }

        // Updated, unchanged, or nothing to be had: the sign-in goes on either way, and
        // the answer says which, for whoever wonders why a picture doesn't show.
        var result = await pictures.ImportAsync(User, user.Id, request.AccessToken, ct);
        return result.Outcome == ProviderPictures.Outcome.Refused
            ? Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "The provider didn't accept that token for this account", detail: result.Detail)
            : Ok(new ProviderPictureResult(result.Outcome.ToString().ToLowerInvariant(), result.Detail));
    }

    private sealed record CachedAvatar(byte[] Bytes, string ContentType);
}
