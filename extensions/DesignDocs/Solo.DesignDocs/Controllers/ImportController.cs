using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.DesignDocs.Data;
using Solo.DesignDocs.Contracts;
using Solo.Extensibility;
using Solo.Shared;
namespace Solo.DesignDocs.Controllers;

[ApiController, Route("projects/{projectId:guid}/vaults/{vaultId:guid}/import"), Authorize(Policy = SoloPolicies.ProjectRead), TypeFilter(typeof(DesignDocsErrors))]
public sealed class ImportController(DesignDocsDbContext db, ISoloQuery query, ISoloLiveUpdates live) : ControllerBase
{
    private const int MaximumNoteBytes = 1024 * 1024;

    // A request is five megabytes of paths that each make folders, and without these one of them could
    // ask for a chain of millions. Nobody files a note this deep.
    private const int MaximumFolderDepth = 32;
    private const int MaximumPathLength = 1024;

    public sealed record ImportedNote([Required] string Path, [Required(AllowEmptyStrings = true)] string Markdown);
    public sealed record Batch([Required, MaxLength(100)] IReadOnlyList<ImportedNote> Notes);

    [HttpPost("notes"), RequestSizeLimit(5 * 1024 * 1024)]
    public async Task<IActionResult> Notes(Guid projectId, Guid vaultId, Batch request, CancellationToken ct)
    {
        var caller = await query.CallerAsync(ct);
        if (!caller.IsSuperAdmin && !caller.IsProjectOwner && caller.Role != ProjectRole.ReadWrite) return Forbid();
        if (request.Notes.Any(IsFiledTooDeep))
            return Problem(statusCode: 400, title: "A note is filed too deep",
                detail: $"A note can be in up to {MaximumFolderDepth} folders, one inside the other, and its path up to {MaximumPathLength} characters long.");
        if (!request.Notes.All(IsImportable)) return BadRequest();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var vault = await db.LockVaultAsync(projectId, vaultId, ct);
        if (vault is null) return NotFound();
        if (vault.IsClosed) return Problem(statusCode: 409, title: "Design doc is closed");

        var folders = (await db.Folders.Where(f => f.VaultId == vaultId).ToListAsync(ct)).ToDictionary(f => (f.ParentId, f.Name));
        foreach (var imported in request.Notes)
        {
            var parts = imported.Path.Split('/');
            Guid? parent = null;
            foreach (var name in parts[..^1])
            {
                if (!folders.TryGetValue((parent, name), out var folder))
                {
                    folder = new() { VaultId = vaultId, ParentId = parent, Name = name };
                    folders.Add((parent, name), folder);
                    db.Add(folder);
                }
                parent = folder.Id;
            }
            db.Add(new Note { VaultId = vaultId, FolderId = parent, Name = NoteName(parts[^1]), Markdown = imported.Markdown, SeedMarkdown = imported.Markdown });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await live.PublishAsync(projectId, DocTopics.Vault(vaultId), "tree", ct: ct);
        return Ok(new { imported = request.Notes.Count });
    }

    private static bool IsFiledTooDeep(ImportedNote note) =>
        note.Path.Length > MaximumPathLength || note.Path.Count(c => c == '/') > MaximumFolderDepth;

    /// <summary>A Markdown file of a size a note can be, in folders and under a name that the tree can show.</summary>
    private static bool IsImportable(ImportedNote note)
    {
        if (Encoding.UTF8.GetByteCount(note.Markdown) > MaximumNoteBytes || !note.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = note.Path.Split('/');
        return parts[..^1].All(folder => VaultsController.ValidName(folder) && folder == folder.Trim())
            && VaultsController.ValidName(NoteName(parts[^1]));
    }

    /// <summary>The file's name without its <c>.md</c>.</summary>
    private static string NoteName(string fileName) => fileName[..^3];
}
