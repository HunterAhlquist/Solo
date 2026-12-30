using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;
using Solo.Extensibility;
using Solo.Shared;

namespace Solo.DesignDocs.Controllers;

[ApiController, Route("projects/{projectId:guid}/vaults/{vaultId:guid}/import"), Authorize(Policy = SoloPolicies.ProjectRead), TypeFilter(typeof(DesignDocsErrors))]
public sealed class ImportController(DesignDocsDbContext db, ISoloQuery query, ISoloLiveUpdates live) : ControllerBase
{
    private const int MaxNoteBytes = 1024 * 1024;
    private const int MaxFolderDepth = 64;
    private const int MaxPathLength = 1024;

    public sealed record ImportedNote([Required] string Path, [Required(AllowEmptyStrings = true)] string Markdown);
    public sealed record Batch([Required, MaxLength(100)] IReadOnlyList<ImportedNote> Notes);

    [HttpPost("notes"), RequestSizeLimit(5 * 1024 * 1024)]
    public async Task<IActionResult> Notes(Guid projectId, Guid vaultId, Batch request, CancellationToken ct)
    {
        var caller = await query.CallerAsync(ct);
        if (!VaultsController.CanManage(caller) && caller.Role != ProjectRole.ReadWrite)
        {
            return Forbid();
        }

        var notes = new List<(string[] Parts, string Markdown)>();
        foreach (var note in request.Notes)
        {
            if (note is null || note.Markdown is null || Encoding.UTF8.GetByteCount(note.Markdown) > MaxNoteBytes)
            {
                return BadRequest();
            }

            if (IsTooDeepOrLong(note.Path))
            {
                return Problem(
                    statusCode: 400,
                    title: "A note is filed too deep",
                    detail: $"A note can be in up to {MaxFolderDepth} folders and its path up to {MaxPathLength} characters long.");
            }

            if (ParsePath(note.Path) is not { } parts)
            {
                return BadRequest();
            }

            notes.Add((parts, note.Markdown));
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var vault = await db.LockVaultAsync(projectId, vaultId, ct);
        if (vault is null) return NotFound();
        if (vault.IsClosed) return Problem(statusCode: 409, title: "Design doc is closed");

        var folders = await db.Folders.AsNoTracking().Where(f => f.VaultId == vaultId)
            .ToDictionaryAsync(f => (f.ParentId, f.Name), f => f.Id, ct);
        foreach (var (parts, markdown) in notes)
        {
            Guid? parent = null;
            foreach (var name in parts[..^1])
            {
                if (!folders.TryGetValue((parent, name), out var id))
                {
                    var folder = new Folder { VaultId = vaultId, ParentId = parent, Name = name };
                    db.Add(folder);
                    folders.Add((parent, name), folder.Id);
                    id = folder.Id;
                }

                parent = id;
            }

            db.Add(new Note
            {
                VaultId = vaultId,
                FolderId = parent,
                Name = parts[^1],
                Markdown = markdown,
                SeedMarkdown = markdown,
            });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await live.PublishAsync(projectId, DocTopics.Vault(vaultId), "tree", ct: ct);
        return Ok(new { imported = notes.Count });
    }

    private static bool IsTooDeepOrLong(string? path) =>
        path is not null && (path.Length > MaxPathLength || path.Split('/').Length > MaxFolderDepth + 1);

    private static string[]? ParsePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith('/') || path.Contains('\\') ||
            !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = path[..^3].Split('/');
        if (parts.Length > MaxFolderDepth + 1)
        {
            return null;
        }

        return parts.All(name => VaultsController.ValidName(name) && name == name.Trim()) ? parts : null;
    }
}
