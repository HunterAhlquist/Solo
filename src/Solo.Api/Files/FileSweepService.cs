using Microsoft.EntityFrameworkCore;
using Solo.Data;

namespace Solo.Api.Files;

/// <summary>
/// Clears file storage once a day of what nothing uses any more: files their
/// extension stopped pointing at, files with no row, and uploads nobody finished.
/// </summary>
/// <remarks>
/// Slow on purpose, and in two steps. A file is unused for
/// <see cref="Unreferenced"/> before its row goes, which leaves an upload time
/// to be attached; and then it is in the trash for <see cref="Trash"/>, which is
/// how far back a restored database still finds its files.
/// </remarks>
public sealed class FileSweepService(
    IServiceScopeFactory scopes, FileStore store, TimeProvider time, ILogger<FileSweepService> logger)
    : BackgroundService
{
    public static readonly TimeSpan Unreferenced = TimeSpan.FromDays(7);
    public static readonly TimeSpan Trash = TimeSpan.FromDays(30);
    public static readonly TimeSpan IdleUpload = TimeSpan.FromDays(7);

    /// <summary>A file is on disk moments before its row is saved; nothing this young is an orphan.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromDays(1);

    private const int Batch = 1000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Small startup delay, as for audit retention, so migrations finish first.
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(time.GetUtcNow(), stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "The file storage sweep failed; it will run again tomorrow.");
            }
            await Task.Delay(TimeSpan.FromHours(24), stoppingToken);
        }
    }

    public async Task RunAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Without its marker the folder may be an unmounted volume, and "no
        // files here" would be read as "every row is wrong".
        if (!store.IsAvailable)
        {
            return;
        }
        store.CreateFolders();

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SoloDbContext>();
        var references = scope.ServiceProvider.GetRequiredService<FileReferences>();

        foreach (var extensionId in await db.StoredFiles.Select(f => f.ExtensionId).Distinct().ToListAsync(ct))
        {
            try
            {
                await SweepExtensionAsync(db, references, extensionId, now, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogError(e, "Extension '{Id}' could not say which files it uses; none of them were touched.", extensionId);
            }
        }

        var trashed = 0;
        foreach (var ids in store.ObjectsBefore(now - Settling).Chunk(Batch))
        {
            var known = await db.StoredFiles.Where(f => ids.Contains(f.Id)).Select(f => f.Id).ToHashSetAsync(ct);
            foreach (var id in ids.Where(id => !known.Contains(id)))
            {
                store.MoveToTrash(id, now);
                trashed++;
            }
        }

        // Put back what a row points at before emptying: after a database from
        // last week is restored, that is everything deleted since.
        foreach (var ids in store.Trashed().Chunk(Batch))
        {
            foreach (var id in await db.StoredFiles.Where(f => ids.Contains(f.Id)).Select(f => f.Id).ToListAsync(ct))
            {
                store.PutBack(id);
            }
        }
        var emptied = store.EmptyTrash(now - Trash);

        // An upload is idle by the last piece that arrived, or by its age when
        // none did. A folder with no row goes too: its project was deleted.
        foreach (var id in store.IdleUploads(now - IdleUpload))
        {
            if (!store.IsIdle(id, now - IdleUpload))
            {
                continue;
            }
            await db.FileUploads.Where(f => f.Id == id).ExecuteDeleteAsync(ct);
            store.RemoveUpload(id);
        }
        foreach (var id in await db.FileUploads.Where(f => f.CreatedAt < now - IdleUpload).Select(f => f.Id).ToListAsync(ct))
        {
            if (!store.HasUpload(id))
            {
                await db.FileUploads.Where(f => f.Id == id).ExecuteDeleteAsync(ct);
            }
        }

        if (trashed + emptied > 0)
        {
            logger.LogInformation("File storage: {Trashed} unused files moved to the trash, {Emptied} deleted from it.", trashed, emptied);
        }
    }

    private async Task SweepExtensionAsync(
        SoloDbContext db, FileReferences references, string extensionId, DateTimeOffset now, CancellationToken ct)
    {
        Guid? last = null;
        while (true)
        {
            var ids = await db.StoredFiles
                .Where(f => f.ExtensionId == extensionId && (last == null || f.Id > last))
                .OrderBy(f => f.Id).Select(f => f.Id).Take(Batch).ToListAsync(ct);
            if (ids.Count == 0)
            {
                return;
            }
            last = ids[^1];

            // An uninstalled extension keeps its data until somebody purges it, and its files are that.
            if (await references.InUseAsync(extensionId, ids, ct) is not { } used)
            {
                return;
            }

            var inUse = ids.Where(used.Contains).ToList();
            var unused = ids.Where(id => !used.Contains(id)).ToList();
            await db.StoredFiles.Where(f => inUse.Contains(f.Id) && f.UnreferencedSince != null)
                .ExecuteUpdateAsync(f => f.SetProperty(x => x.UnreferencedSince, (DateTimeOffset?)null), ct);
            await db.StoredFiles.Where(f => unused.Contains(f.Id) && f.UnreferencedSince == null)
                .ExecuteUpdateAsync(f => f.SetProperty(x => x.UnreferencedSince, now), ct);
            // The row alone. The file has none now, so the rest of the sweep trashes it.
            await db.StoredFiles.Where(f => unused.Contains(f.Id) && f.UnreferencedSince < now - Unreferenced)
                .ExecuteDeleteAsync(ct);
        }
    }
}
