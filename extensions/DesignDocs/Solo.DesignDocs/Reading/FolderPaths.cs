using Microsoft.EntityFrameworkCore;
using Solo.DesignDocs.Data;
namespace Solo.DesignDocs.Reading;

/// <summary>Where a note is, as the path someone reads in the sidebar.</summary>
internal sealed class FolderPaths(Dictionary<Guid, Folder> folders)
{
    public static async Task<FolderPaths> LoadAsync(DesignDocsDbContext db, IReadOnlyCollection<Guid> vaults, CancellationToken ct) =>
        new(await db.Folders.AsNoTracking().Where(f => vaults.Contains(f.VaultId)).ToDictionaryAsync(f => f.Id, ct));

    public string Of(Guid? folder, string name)
    {
        var path = name;
        // Bounded, so a cycle that got past the move check can't hang a read.
        for (var steps = 0; folder is { } id && folders.TryGetValue(id, out var at) && steps <= folders.Count; steps++, folder = at.ParentId)
            path = at.Name + "/" + path;
        return path;
    }
}
