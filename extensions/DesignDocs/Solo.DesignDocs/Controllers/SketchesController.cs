using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;
using Solo.DesignDocs.Sync;
using Solo.Extensibility;

namespace Solo.DesignDocs.Controllers;

[ApiController, Route("projects/{projectId:guid}/vaults/{vaultId:guid}/sketches"), TypeFilter(typeof(DesignDocsErrors))]
public sealed class SketchesController(DesignDocsDbContext db, ISoloQuery query, ISoloLiveUpdates live) : ControllerBase
{
    private static SketchDto Dto(Sketch s) =>
        new(s.Id, s.NoteId, s.Name, s.PageSize, s.Orientation, s.Pattern, s.LastEditedBy, s.LastEditedAt, s.Version);

    [HttpGet, Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<IReadOnlyList<SketchDto>>> List(Guid projectId, Guid vaultId, CancellationToken ct)
    {
        if (!await db.Vaults.AnyAsync(v => v.Id == vaultId && v.ProjectId == projectId, ct))
        {
            return NotFound();
        }

        return (await db.Sketches.AsNoTracking()
            .Where(s => s.VaultId == vaultId)
            .OrderBy(s => s.Name)
            .ToListAsync(ct))
            .Select(Dto)
            .ToList();
    }

    [HttpPost("notes/{noteId:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<SketchDto>> Create(
        Guid projectId,
        Guid vaultId,
        Guid noteId,
        NameRequest r,
        CancellationToken ct)
    {
        if (!VaultsController.ValidName(r.Name))
        {
            return BadRequest();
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

        var sketch = new Sketch { NoteId = noteId, VaultId = vaultId, Name = r.Name.Trim() };
        db.Add(sketch);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await live.PublishAsync(projectId, DocTopics.Vault(vaultId), "tree", ct: ct);
        return Dto(sketch);
    }

    [HttpPut("{id:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<ActionResult<SketchDto>> Change(
        Guid projectId,
        Guid vaultId,
        Guid id,
        SketchChange r,
        CancellationToken ct)
    {
        if (!VaultsController.ValidName(r.Name) || !SketchFormat.IsValid(r.PageSize, r.Orientation, r.Pattern))
        {
            return BadRequest();
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var sketch = await db.Sketches.SingleOrDefaultAsync(s => s.Id == id && s.VaultId == vaultId, ct);
        if (sketch is null)
        {
            return NotFound();
        }

        var previousName = sketch.Name;
        sketch.Name = r.Name.Trim();
        sketch.PageSize = r.PageSize;
        sketch.Orientation = r.Orientation;
        sketch.Pattern = r.Pattern;
        sketch.LastEditedBy = (await query.CallerAsync(ct)).UserId;
        sketch.LastEditedAt = DateTimeOffset.UtcNow;
        db.Entry(sketch).Property(x => x.Version).OriginalValue = r.Version;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SketchPreviewChanges.PublishAsync(live, projectId, sketch, ct, previousName);
        await live.PublishAsync(projectId, DocTopics.Vault(vaultId), "tree", ct: ct);
        return Dto(sketch);
    }

    [HttpDelete("{id:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<IActionResult> Delete(Guid projectId, Guid vaultId, Guid id, [FromQuery] uint version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, error) = await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var sketch = await db.Sketches.SingleOrDefaultAsync(s => s.Id == id && s.VaultId == vaultId, ct);
        if (sketch is null)
        {
            return NotFound();
        }

        db.Entry(sketch).Property(x => x.Version).OriginalValue = version;
        db.Remove(sketch);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await live.PublishAsync(projectId, DocTopics.Doc(id), "deleted", ct: ct);
        await SketchPreviewChanges.PublishAsync(live, projectId, sketch, ct);
        await live.PublishAsync(projectId, DocTopics.Vault(vaultId), "tree", ct: ct);
        return NoContent();
    }
}
