using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.Api.Auth;
using Solo.Api.Services;
using Solo.Api.Theming;
using Solo.Data;
using Solo.Data.Entities;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

/// <summary>Instance settings, editable by the super admin after setup.</summary>
[Route("api/settings")]
[Authorize(Policy = AuthConstants.SuperAdminPolicy)]
public sealed class SettingsController(SoloDbContext db, ThemeCatalog themes) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<InstanceSettingsDto>> Get(CancellationToken ct)
    {
        var settings = await db.InstanceSettings.AsNoTracking()
            .FirstAsync(s => s.Id == InstanceSettings.SingletonId, ct);
        return settings.ToDto();
    }

    [HttpPut]
    public async Task<ActionResult<InstanceSettingsDto>> Update(
        UpdateInstanceSettingsRequest request, CancellationToken ct)
    {
        // An id no theme answers to would leave the whole instance falling back
        // to the default with nothing to explain why, so refuse it here rather
        // than storing it and resolving it away on every read.
        if (request.ThemeId is { Length: > 0 } themeId
            && !themes.Themes.Any(t => string.Equals(t.Id, themeId, StringComparison.OrdinalIgnoreCase)))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Unknown theme",
                detail: $"No theme with id '{themeId}' is installed on this instance.");
        }

        // The name is drawn in page titles and native menus, where a line
        // break or other control character has no good outcome; the tagline is
        // one line on the sign-in card.
        var displayName = request.DisplayName?.Trim();
        var tagline = request.Tagline?.Trim();
        if (new[] { displayName, tagline }.Any(text => text is not null && text.Any(char.IsControl)))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid branding",
                detail: "The display name and tagline can't contain control characters.");
        }

        var settings = await db.InstanceSettings
            .FirstAsync(s => s.Id == InstanceSettings.SingletonId, ct);
        settings.AuditRetentionDays = request.AuditRetentionDays;
        settings.ThemeId = string.IsNullOrWhiteSpace(request.ThemeId) ? null : request.ThemeId;
        // Null is "not sent", which leaves each alone; see the request.
        if (displayName is not null)
        {
            settings.DisplayName = displayName.Length == 0 ? null : displayName;
        }
        if (tagline is not null)
        {
            settings.Tagline = tagline.Length == 0 ? null : tagline;
        }
        UseClientVersion(db, settings, request.Version);
        var conflict = await SaveOrConflictAsync(db, ct);
        if (conflict is not null)
        {
            return conflict;
        }

        return settings.ToDto();
    }

    /// <summary>
    /// Puts a picture behind the app for one scheme, for everyone on the
    /// instance, in place of the theme's. The theme's own comes back when it is
    /// removed (<see cref="RemoveBackground"/>).
    /// </summary>
    /// <remarks>
    /// Kept as an <see cref="ImageAsset"/>, so it is read where every uploaded
    /// image is — anonymously, by an id that is the only way to it — since a
    /// stylesheet's url() is fetched without the bearer token. What that shows
    /// is the instance's own branding, which the theme's content already is.
    /// No version: the picture is a field of its own, and two admins replacing
    /// it at once leave the later one, as either would expect.
    /// </remarks>
    [HttpPut("background/{scheme}")]
    [RequestSizeLimit(InstanceBranding.MaxBackgroundBytes + 64 * 1024)]
    public async Task<ActionResult<InstanceSettingsDto>> SetBackground(
        string scheme, IFormFile file, CancellationToken ct)
    {
        if (scheme is not (BackgroundScheme.Dark or BackgroundScheme.Light))
        {
            return NotFound();
        }

        if (file is null || file.Length == 0)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "No file",
                detail: "Attach an image file in the 'file' field.");
        }

        if (file.Length > InstanceBranding.MaxBackgroundBytes)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Too large",
                detail: $"A background must be {InstanceBranding.MaxBackgroundBytes / (1024 * 1024)} MB or smaller.");
        }

        var contentType = file.ContentType.ToLowerInvariant();
        if (!InstanceBranding.BackgroundContentTypes.Contains(contentType))
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unsupported type",
                detail: "A background can be a JPEG, PNG or WebP picture.");
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        // Every later response says it is the type it was sent as: check the bytes agree.
        if (!ImagesController.LooksLike(contentType, bytes))
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not an image",
                detail: "The file contents don't match the declared image type.");
        }

        var settings = await db.InstanceSettings.FirstAsync(s => s.Id == InstanceSettings.SingletonId, ct);
        var image = new ImageAsset { ContentType = contentType, Data = bytes };
        db.ImageAssets.Add(image);
        var replaced = scheme == BackgroundScheme.Dark ? settings.BackgroundImageId : settings.BackgroundLightImageId;
        if (scheme == BackgroundScheme.Dark)
        {
            settings.BackgroundImageId = image.Id;
        }
        else
        {
            settings.BackgroundLightImageId = image.Id;
        }
        await ForgetImageAsync(replaced, ct);
        await db.SaveChangesAsync(ct);
        return settings.ToDto();
    }

    /// <summary>Takes one scheme's picture down: the theme's own shows there again.</summary>
    [HttpDelete("background/{scheme}")]
    public async Task<ActionResult<InstanceSettingsDto>> RemoveBackground(string scheme, CancellationToken ct)
    {
        if (scheme is not (BackgroundScheme.Dark or BackgroundScheme.Light))
        {
            return NotFound();
        }

        var settings = await db.InstanceSettings.FirstAsync(s => s.Id == InstanceSettings.SingletonId, ct);
        var removed = scheme == BackgroundScheme.Dark ? settings.BackgroundImageId : settings.BackgroundLightImageId;
        if (scheme == BackgroundScheme.Dark)
        {
            settings.BackgroundImageId = null;
        }
        else
        {
            settings.BackgroundLightImageId = null;
        }
        await ForgetImageAsync(removed, ct);
        await db.SaveChangesAsync(ct);
        return settings.ToDto();
    }

    /// <summary>
    /// A background's picture is nothing's but the setting's, so it goes when the setting
    /// stops naming it: a photo of several megabytes is not one to leave behind each time.
    /// </summary>
    private async Task ForgetImageAsync(Guid? id, CancellationToken ct)
    {
        if (id is { } old && await db.ImageAssets.FirstOrDefaultAsync(i => i.Id == old, ct) is { } image)
        {
            db.ImageAssets.Remove(image);
        }
    }
}
