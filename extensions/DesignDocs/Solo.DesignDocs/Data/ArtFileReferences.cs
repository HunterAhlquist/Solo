using Microsoft.EntityFrameworkCore;
using Solo.Extensibility;
namespace Solo.DesignDocs.Data;

// Every version counts, not only the current ones: anything in an artwork's history can
// still be downloaded or made current again.
public sealed class ArtFileReferences(DesignDocsDbContext db) : ISoloFileReferences
{
    public async Task<IReadOnlySet<Guid>> InUseAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        var rows = await db.ConceptArtVersions
            .Where(v => fileIds.Contains(v.SourceFileId) || v.PreviewFileId != null && fileIds.Contains(v.PreviewFileId.Value))
            .Select(v => new { v.SourceFileId, v.PreviewFileId }).ToListAsync(ct);
        return rows.SelectMany(v => new[] { v.SourceFileId, v.PreviewFileId ?? v.SourceFileId }).Intersect(fileIds).ToHashSet();
    }
}
