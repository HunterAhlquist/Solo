using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;
using Solo.DesignDocs.Reading;
using Solo.Extensibility;
namespace Solo.DesignDocs.Controllers;

/// <summary>
/// Design docs for a reader that isn't the editor: find a note by its path or its words, and read its
/// text in pieces. The editor's own endpoints need a walk through every design doc to do either.
/// </summary>
/// <remarks>
/// All of it reads a note's saved Markdown. An imported note keeps its text in <c>SeedMarkdown</c>
/// until someone opens it, so that one is read first, as the attachments list does.
/// </remarks>
[ApiController, Route("")]
public sealed class ReadController(DesignDocsDbContext db, ISoloQuery query) : ControllerBase
{
    private const int DefaultMatches = 20;
    private const int MaximumMatches = 50;
    private const int MaximumWords = 10;

    [HttpGet("projects/{projectId:guid}/outline"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<OutlineDto> Outline(Guid projectId, CancellationToken ct)
    {
        var vaults = await db.Vaults.AsNoTracking().Where(v => v.ProjectId == projectId).OrderBy(v => v.Name).ToListAsync(ct);
        var ids = vaults.Select(v => v.Id).ToList();
        var paths = await PathsAsync(ids, ct);
        var notes = (await db.Notes.AsNoTracking().Where(n => ids.Contains(n.VaultId))
                .Select(n => new { n.Id, n.VaultId, n.FolderId, n.Name, (n.SeedMarkdown ?? n.Markdown).Length, n.LastEditedAt })
                .ToListAsync(ct))
            .ToLookup(n => n.VaultId, n => new OutlineNoteDto(n.Id, paths.Of(n.FolderId, n.Name), NoteAddress.Url(n.Id), n.Length, n.LastEditedAt));
        return new(vaults.Select(v => new OutlineVaultDto(v.Id, v.Name, v.IsClosed,
            notes[v.Id].OrderBy(n => n.Path, StringComparer.OrdinalIgnoreCase).ToList())).ToList());
    }

    /// <summary>
    /// The notes that have every word, in their name or their text and in any case. Those with the most
    /// of them in their name come first, then the ones edited last.
    /// </summary>
    [HttpGet("projects/{projectId:guid}/search"), Authorize(Policy = SoloPolicies.ProjectRead)]
    public async Task<ActionResult<NoteSearchDto>> Search(Guid projectId, [FromQuery] string? q, [FromQuery] Guid? vaultId,
        [FromQuery] int limit = DefaultMatches, CancellationToken ct = default)
    {
        var words = (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (words.Count == 0) return Problem(statusCode: 400, title: "Nothing to search for", detail: "Give one word or more in q.");
        if (words.Count > MaximumWords || words.Any(w => w.Length > 100))
            return Problem(statusCode: 400, title: "Search is too long", detail: $"Use up to {MaximumWords} words of up to 100 characters.");

        var vaults = await db.Vaults.AsNoTracking().Where(v => v.ProjectId == projectId && (vaultId == null || v.Id == vaultId))
            .ToDictionaryAsync(v => v.Id, ct);
        if (vaultId is not null && vaults.Count == 0) return NotFound();

        var ids = vaults.Keys.ToList();
        var matching = db.Notes.AsNoTracking().Where(n => ids.Contains(n.VaultId));
        foreach (var word in words)
        {
            var pattern = "%" + word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            matching = matching.Where(n => EF.Functions.ILike(n.Name, pattern, "\\") ||
                EF.Functions.ILike(n.SeedMarkdown ?? n.Markdown, pattern, "\\"));
        }
        // Ranked without the text, which is then read only for the notes that are returned.
        var ranked = (await matching.Select(n => new { n.Id, n.VaultId, n.FolderId, n.Name, n.LastEditedAt }).ToListAsync(ct))
            .OrderByDescending(n => words.Count(w => n.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(n => n.LastEditedAt ?? DateTimeOffset.MinValue).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var chosen = ranked.Take(Math.Clamp(limit, 1, MaximumMatches)).ToList();
        var chosenIds = chosen.Select(n => n.Id).ToList();
        var texts = await db.Notes.AsNoTracking().Where(n => chosenIds.Contains(n.Id))
            .Select(n => new { n.Id, Text = n.SeedMarkdown ?? n.Markdown }).ToDictionaryAsync(n => n.Id, n => n.Text, ct);
        var paths = await PathsAsync(chosen.Select(n => n.VaultId).Distinct().ToList(), ct);
        return new NoteSearchDto(chosen.Select(n => new NoteMatchDto(n.Id, n.VaultId, vaults[n.VaultId].Name, vaults[n.VaultId].IsClosed,
            paths.Of(n.FolderId, n.Name), NoteAddress.Url(n.Id),
            NoteText.Snippets(texts.GetValueOrDefault(n.Id, ""), words))).ToList(), ranked.Count > chosen.Count);
    }

    /// <summary>One piece of a note, by its id or by the short form in a <c>/docs/note/</c> link.</summary>
    /// <remarks>
    /// The route has no project in it, because a link doesn't, so no project policy can guard it. The
    /// caller's own projects do, as for <see cref="LinksController.Locate"/>, and a note outside them
    /// is not found rather than forbidden: a stranger learns nothing about which ids exist.
    /// </remarks>
    [HttpGet("notes/{key}/text"), Authorize]
    public async Task<ActionResult<NoteTextDto>> Text(string key, [FromQuery] int offset = 0,
        [FromQuery] int length = NoteText.DefaultPiece, CancellationToken ct = default)
    {
        if (!NoteAddress.TryDecode(key, out var id)) return NotFound();
        var row = await (from n in db.Notes.AsNoTracking() join v in db.Vaults on n.VaultId equals v.Id where n.Id == id
            select new { n.VaultId, n.FolderId, n.Name, n.SeedMarkdown, n.Markdown, n.MarkdownSeq, n.LastEditedAt, Vault = v.Name, v.IsClosed, v.ProjectId })
            .SingleOrDefaultAsync(ct);
        if (row is null) return NotFound();
        var project = (await query.ProjectsAsync(ct)).FirstOrDefault(p => p.Id == row.ProjectId);
        if (project is null) return NotFound();

        // A client saves the text a moment after it sends an edit, and not at all if it closes first. A
        // compacted row has a new number but covers only what came before it, so that one goes by its prefix.
        var behind = row.SeedMarkdown is null && await db.DocUpdates.AnyAsync(u => u.DocumentId == id &&
            (u.IsSnapshot ? u.ThroughSeq : u.Seq) > row.MarkdownSeq, ct);
        var text = row.SeedMarkdown ?? row.Markdown;
        var (start, end) = NoteText.Piece(text, offset, Math.Clamp(length, 1, NoteText.MaximumPiece));
        return new NoteTextDto(id, (await PathsAsync([row.VaultId], ct)).Of(row.FolderId, row.Name), NoteAddress.Url(id),
            row.VaultId, row.Vault, row.IsClosed, project.Id, project.Alias, NoteText.Headings(text),
            start, end < text.Length ? end : null, text.Length, text[start..end], behind, row.LastEditedAt);
    }

    private async Task<FolderPaths> PathsAsync(IReadOnlyCollection<Guid> vaults, CancellationToken ct) =>
        new(await db.Folders.AsNoTracking().Where(f => vaults.Contains(f.VaultId)).ToDictionaryAsync(f => f.Id, ct));

    private sealed class FolderPaths(Dictionary<Guid, Folder> folders)
    {
        public string Of(Guid? folder, string name)
        {
            var path = name;
            // Bounded, so a cycle that got past the move check can't hang a read.
            for (var steps = 0; folder is { } id && folders.TryGetValue(id, out var at) && steps <= folders.Count; steps++, folder = at.ParentId)
                path = at.Name + "/" + path;
            return path;
        }
    }
}
