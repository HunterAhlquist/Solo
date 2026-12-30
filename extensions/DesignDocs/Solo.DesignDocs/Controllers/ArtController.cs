using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;
using Solo.DesignDocs.Media;
using Solo.DesignDocs.Sync;
using Solo.Extensibility;

namespace Solo.DesignDocs.Controllers;

// Source and preview files live in core's /api/files store; previews are generated client-side.
[ApiController, Route("projects/{projectId:guid}/vaults/{vaultId:guid}/art"), TypeFilter(typeof(DesignDocsErrors))]
public sealed class ArtController(
    DesignDocsDbContext db,
    ISoloQuery query,
    ISoloLiveUpdates live,
    [FromKeyedServices("design-docs")] ISoloFiles files) : ControllerBase
{
    private const int Previous = 10;
    private static readonly TimeSpan SameSitting = TimeSpan.FromMinutes(10);
    private const int PreviewLimit = 10 * 1024 * 1024;

    internal static ArtVersionDto Dto(ConceptArtVersion v) =>
        new(v.Id, v.SourceFileId, v.PreviewFileId, v.Name, v.Size, v.Width, v.Height, v.CreatedBy, v.CreatedAt);

    internal static async Task<IReadOnlyList<ArtDto>> ListAsync(
        DesignDocsDbContext db,
        Guid vaultId,
        CancellationToken ct,
        Guid? only = null)
    {
        // Single query so concurrent replacement cannot omit an artwork's current version.
        var rows = await (
            from a in db.ConceptArt
            join v in db.ConceptArtVersions on a.Id equals v.ArtId
            where a.VaultId == vaultId && (only == null || a.Id == only) && (v.Id == a.CurrentVersionId || v.IsConflict)
            orderby a.Title, a.Id, v.CreatedAt
            select new { Art = a, Version = v })
            .AsNoTracking()
            .ToListAsync(ct);

        return rows.GroupBy(r => r.Art.Id).Select(g =>
        {
            var art = g.First().Art;
            var current = Dto(g.Single(r => r.Version.Id == art.CurrentVersionId).Version);
            var conflicts = g.Where(r => r.Version.Id != art.CurrentVersionId).Select(r => Dto(r.Version)).ToList();
            return new ArtDto(art.Id, art.NoteId, art.Title, art.Path, current, conflicts, art.Version);
        }).ToList();
    }

    [HttpGet, Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<ArtListDto>> List(Guid projectId, Guid vaultId, CancellationToken ct)
    {
        if (!await db.Vaults.AnyAsync(v => v.Id == vaultId && v.ProjectId == projectId, ct))
        {
            return NotFound();
        }

        return new ArtListDto(files.IsAvailable, files.MaxFileBytes, await ListAsync(db, vaultId, ct));
    }

    [HttpGet("{id:guid}/versions"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<IReadOnlyList<ArtVersionDto>>> Versions(
        Guid projectId,
        Guid vaultId,
        Guid id,
        CancellationToken ct)
    {
        if (!await (
                from a in db.ConceptArt
                join v in db.Vaults on a.VaultId equals v.Id
                where a.Id == id && v.Id == vaultId && v.ProjectId == projectId
                select a).AnyAsync(ct))
        {
            return NotFound();
        }

        return (await db.ConceptArtVersions.AsNoTracking()
            .Where(v => v.ArtId == id)
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync(ct))
            .Select(Dto)
            .ToList();
    }

    [HttpPost("notes/{noteId:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<ArtDto>> Create(
        Guid projectId,
        Guid vaultId,
        Guid noteId,
        NewArt r,
        CancellationToken ct)
    {
        var (version, problem) = await Uploaded(projectId, r.FileId, r.PreviewFileId, null, ct);
        if (version is null)
        {
            return problem!;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        if (!await db.Notes.AnyAsync(n => n.Id == noteId && n.VaultId == vaultId, ct))
        {
            return NotFound();
        }

        // Idempotent retry when a previous response was lost.
        var made = await (
            from v in db.ConceptArtVersions
            join a in db.ConceptArt on v.ArtId equals a.Id
            where v.SourceFileId == r.FileId && a.NoteId == noteId
            select (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
        if (made is { } existing)
        {
            return (await ListAsync(db, vaultId, ct, existing)).Single();
        }

        if (r.Path is not null)
        {
            var folder = AttachmentPaths.ForNote(noteId, "");
            if (!r.Path.StartsWith(folder, StringComparison.Ordinal) ||
                !r.Path.EndsWith(".art", StringComparison.Ordinal) ||
                !VaultsController.ValidName(r.Path[folder.Length..]))
            {
                return BadRequest();
            }

            if (await db.ConceptArt.AnyAsync(a => a.VaultId == vaultId && a.Path == r.Path, ct))
            {
                return Problem(
                    statusCode: 409,
                    title: "Already there",
                    detail: "Other concept art has this place in the note. Add this file again.");
            }
        }

        var art = new ConceptArt
        {
            NoteId = noteId,
            VaultId = vaultId,
            Title = ArtNames.Title(version.Name),
            CurrentVersionId = version.Id,
            CreatedBy = version.CreatedBy,
        };
        art.Path = r.Path ?? AttachmentPaths.ForNote(noteId, art.Title + ".art");
        var number = 2;
        while (await db.ConceptArt.AnyAsync(a => a.VaultId == vaultId && a.Path == art.Path, ct))
        {
            art.Path = AttachmentPaths.ForNote(noteId, $"{art.Title}-{number}.art");
            number++;
        }

        version.ArtId = art.Id;
        db.AddRange(art, version);
        return await Changed(projectId, art, tx, ct);
    }

    [HttpPost("{id:guid}/versions"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<ArtDto>> Replace(
        Guid projectId,
        Guid vaultId,
        Guid id,
        NewArtVersion r,
        CancellationToken ct)
    {
        var (version, problem) = await Uploaded(projectId, r.FileId, r.PreviewFileId, id, ct);
        if (version is null)
        {
            return problem!;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var art = await db.ConceptArt.SingleOrDefaultAsync(a => a.Id == id && a.VaultId == vaultId, ct);
        if (art is null)
        {
            return NotFound();
        }

        if (await db.ConceptArtVersions.AnyAsync(v => v.ArtId == id && v.SourceFileId == r.FileId, ct))
        {
            return (await ListAsync(db, vaultId, ct, id)).Single();
        }

        version.ArtId = id;
        db.Add(version);
        var current = art.CurrentVersionId == r.BaseVersionId;

        // Beside someone else's version, repeated saves replace the caller's own conflict at any age.
        var before = r.Again
            ? await db.ConceptArtVersions.SingleOrDefaultAsync(
                v => v.Id == r.BaseVersionId && v.ArtId == id && v.CreatedBy == version.CreatedBy,
                ct)
            : null;
        if (before is not null && (before.IsConflict || (current && before.CreatedAt > DateTimeOffset.UtcNow - SameSitting)))
        {
            version.IsConflict = before.IsConflict;
            db.Remove(before);
        }
        else
        {
            version.IsConflict = !current;
        }

        if (current)
        {
            art.CurrentVersionId = version.Id;
        }

        return await Changed(projectId, art, tx, ct);
    }

    [HttpPut("{id:guid}/current"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<ArtDto>> MakeCurrent(
        Guid projectId,
        Guid vaultId,
        Guid id,
        ArtChoice r,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var art = await db.ConceptArt.SingleOrDefaultAsync(a => a.Id == id && a.VaultId == vaultId, ct);
        var version = await db.ConceptArtVersions.SingleOrDefaultAsync(v => v.Id == r.VersionId && v.ArtId == id, ct);
        if (art is null || version is null)
        {
            return NotFound();
        }

        if (art.CurrentVersionId != r.BaseVersionId)
        {
            return Problem(
                statusCode: 409,
                title: "Replaced meanwhile",
                detail: "Someone replaced this concept art. Look at the new version first.");
        }

        art.CurrentVersionId = version.Id;
        version.IsConflict = false;
        return await Changed(projectId, art, tx, ct);
    }

    [HttpDelete("{id:guid}/conflicts/{versionId:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<ArtDto>> KeepCurrent(
        Guid projectId,
        Guid vaultId,
        Guid id,
        Guid versionId,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var art = await db.ConceptArt.SingleOrDefaultAsync(a => a.Id == id && a.VaultId == vaultId, ct);
        var version = await db.ConceptArtVersions.SingleOrDefaultAsync(v => v.Id == versionId && v.ArtId == id, ct);
        if (art is null || version is null)
        {
            return NotFound();
        }

        // A retried request must not refresh LeftAt and evict a newer version from history.
        if (version.IsConflict)
        {
            version.IsConflict = false;
            version.LeftAt = DateTimeOffset.UtcNow;
        }

        return await Changed(projectId, art, tx, ct);
    }

    [HttpPut("{id:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<ArtDto>> Rename(
        Guid projectId,
        Guid vaultId,
        Guid id,
        ArtTitle r,
        CancellationToken ct)
    {
        if (!VaultsController.ValidName(r.Title))
        {
            return BadRequest();
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var art = await db.ConceptArt.SingleOrDefaultAsync(a => a.Id == id && a.VaultId == vaultId, ct);
        if (art is null)
        {
            return NotFound();
        }

        art.Title = r.Title.Trim();
        db.Entry(art).Property(a => a.Version).OriginalValue = r.Version;
        return await Changed(projectId, art, tx, ct);
    }

    [HttpDelete("{id:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<IActionResult> Delete(
        Guid projectId,
        Guid vaultId,
        Guid id,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var art = await db.ConceptArt.SingleOrDefaultAsync(a => a.Id == id && a.VaultId == vaultId, ct);
        if (art is null)
        {
            return NotFound();
        }

        db.Entry(art).Property(a => a.Version).OriginalValue = version;
        db.Remove(art);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await Publish(projectId, art, ct);
        return NoContent();
    }

    private async Task<(ConceptArtVersion?, ActionResult?)> Uploaded(
        Guid projectId,
        Guid fileId,
        Guid? previewId,
        Guid? artId,
        CancellationToken ct)
    {
        if (!files.IsAvailable)
        {
            return (null, Problem(statusCode: 409, title: "File storage is not available"));
        }

        var caller = (await query.CallerAsync(ct)).UserId;
        var source = await files.GetAsync(projectId, fileId, ct);
        // Only the uploader may attach a file; knowing its id alone proves nothing.
        if (source is null || source.UploadedBy != caller)
        {
            return (null, Problem(statusCode: 400, title: "That file was not uploaded"));
        }

        var version = new ConceptArtVersion
        {
            SourceFileId = source.Id,
            Name = source.Name,
            Size = source.Size,
            CreatedBy = caller,
        };
        if (previewId is not { } id)
        {
            return (version, null);
        }

        var kept = artId is null
            ? null
            : await db.ConceptArtVersions.AsNoTracking()
                .Where(v => v.ArtId == artId && v.PreviewFileId == id)
                .FirstOrDefaultAsync(ct);
        if (kept is not null)
        {
            version.PreviewFileId = id;
            version.Width = kept.Width;
            version.Height = kept.Height;
            return (version, null);
        }

        var preview = await files.GetAsync(projectId, id, ct);
        if (preview is null || preview.UploadedBy != caller)
        {
            return (null, Problem(statusCode: 400, title: "That file was not uploaded"));
        }

        var info = preview.Size > PreviewLimit ? null : await Header(projectId, id, ct);
        if (info is null || info.ContentType != preview.ContentType)
        {
            return (null, Problem(statusCode: 415, title: "Use a PNG, JPEG or WebP preview no larger than 2,560 pixels"));
        }

        version.PreviewFileId = id;
        version.Width = info.Width;
        version.Height = info.Height;
        return (version, null);
    }

    private async Task<ImageHeader.Info?> Header(Guid projectId, Guid id, CancellationToken ct)
    {
        await using var stream = await files.OpenReadAsync(projectId, id, ct);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return ImageHeader.Read(buffer.ToArray());
    }

    private async Task<ActionResult<ArtDto>> Changed(
        Guid projectId,
        ConceptArt art,
        IDbContextTransaction tx,
        CancellationToken ct)
    {
        // Bump Version even on conflict-only writes so concurrent deletes detect the new version.
        if (db.Entry(art).State == EntityState.Unchanged)
        {
            db.Entry(art).Property(a => a.Title).IsModified = true;
        }

        var left = db.Entry(art) is { State: EntityState.Modified } entry
            ? entry.Property(a => a.CurrentVersionId).OriginalValue
            : art.CurrentVersionId;
        await db.SaveChangesAsync(ct);

        if (left != art.CurrentVersionId)
        {
            await db.ConceptArtVersions
                .Where(v => v.Id == left)
                .ExecuteUpdateAsync(v => v.SetProperty(x => x.LeftAt, DateTimeOffset.UtcNow), ct);
        }

        var old = await db.ConceptArtVersions
            .Where(v => v.ArtId == art.Id && v.Id != art.CurrentVersionId && !v.IsConflict)
            .OrderByDescending(v => v.LeftAt ?? v.CreatedAt)
            .ThenByDescending(v => v.CreatedAt)
            .Skip(Previous)
            .Select(v => v.Id)
            .ToListAsync(ct);
        if (old.Count > 0)
        {
            await db.ConceptArtVersions.Where(v => old.Contains(v.Id)).ExecuteDeleteAsync(ct);
        }

        await tx.CommitAsync(ct);
        await Publish(projectId, art, ct);
        return (await ListAsync(db, art.VaultId, ct, art.Id)).Single();
    }

    private Task Publish(Guid projectId, ConceptArt art, CancellationToken ct) =>
        live.PublishAsync(
            projectId,
            DocTopics.Vault(art.VaultId),
            "art",
            DocProtocol.Serialize(new ArtChange(art.Id, art.Path)),
            ct);
}
