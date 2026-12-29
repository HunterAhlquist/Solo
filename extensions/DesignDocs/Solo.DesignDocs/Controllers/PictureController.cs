using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;
using Solo.DesignDocs.Drawing;
using Solo.DesignDocs.Media;
using Solo.DesignDocs.Reading;
using Solo.Extensibility;
namespace Solo.DesignDocs.Controllers;

/// <summary>
/// What a note shows where its Markdown has an embed, for a reader that isn't the editor: an image as it
/// was uploaded, concept art as the preview its uploader's app made, and a sketch drawn here.
/// </summary>
/// <remarks>
/// A sketch is the one picture there is no file of. Everything that shows one draws it from its document,
/// and so does this. Images are still never decoded here, only passed on.
/// </remarks>
[ApiController, Route("")]
public sealed class PictureController(DesignDocsDbContext db, ISoloQuery query, [FromKeyedServices("design-docs")] ISoloFiles files) : ControllerBase
{
    private const int Limit = 10 * 1024 * 1024;
    private const int SketchLimit = 32 * 1024 * 1024;
    private const int MaximumNamed = 30;
    private static readonly TimeSpan DrawingTime = TimeSpan.FromSeconds(10);

    // It is work for a processor from start to end. Two at once leave the others for everybody else, and
    // who waits holds nothing but a place, for no longer than somebody would wait for a picture.
    private static readonly SemaphoreSlim Drawing = new(2);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <param name="name">
    /// What stands in the embed, <c>![[name]]</c> or <c>![](name)</c>. It is looked for where the editor looks.
    /// </param>
    /// <remarks>Guarded as <see cref="ReadController.Text"/> is, and for the same reason.</remarks>
    [HttpGet("notes/{key}/picture"), Authorize]
    public async Task<ActionResult<NotePictureDto>> Picture(string key, [FromQuery] string? name, CancellationToken ct = default)
    {
        if (!NoteAddress.TryDecode(key, out var id)) return NotFound();
        var note = await (from n in db.Notes.AsNoTracking() join v in db.Vaults on n.VaultId equals v.Id where n.Id == id
            select new { n.Id, n.VaultId, n.FolderId, n.Name, Text = n.SeedMarkdown ?? n.Markdown, v.ProjectId }).SingleOrDefaultAsync(ct);
        if (note is null || (await query.ProjectsAsync(ct)).All(p => p.Id != note.ProjectId)) return NotFound();
        if (string.IsNullOrWhiteSpace(name)) return Problem(statusCode: 400, title: "No picture named", detail: "Give the name of an embed of this note in name.");

        var path = (await FolderPaths.LoadAsync(db, [note.VaultId], ct)).Of(note.FolderId, note.Name);
        var target = AttachmentPaths.Target(name.Trim());
        NotePictureDto Show(string title, string kind, string type, int width, int height, byte[] data, IReadOnlyList<string>? text = null) =>
            new(note.Id, path, NoteAddress.Url(note.Id), note.ProjectId, title, kind, type, width, height, text ?? [], data);

        if (target.EndsWith(".sketch", StringComparison.OrdinalIgnoreCase))
        {
            // By its full path from any note, or by its name from its own, as AttachmentCatalog.MatchesSketch has it.
            var called = target[..^7];
            var sketches = await db.Sketches.AsNoTracking().Where(s => s.VaultId == note.VaultId).ToListAsync(ct);
            var sketch = sketches.FirstOrDefault(s => AttachmentPaths.ForNote(s.NoteId, s.Name + ".sketch") == target)
                ?? sketches.FirstOrDefault(s => s.NoteId == note.Id && (s.Name == called || Pending(called, s.Id, note.Id)));
            if (sketch is null) return Missing(note.Text);
            if (!await Drawing.WaitAsync(Patience, ct))
                return Problem(statusCode: 503, title: "Too busy to draw", detail: "Other sketches are being drawn just now. Try again in a moment.");
            SketchPage page;
            byte[] png;
            try
            {
                (page, png) = await DrawAsync(sketch, ct);
            }
            catch (SketchTooLargeException)
            {
                return TooLarge("sketch");
            }
            catch (SketchDamagedException)
            {
                return Problem(statusCode: 422, title: "Can't be drawn", detail: "Something in this sketch can't be read here. It may still open in Design Docs.");
            }
            finally
            {
                Drawing.Release();
            }

            return Show(sketch.Name, "sketch", "image/png", page.Width, page.Height, png, page.Texts.Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList());
        }

        if (target.EndsWith(".art", StringComparison.OrdinalIgnoreCase))
        {
            var art = await (from a in db.ConceptArt.AsNoTracking() join v in db.ConceptArtVersions on a.CurrentVersionId equals v.Id
                where a.VaultId == note.VaultId && a.Path == target select new { a.Title, v.PreviewFileId, v.Width, v.Height }).FirstOrDefaultAsync(ct);
            if (art is null) return Missing(note.Text);
            if (art.PreviewFileId is not { } preview || art is not { Width: { } width, Height: { } height })
                return Problem(statusCode: 409, title: "No preview", detail: $"“{art.Title}” has no preview: its file is of a kind that can't be shown in a note, only downloaded.");
            if (await files.GetAsync(note.ProjectId, preview, ct) is not { } file) return Problem(statusCode: 409, title: "File storage is not available");
            if (file.Size > Limit) return TooLarge("concept art");
            await using var stream = await files.OpenReadAsync(note.ProjectId, preview, ct);
            if (stream is null) return Problem(statusCode: 409, title: "File storage is not available");
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            return Show(art.Title, "concept art", file.ContentType, width, height, buffer.ToArray());
        }

        var images = await db.Images.AsNoTracking().Where(i => i.VaultId == note.VaultId).Select(i => new { i.Id, i.Path }).ToListAsync(ct);
        var image = images.FirstOrDefault(i => i.Path == target) ?? images.FirstOrDefault(i => Pending(target, i.Id, note.Id));
        if (image is null && VaultPaths.ResolveImage(images.Select(i => i.Path).ToList(), target, path + ".md") is { } resolved)
            image = images.First(i => i.Path == resolved);
        // One can go between the two questions.
        if (image is null || await db.Images.AsNoTracking().SingleOrDefaultAsync(i => i.Id == image.Id && i.VaultId == note.VaultId, ct) is not { } found) return Missing(note.Text);
        return Show(AttachmentPaths.FileName(found.Path), "image", found.ContentType, found.Width, found.Height, found.Data);
    }

    // What the editor writes while a device is still sending the file.
    private static bool Pending(string path, Guid id, Guid note) =>
        path.StartsWith(AttachmentPaths.ForNote(note, id + "/"), StringComparison.Ordinal) || path.StartsWith($"offline/{id}/", StringComparison.Ordinal);

    // Said with what there is, so that whoever asked can ask again.
    private ObjectResult Missing(string text)
    {
        var shown = AttachmentPaths.EmbedTargets(text).Distinct().Take(MaximumNamed + 1).ToList();
        return Problem(statusCode: 404, title: "No such picture", detail: shown.Count == 0
            ? "This note shows no pictures. An address on the web isn't fetched."
            : $"This note has no picture of that name. What it embeds: {string.Join(", ", shown.Take(MaximumNamed))}{(shown.Count > MaximumNamed ? ", and more" : "")}. An address on the web isn't fetched.");
    }

    private ObjectResult TooLarge(string what) =>
        Problem(statusCode: 422, title: "Too large to show", detail: $"This {what} is too large to be shown here. It can be opened in Design Docs.");

    private async Task<(SketchPage Page, byte[] Png)> DrawAsync(Sketch sketch, CancellationToken ct)
    {
        var history = db.DocUpdates.AsNoTracking().Of(sketch.Id, sketch: true);
        if (await history.SumAsync(u => (long)u.Data.Length, ct) > SketchLimit) throw new SketchTooLargeException();
        // In the order the relay sends them to someone who opens it.
        var updates = await history.OrderByDescending(u => u.IsSnapshot).ThenBy(u => u.Seq).Select(u => u.Data).ToListAsync(ct);
        var page = SketchReader.Read(updates, sketch.PageSize, sketch.Orientation, sketch.Pattern, DrawingTime, ct);
        return (page, Png.Write(SketchPainter.Paint(page, DrawingTime, ct), page.Width, page.Height));
    }
}
