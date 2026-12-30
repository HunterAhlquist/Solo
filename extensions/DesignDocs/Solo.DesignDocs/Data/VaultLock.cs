using Microsoft.EntityFrameworkCore;

namespace Solo.DesignDocs.Data;

internal static class VaultLock
{
    /// <summary>
    /// The project's vault with its row locked until the transaction ends, or null when the
    /// project has no such vault. Call it inside a transaction.
    /// </summary>
    /// <remarks>
    /// Every write to a vault takes this first. It is what keeps a close or a delete from
    /// overtaking an edit, and two folder moves from making a cycle between them.
    /// </remarks>
    public static async Task<Vault?> LockVaultAsync(
        this DesignDocsDbContext db, Guid projectId, Guid vaultId, CancellationToken ct) =>
        (await db.Vaults
            .FromSqlInterpolated(
                $"SELECT *, xmin FROM ext_design_docs.\"Vaults\" WHERE \"Id\"={vaultId} AND \"ProjectId\"={projectId} FOR UPDATE")
            .ToListAsync(ct))
        .SingleOrDefault();
}
