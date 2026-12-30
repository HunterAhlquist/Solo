using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Solo.Api.Controllers;
using Solo.Api.Services;
using Solo.Data;
using Solo.Data.Entities;

namespace Solo.Api.Auth;

/// <summary>Where the provider's UserInfo endpoint is, from its discovery document.</summary>
/// <remarks>A seam of its own so that a test can name a stand-in provider.</remarks>
public class ProviderDiscovery(Func<CancellationToken, Task<string?>>? userInfoEndpoint)
{
    public virtual Task<string?> UserInfoEndpointAsync(CancellationToken ct) =>
        userInfoEndpoint?.Invoke(ct) ?? Task.FromResult<string?>(null);
}

/// <summary>
/// A profile picture the ID token didn't carry, read the standard way: the
/// <c>picture</c> claim from the provider's UserInfo endpoint.
/// </summary>
/// <remarks>
/// <para>Google puts <c>picture</c> in the ID token, and provisioning takes it
/// from there. Microsoft Entra ID doesn't: its picture is only in UserInfo, and
/// it is a Microsoft Graph address (<c>me/photo/$value</c>) that answers no one
/// without a bearer token. So the client hands over the access token it signed
/// in with, once, and the picture is fetched and kept here — served from this
/// origin like any other avatar, so no token is needed again to show it, and
/// none is stored.</para>
///
/// <para>The token goes to the UserInfo endpoint, and to the picture only when
/// the picture is on UserInfo's own host: the provider's, as Graph is for
/// Entra. A picture anywhere else is a plain address, kept as the ID token's
/// would be and fetched without a credential by the avatar proxy. UserInfo's
/// <c>sub</c> has to be the signed-in one, as the OIDC spec requires of a
/// client: a token for some other account is not this person's picture.</para>
/// </remarks>
public sealed class ProviderPictures(
    ProviderDiscovery discovery,
    IHttpClientFactory httpClientFactory,
    SoloDbContext db,
    IMemoryCache cache,
    ILogger<ProviderPictures> logger)
{
    private const int MaxUserInfoBytes = 256 * 1024;

    /// <summary>
    /// What <see cref="User.AvatarUrl"/> holds for a picture kept here: the
    /// image's id behind this prefix. Every client reads the column only as
    /// "has a picture" and loads <c>api/users/{id}/avatar</c>, which serves it.
    /// </summary>
    public const string StoredPrefix = "image:";

    public enum Outcome { Updated, Unchanged, Refused, Unavailable }

    /// <summary>
    /// What happened, and at which step: the provider's answer as a status and an error
    /// code, never anything of the token or the picture. A picture that doesn't show is
    /// otherwise a silence, and an operator can read this in the sign-in's network log.
    /// </summary>
    public sealed record Result(Outcome Outcome, string Detail);

    public static Guid? StoredImageId(string? avatarUrl) =>
        avatarUrl is not null && avatarUrl.StartsWith(StoredPrefix, StringComparison.Ordinal) &&
        Guid.TryParse(avatarUrl.AsSpan(StoredPrefix.Length), out var id) ? id : null;

    public async Task<Result> ImportAsync(ClaimsPrincipal principal, Guid userId, string accessToken, CancellationToken ct)
    {
        var result = await ImportCoreAsync(principal, userId, accessToken, ct);
        logger.LogInformation("Provider picture for user {UserId}: {Outcome} ({Detail})", userId, result.Outcome, result.Detail);
        return result;
    }

    private async Task<Result> ImportCoreAsync(ClaimsPrincipal principal, Guid userId, string accessToken, CancellationToken ct)
    {
        var subject = principal.FindFirstValue("sub");
        string? endpoint;
        try
        {
            endpoint = await discovery.UserInfoEndpointAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The discovery document is out of reach: there is no picture to be had right now.
            return new(Outcome.Unavailable, "the provider's discovery document couldn't be read");
        }

        if (subject is null)
        {
            return new(Outcome.Unavailable, "the sign-in has no sub");
        }

        if (endpoint is null ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var userInfo) || userInfo.Scheme != Uri.UriSchemeHttps)
        {
            return new(Outcome.Unavailable, "the provider names no https userinfo endpoint");
        }

        var client = httpClientFactory.CreateClient(AvatarConstants.HttpClient);
        string? picture;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, userInfo);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            // ResponseHeadersRead ends HttpClient's timeout before the first body byte.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(client.Timeout);
            var userInfoCt = timeout.Token;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, userInfoCt);
            if (!response.IsSuccessStatusCode)
            {
                return new(Outcome.Refused, $"userinfo answered {(int)response.StatusCode}{await AvatarBytes.ErrorCodeAsync(response, userInfoCt)}");
            }

            var bytes = await BoundedHttpContent.ReadBytesAsync(response.Content, MaxUserInfoBytes, userInfoCt);
            if (bytes is null)
            {
                return new(Outcome.Unavailable, "userinfo response was too large");
            }

            using var claims = JsonDocument.Parse(BoundedHttpContent.StripUtf8Bom(bytes));
            var root = claims.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sub", out var sub) || sub.ValueKind != JsonValueKind.String ||
                sub.GetString() != subject)
            {
                return new(Outcome.Refused, "userinfo is for a different sub than the sign-in");
            }

            picture = root.TryGetProperty("picture", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new(Outcome.Unavailable, $"userinfo couldn't be read: {e.GetType().Name}");
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            return new(Outcome.Unavailable, "no such user");
        }

        // The picture kept from the provider before, if there is one: removed in the same
        // save as whatever takes its place, so a failed save leaves both as they were.
        var stored = StoredImageId(user.AvatarUrl) is { } storedId
            ? await db.ImageAssets.FirstOrDefaultAsync(a => a.Id == storedId, ct)
            : null;
        if (string.IsNullOrWhiteSpace(picture) ||
            !Uri.TryCreate(picture, UriKind.Absolute, out var pictureUri) || pictureUri.Scheme != Uri.UriSchemeHttps)
        {
            // The provider says there is none now: a picture kept from it before goes.
            if (stored is null)
            {
                return new(Outcome.Unchanged, "userinfo has no https picture");
            }

            db.ImageAssets.Remove(stored);
            user.AvatarUrl = null;
            await SaveAsync(user, ct);
            return new(Outcome.Updated, "userinfo has no picture now: the kept one was removed");
        }

        if (pictureUri.Port != userInfo.Port ||
            !string.Equals(pictureUri.IdnHost, userInfo.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            // A public address, which the avatar proxy fetches as it does the ID token's.
            if (user.AvatarUrl == picture)
            {
                return new(Outcome.Unchanged, "the picture's address is the one kept");
            }

            if (stored is not null)
            {
                db.ImageAssets.Remove(stored);
            }

            user.AvatarUrl = picture;
            await SaveAsync(user, ct);
            return new(Outcome.Updated, $"kept the picture's address on {pictureUri.Host}");
        }

        var (image, failure) = await AvatarBytes.FetchWithReasonAsync(client, pictureUri, accessToken, ct);
        if (image is null)
        {
            return new(Outcome.Unavailable, $"the picture on {pictureUri.Host}: {failure}");
        }

        if (stored is not null)
        {
            if (stored.ContentType == image.ContentType && stored.Data.AsSpan().SequenceEqual(image.Bytes))
            {
                return new(Outcome.Unchanged, "the picture is the one kept");
            }

            db.ImageAssets.Remove(stored);
        }

        var asset = new ImageAsset { ContentType = image.ContentType, Data = image.Bytes };
        db.ImageAssets.Add(asset);
        user.AvatarUrl = StoredPrefix + asset.Id;
        await SaveAsync(user, ct);
        return new(Outcome.Updated, $"kept a {image.ContentType} of {image.Bytes.Length} bytes");
    }

    private async Task SaveAsync(User user, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        // The proxy keeps what it served for hours; this person's picture just changed.
        cache.Remove($"avatar:{user.Id}");
    }
}

/// <summary>A profile picture's bytes, read with the limits the avatar proxy keeps.</summary>
public static class AvatarBytes
{
    /// <summary>A profile picture that won't fit in 2 MB isn't one.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>
    /// What a profile picture is. Not every <c>image/*</c>: SVG is a document
    /// that can carry script, and these bytes come from an address someone
    /// else chose, served back from our origin. The isolation policy would
    /// contain one; refusing it means there is nothing to contain.
    /// </summary>
    public static readonly HashSet<string> RasterTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif",
    };

    public sealed record Picture(byte[] Bytes, string ContentType);

    /// <summary>The picture at <paramref name="uri"/>, or null if it isn't one.</summary>
    public static async Task<Picture?> FetchAsync(HttpClient client, Uri uri, string? bearer, CancellationToken ct) =>
        (await FetchWithReasonAsync(client, uri, bearer, ct)).Picture;

    /// <summary>
    /// The error code in a JSON error body — Graph's <c>{"error":{"code":…}}</c> or OAuth's
    /// <c>{"error":"…"}</c> — after a separator, or nothing. A code says why without
    /// repeating anything a body might carry about the account.
    /// </summary>
    public static async Task<string> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var bytes = await BoundedHttpContent.ReadBytesAsync(response.Content, 16 * 1024, ct);
            if (bytes is null || bytes.Length == 0)
            {
                return "";
            }

            using var body = JsonDocument.Parse(bytes);
            var error = body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var e) ? e : default;
            var code = error.ValueKind switch
            {
                JsonValueKind.String => error.GetString(),
                JsonValueKind.Object when error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String => c.GetString(),
                _ => null,
            };
            return code is { Length: > 0 and <= 100 } ? $" {code}" : "";
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException or OperationCanceledException)
        {
            return "";
        }
    }

    /// <summary>The picture at <paramref name="uri"/>, or why there is none.</summary>
    public static async Task<(Picture? Picture, string? Failure)> FetchWithReasonAsync(
        HttpClient client, Uri uri, string? bearer, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (bearer is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            // ResponseHeadersRead ends HttpClient's timeout before the first body byte.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(client.Timeout);
            ct = timeout.Token;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"answered {(int)response.StatusCode}{await ErrorCodeAsync(response, ct)}");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is null || !RasterTypes.Contains(contentType))
            {
                return (null, $"not a raster picture ({contentType ?? "no type"})");
            }

            var bytes = await BoundedHttpContent.ReadBytesAsync(response.Content, MaxBytes, ct);
            if (bytes is null)
            {
                return (null, "larger than 2 MB");
            }

            if (bytes.Length == 0)
            {
                return (null, "empty");
            }

            if (!ImageUploads.Matches(contentType, bytes))
            {
                return (null, $"bytes don't match {contentType}");
            }

            return (new Picture(bytes, contentType), null);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            return (null, $"couldn't be fetched: {e.GetType().Name}");
        }
    }
}
