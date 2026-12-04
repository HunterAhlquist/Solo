using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Solo.Api.Controllers;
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
    IMemoryCache cache)
{
    /// <summary>
    /// What <see cref="User.AvatarUrl"/> holds for a picture kept here: the
    /// image's id behind this prefix. Every client reads the column only as
    /// "has a picture" and loads <c>api/users/{id}/avatar</c>, which serves it.
    /// </summary>
    public const string StoredPrefix = "image:";

    public enum Outcome { Updated, Unchanged, Refused, Unavailable }

    public static Guid? StoredImageId(string? avatarUrl) =>
        avatarUrl is not null && avatarUrl.StartsWith(StoredPrefix, StringComparison.Ordinal) &&
        Guid.TryParse(avatarUrl.AsSpan(StoredPrefix.Length), out var id) ? id : null;

    public async Task<Outcome> ImportAsync(ClaimsPrincipal principal, Guid userId, string accessToken, CancellationToken ct)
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
            return Outcome.Unavailable;
        }

        if (subject is null || endpoint is null ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var userInfo) || userInfo.Scheme != Uri.UriSchemeHttps)
        {
            return Outcome.Unavailable;
        }

        var client = httpClientFactory.CreateClient(AvatarConstants.HttpClient);
        string? picture;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, userInfo);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return Outcome.Refused;
            }

            using var claims = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = claims.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sub", out var sub) || sub.ValueKind != JsonValueKind.String ||
                sub.GetString() != subject)
            {
                return Outcome.Refused;
            }

            picture = root.TryGetProperty("picture", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            return Outcome.Unavailable;
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            return Outcome.Unavailable;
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
                return Outcome.Unchanged;
            }

            db.ImageAssets.Remove(stored);
            user.AvatarUrl = null;
            await SaveAsync(user, ct);
            return Outcome.Updated;
        }

        if (!string.Equals(pictureUri.Host, userInfo.Host, StringComparison.OrdinalIgnoreCase))
        {
            // A public address, which the avatar proxy fetches as it does the ID token's.
            if (user.AvatarUrl == picture)
            {
                return Outcome.Unchanged;
            }

            if (stored is not null)
            {
                db.ImageAssets.Remove(stored);
            }

            user.AvatarUrl = picture;
            await SaveAsync(user, ct);
            return Outcome.Updated;
        }

        var image = await AvatarBytes.FetchAsync(client, pictureUri, accessToken, ct);
        if (image is null)
        {
            return Outcome.Unavailable;
        }

        if (stored is not null)
        {
            if (stored.ContentType == image.ContentType && stored.Data.AsSpan().SequenceEqual(image.Bytes))
            {
                return Outcome.Unchanged;
            }

            db.ImageAssets.Remove(stored);
        }

        var asset = new ImageAsset { ContentType = image.ContentType, Data = image.Bytes };
        db.ImageAssets.Add(asset);
        user.AvatarUrl = StoredPrefix + asset.Id;
        await SaveAsync(user, ct);
        return Outcome.Updated;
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
    public static async Task<Picture?> FetchAsync(HttpClient client, Uri uri, string? bearer, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (bearer is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is null || !RasterTypes.Contains(contentType) ||
                response.Content.Headers.ContentLength > MaxBytes)
            {
                return null;
            }

            // Read through a bounded buffer rather than ReadAsByteArrayAsync: an
            // oversized (or endless) body would otherwise be held in memory.
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.Length == 0 ? null : new Picture(buffer.ToArray(), contentType);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }
}
