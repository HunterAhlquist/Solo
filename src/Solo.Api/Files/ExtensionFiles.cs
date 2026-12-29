using Microsoft.EntityFrameworkCore;
using Solo.Api.Auth;
using Solo.Data;
using Solo.Data.Domain;
using Solo.Extensibility;

namespace Solo.Api.Files;

/// <summary>
/// One extension's view of file storage. The id is the host's, given at
/// construction, so an extension can't reach another's files by naming it.
/// </summary>
public sealed class ExtensionFiles(SoloDbContext db, FileStore store, ISoloQuery query, string extensionId) : ISoloFiles
{
    public bool IsAvailable => store.IsAvailable;

    public long MaxFileBytes => store.MaxFileBytes;

    public async Task<SoloFile?> GetAsync(Guid projectId, Guid fileId, CancellationToken ct = default)
    {
        // From the query rather than the request: background work has a caller of its own.
        var caller = await query.CallerAsync(ct);
        if (caller.UserId == Guid.Empty || !await ProjectAccessHandler.AllowsAsync(
                db, caller.UserId, caller.IsSuperAdmin, projectId, ProjectAccessLevel.Read, ct))
        {
            return null;
        }

        var files = db.StoredFiles.Where(f =>
            f.Id == fileId && f.ProjectId == projectId && f.ExtensionId == extensionId);
        // It is being looked at, perhaps to be attached a moment from now: the
        // sweep's count starts again rather than run out in between.
        await files.Where(f => f.UnreferencedSince != null)
            .ExecuteUpdateAsync(f => f.SetProperty(x => x.UnreferencedSince, (DateTimeOffset?)null), ct);

        return await files.AsNoTracking()
            .Select(f => new SoloFile(f.Id, f.ProjectId, f.Name, f.ContentType, f.Size, f.Sha256, f.UploadedBy, f.UploadedAt))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<Stream?> OpenReadAsync(Guid projectId, Guid fileId, CancellationToken ct = default) =>
        store.IsAvailable && await GetAsync(projectId, fileId, ct) is not null ? store.OpenObject(fileId) : null;
}
