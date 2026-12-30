using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.Api.Auth;
using Solo.Api.Services;
using Solo.Data;
using Solo.Data.Entities;
using Solo.Shared;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

/// <summary>
/// Stores small custom icons (project/board/label images) inline in Postgres.
/// Uploads need write access to a project; reads are anonymous so a plain
/// <c>&lt;img src="api/images/{id}"&gt;</c> resolves without an auth header — the
/// GUID id is the only capability, and the bytes are immutable per id so they
/// cache forever.
/// </summary>
[Route("api/images")]
public sealed class ImagesController(SoloDbContext db, CurrentUserAccessor currentUser) : ApiControllerBase
{
    /// <summary>1 MB — these are icons, not photos.</summary>
    private const long MaxBytes = 1024 * 1024;

    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/svg+xml",
    };

    [HttpPost]
    [Authorize]
    [RequestSizeLimit(MaxBytes + 4096)]
    public async Task<ActionResult<ImageAssetDto>> Upload(IFormFile file, CancellationToken ct)
    {
        if (!await CanPlaceAnIconAsync(ct))
        {
            return Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Not allowed",
                detail: "Uploading an image needs write access to a project.");
        }

        var upload = await ImageUploads.ReadAsync(
            file,
            MaxBytes,
            $"Images must be {MaxBytes / 1024} KB or smaller.",
            AllowedContentTypes,
            "Only PNG, JPG and SVG images are allowed.",
            ct);
        if (upload.Bytes is null)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: upload.ErrorTitle,
                detail: upload.ErrorDetail);
        }

        var image = new ImageAsset
        {
            ContentType = upload.ContentType!,
            Data = upload.Bytes,
        };
        db.ImageAssets.Add(image);
        await db.SaveChangesAsync(ct);

        return CreatedAtAction(nameof(Get), new { id = image.Id }, image.ToDto());
    }

    [HttpGet("{id:guid}")]
    [AllowAnonymous]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var image = await db.ImageAssets.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (image is null)
        {
            return NotFound();
        }

        // Immutable: the content under an id never changes, so cache aggressively.
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = SecurityHeaders.IsolationPolicy;
        return File(image.Data, image.ContentType);
    }

    /// <summary>
    /// Every image is an icon for a project, board or label, so only someone who
    /// could put one there may upload: write access somewhere (the same test as
    /// <c>AccessPolicy</c>'s Write level), or super admin, who creates projects.
    /// Nothing deletes an image, and the bytes are served to anyone holding the
    /// id, so a read-only member has no business adding rows.
    /// </summary>
    private async Task<bool> CanPlaceAnIconAsync(CancellationToken ct)
    {
        var user = currentUser.User!;
        return currentUser.IsSuperAdmin || await db.ProjectMembers.AsNoTracking()
            .AnyAsync(m => m.UserId == user.Id && (m.IsOwner || m.Role == ProjectRole.ReadWrite), ct);
    }
}
