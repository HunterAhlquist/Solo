using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;
using Solo.Extensibility;

namespace Solo.DesignDocs.Controllers;

[ApiController, Route("projects/{projectId:guid}/vaults"), TypeFilter(typeof(DesignDocsErrors))]
public sealed class VaultsController(DesignDocsDbContext db, ISoloQuery query, ISoloLiveUpdates live) : ControllerBase
{
    internal static VaultDto Dto(Vault v) =>
        new(v.Id, v.Name, v.IsClosed, v.ClosedAt, v.Version);

    internal static NoteDto Dto(Note n) => new(
        n.Id,
        n.VaultId,
        n.FolderId,
        n.Name,
        n.Markdown,
        n.MarkdownSeq.ToString(),
        JsonSerializer.Deserialize<HeadingDto[]>(n.Headings) ?? [],
        n.LastEditedBy,
        n.LastEditedAt,
        n.Version);

    internal static bool CanManage(ExtensionCaller caller) => VaultAccess.CanManage(caller);

    internal static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.Length <= 200 &&
        name.Trim() is not "." and not ".." &&
        !name.Any(c => char.IsControl(c) || "/\\:#[]|".Contains(c));

    [HttpGet, Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<VaultListDto> List(Guid projectId, CancellationToken ct)
    {
        var vaults = await db.Vaults.AsNoTracking()
            .Where(v => v.ProjectId == projectId)
            .OrderBy(v => v.Name)
            .ToListAsync(ct);
        return new(VaultAccess.CanManage(await query.CallerAsync(ct)), vaults.Select(Dto).ToList());
    }

    [HttpPost, Authorize(Policy = SoloPolicies.ProjectOwner)]
    public async Task<ActionResult<VaultDto>> Create(Guid projectId, NameRequest request, CancellationToken ct)
    {
        if (!ValidName(request.Name))
        {
            return BadRequest();
        }

        var vault = new Vault
        {
            ProjectId = projectId,
            Name = request.Name.Trim(),
            CreatedBy = (await query.CallerAsync(ct)).UserId,
        };
        db.Add(vault);
        await db.SaveChangesAsync(ct);
        await live.PublishAsync(projectId, DocTopics.Vaults, "changed", ct: ct);
        return Dto(vault);
    }

    private async Task<Vault?> Lock(Guid projectId, Guid vaultId, CancellationToken ct)
    {
        await db.Database.BeginTransactionAsync(ct);
        return await db.LockVaultAsync(projectId, vaultId, ct);
    }

    private async Task<(Vault? Vault, ActionResult? Error)> LockOpen(Guid projectId, Guid vaultId, CancellationToken ct)
    {
        await db.Database.BeginTransactionAsync(ct);
        return await VaultAccess.LockOpenVaultAsync(db, projectId, vaultId, ct, closedDetail: "Reopen it before editing.");
    }

    private async Task Changed(Guid projectId, Guid vaultId, string kind, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        if (db.Database.CurrentTransaction is { } tx)
        {
            await tx.CommitAsync(ct);
        }

        await live.PublishAsync(projectId, DocTopics.Vault(vaultId), kind, ct: ct);
    }

    [HttpPut("{vaultId:guid}"), Authorize(Policy = SoloPolicies.ProjectOwner)]
    public async Task<ActionResult<VaultDto>> Change(Guid projectId, Guid vaultId, VaultChange r, CancellationToken ct)
    {
        if (!ValidName(r.Name))
        {
            return BadRequest();
        }

        var vault = await Lock(projectId, vaultId, ct);
        if (vault is null)
        {
            return NotFound();
        }

        string kind;
        if (vault.IsClosed == r.IsClosed)
        {
            kind = "tree";
        }
        else
        {
            kind = r.IsClosed ? "closed" : "reopened";
        }

        vault.Name = r.Name.Trim();
        vault.IsClosed = r.IsClosed;
        vault.ClosedAt = r.IsClosed ? vault.ClosedAt ?? DateTimeOffset.UtcNow : null;
        db.Entry(vault).Property(x => x.Version).OriginalValue = r.Version;
        await Changed(projectId, vaultId, kind, ct);
        await live.PublishAsync(projectId, DocTopics.Vaults, "changed", ct: ct);
        return Dto(vault);
    }

    [HttpDelete("{vaultId:guid}"), Authorize(Policy = SoloPolicies.ProjectOwner)]
    public async Task<IActionResult> Delete(Guid projectId, Guid vaultId, [FromQuery] uint version, CancellationToken ct)
    {
        var vault = await Lock(projectId, vaultId, ct);
        if (vault is null)
        {
            return NotFound();
        }

        if (!vault.IsClosed)
        {
            return Problem(statusCode: 409, title: "Close the design doc before deleting it");
        }

        var docs = await db.Notes.Where(n => n.VaultId == vaultId).Select(n => n.Id)
            .Concat(db.Sketches.Where(s => s.VaultId == vaultId).Select(s => s.Id))
            .ToListAsync(ct);
        db.Entry(vault).Property(x => x.Version).OriginalValue = version;
        db.Remove(vault);
        await Changed(projectId, vaultId, "deleted", ct);
        foreach (var id in docs)
        {
            await live.PublishAsync(projectId, DocTopics.Doc(id), "deleted", ct: ct);
        }

        await live.PublishAsync(projectId, DocTopics.Vaults, "changed", ct: ct);
        return NoContent();
    }

    [HttpGet("{vaultId:guid}"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<TreeDto>> Tree(Guid projectId, Guid vaultId, CancellationToken ct)
    {
        var vault = await db.Vaults.AsNoTracking().SingleOrDefaultAsync(v => v.Id == vaultId && v.ProjectId == projectId, ct);
        if (vault is null)
        {
            return NotFound();
        }

        var folders = await db.Folders.Where(f => f.VaultId == vaultId)
            .OrderBy(f => f.Name)
            .Select(f => new FolderDto(f.Id, f.ParentId, f.Name, f.Version))
            .ToListAsync(ct);
        var notes = await db.Notes.AsNoTracking()
            .Where(n => n.VaultId == vaultId)
            .OrderBy(n => n.Name)
            .Select(n => new Note
            {
                Id = n.Id,
                VaultId = n.VaultId,
                FolderId = n.FolderId,
                Name = n.Name,
                Headings = n.Headings,
                MarkdownSeq = n.MarkdownSeq,
                LastEditedBy = n.LastEditedBy,
                LastEditedAt = n.LastEditedAt,
                CreatedAt = n.CreatedAt,
                Version = n.Version,
            })
            .ToListAsync(ct);
        return new TreeDto(Dto(vault), folders, notes.Select(Dto).ToList());
    }

    [HttpGet("{vaultId:guid}/attachments"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<AttachmentListDto>> Attachments(Guid projectId, Guid vaultId, CancellationToken ct)
    {
        if (!await db.Vaults.AnyAsync(v => v.Id == vaultId && v.ProjectId == projectId, ct))
        {
            return NotFound();
        }

        var images = await db.Images.AsNoTracking()
            .Where(i => i.VaultId == vaultId)
            .OrderBy(i => i.Path)
            .Select(i => new ImageDto(i.Id, i.Path, i.ContentType, i.Width, i.Height, i.Bytes, i.Version))
            .ToListAsync(ct);
        var sketches = (await db.Sketches.AsNoTracking()
            .Where(s => s.VaultId == vaultId)
            .OrderBy(s => s.Name)
            .ToListAsync(ct))
            .Select(s => new SketchDto(s.Id, s.NoteId, s.Name, s.PageSize, s.Orientation, s.Pattern, s.LastEditedBy, s.LastEditedAt, s.Version))
            .ToList();
        var notes = await db.Notes.AsNoTracking()
            .Where(n => n.VaultId == vaultId)
            .Select(n => new { n.Id, n.Markdown, n.SeedMarkdown })
            .ToListAsync(ct);
        return new AttachmentListDto(images, sketches, notes.ToDictionary(n => n.Id, n => AttachmentPaths.EmbedTargets(n.SeedMarkdown ?? n.Markdown)))
        {
            Art = await ArtController.ListAsync(db, vaultId, ct),
        };
    }

    [HttpGet("{vaultId:guid}/notes/{id:guid}"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<NoteDto>> Note(Guid projectId, Guid vaultId, Guid id, CancellationToken ct)
    {
        if (!await db.Vaults.AnyAsync(v => v.Id == vaultId && v.ProjectId == projectId, ct))
        {
            return NotFound();
        }

        var note = await db.Notes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == id && n.VaultId == vaultId, ct);
        return note is null ? NotFound() : Dto(note);
    }

    [HttpPost("{vaultId:guid}/{kind}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<IActionResult> AddItem(Guid projectId, Guid vaultId, string kind, ItemChange r, CancellationToken ct)
    {
        if (kind is not ("folders" or "notes") || !ValidName(r.Name))
        {
            return BadRequest();
        }

        var (_, error) = await LockOpen(projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        if (r.ParentId is { } parent && !await db.Folders.AnyAsync(f => f.Id == parent && f.VaultId == vaultId, ct))
        {
            return NotFound();
        }

        object dto;
        if (kind == "folders")
        {
            var folder = new Folder { VaultId = vaultId, ParentId = r.ParentId, Name = r.Name.Trim() };
            db.Add(folder);
            await db.SaveChangesAsync(ct);
            dto = new FolderDto(folder.Id, folder.ParentId, folder.Name, folder.Version);
        }
        else
        {
            var note = new Note { VaultId = vaultId, FolderId = r.ParentId, Name = r.Name.Trim() };
            db.Add(note);
            await db.SaveChangesAsync(ct);
            dto = Dto(note);
        }

        await Changed(projectId, vaultId, "tree", ct);
        return Ok(dto);
    }

    [HttpPut("{vaultId:guid}/{kind}/{id:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<IActionResult> ChangeItem(
        Guid projectId,
        Guid vaultId,
        string kind,
        Guid id,
        ItemChange r,
        CancellationToken ct)
    {
        if (kind is not ("folders" or "notes") || !ValidName(r.Name))
        {
            return BadRequest();
        }

        var (_, error) = await LockOpen(projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var folders = await db.Folders.Where(f => f.VaultId == vaultId).ToDictionaryAsync(f => f.Id, ct);
        if (r.ParentId is { } parent && !folders.ContainsKey(parent))
        {
            return NotFound();
        }

        if (kind == "folders")
        {
            if (!folders.TryGetValue(id, out var folder))
            {
                return NotFound();
            }

            if (FolderTree.WouldCreateCycle(folders.ToDictionary(x => x.Key, x => x.Value.ParentId), id, r.ParentId))
            {
                return Problem(statusCode: 409, title: "A folder cannot contain itself");
            }

            folder.Name = r.Name.Trim();
            folder.ParentId = r.ParentId;
            db.Entry(folder).Property(x => x.Version).OriginalValue = r.Version;
        }
        else
        {
            var note = await db.Notes.SingleOrDefaultAsync(n => n.Id == id && n.VaultId == vaultId, ct);
            if (note is null)
            {
                return NotFound();
            }

            note.Name = r.Name.Trim();
            note.FolderId = r.ParentId;
            db.Entry(note).Property(x => x.Version).OriginalValue = r.Version;
        }

        await Changed(projectId, vaultId, "tree", ct);
        if (kind == "notes")
        {
            await live.PublishAsync(projectId, DocTopics.Doc(id), "renamed", ct: ct);
        }

        return NoContent();
    }

    [HttpDelete("{vaultId:guid}/{kind}/{id:guid}"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<IActionResult> DeleteItem(
        Guid projectId,
        Guid vaultId,
        string kind,
        Guid id,
        [FromQuery] uint version,
        CancellationToken ct)
    {
        if (kind is not ("folders" or "notes"))
        {
            return BadRequest();
        }

        var (_, error) = await LockOpen(projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var noteIds = new List<Guid>();
        if (kind == "folders")
        {
            var folders = await db.Folders.Where(f => f.VaultId == vaultId).ToListAsync(ct);
            var folder = folders.SingleOrDefault(f => f.Id == id);
            if (folder is null)
            {
                return NotFound();
            }

            var removed = FolderTree.CollectDescendants(folders.Select(x => (x.Id, x.ParentId)), id);
            noteIds = await db.Notes
                .Where(n => n.VaultId == vaultId && n.FolderId.HasValue && removed.Contains(n.FolderId.Value))
                .Select(n => n.Id)
                .ToListAsync(ct);
            db.Entry(folder).Property(x => x.Version).OriginalValue = version;
            db.Remove(folder);
        }
        else
        {
            var note = await db.Notes.SingleOrDefaultAsync(n => n.Id == id && n.VaultId == vaultId, ct);
            if (note is null)
            {
                return NotFound();
            }

            noteIds.Add(id);
            db.Entry(note).Property(x => x.Version).OriginalValue = version;
            db.Remove(note);
        }

        var sketches = await db.Sketches.Where(s => noteIds.Contains(s.NoteId)).Select(s => s.Id).ToListAsync(ct);
        await Changed(projectId, vaultId, "tree", ct);
        foreach (var doc in noteIds.Concat(sketches))
        {
            await live.PublishAsync(projectId, DocTopics.Doc(doc), "deleted", ct: ct);
        }

        return NoContent();
    }

    [HttpGet("{vaultId:guid}/notes/{id:guid}/rename-impact"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<RenameImpactDto>> RenameImpact(
        Guid projectId,
        Guid vaultId,
        Guid id,
        CancellationToken ct)
    {
        if (!await db.Vaults.AnyAsync(v => v.Id == vaultId && v.ProjectId == projectId, ct))
        {
            return NotFound();
        }

        var note = await db.Notes.SingleOrDefaultAsync(n => n.Id == id && n.VaultId == vaultId, ct);
        if (note is null)
        {
            return NotFound();
        }

        var candidates = await db.Notes
            .Where(x => x.VaultId == vaultId && x.Id != id && x.Markdown.Contains("[[") && x.Markdown.Contains(note.Name))
            .Select(x => x.Markdown)
            .ToListAsync(ct);
        var count = candidates.Count(markdown => NoteMarks.Links(markdown).Any(target =>
        {
            if (target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                target = target[..^3];
            }

            return target == note.Name || target.EndsWith("/" + note.Name, StringComparison.Ordinal);
        }));
        return new RenameImpactDto(count);
    }

    [HttpPut("{vaultId:guid}/notes/{id:guid}/copy"), Authorize(Policy = SoloPolicies.ProjectWrite)]
    public async Task<IActionResult> Copy(Guid projectId, Guid vaultId, Guid id, CopyRequest r, CancellationToken ct)
    {
        if (!long.TryParse(r.Seq, out var seq) ||
            seq < 0 ||
            r.Headings is null ||
            r.Headings.Count > 10000 ||
            r.Headings.Any(h => h.Text.Length > 1000 || h.Slug.Length > 1000 || h.Level is < 1 or > 6))
        {
            return BadRequest();
        }

        var (_, error) = await LockOpen(projectId, vaultId, ct);
        if (error is not null)
        {
            return error;
        }

        var note = await db.Notes.SingleOrDefaultAsync(n => n.Id == id && n.VaultId == vaultId, ct);
        if (note is null)
        {
            return NotFound();
        }

        var maximum = await db.DocUpdates.Of(id, sketch: false).MaxAsync(u => (long?)u.Seq, ct) ?? 0;
        if (seq > maximum)
        {
            return BadRequest();
        }

        if (seq < note.MarkdownSeq)
        {
            return NoContent();
        }

        note.Markdown = r.Markdown;
        note.Headings = JsonSerializer.Serialize(r.Headings);
        note.MarkdownSeq = seq;
        note.LastEditedBy = (await query.CallerAsync(ct)).UserId;
        note.LastEditedAt = DateTimeOffset.UtcNow;
        await Changed(projectId, vaultId, "tree", ct);
        await live.PublishAsync(projectId, DocTopics.Doc(id), "metadata", ct: ct);
        return NoContent();
    }
}
