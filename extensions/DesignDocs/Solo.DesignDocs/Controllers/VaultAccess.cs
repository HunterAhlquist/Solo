using Microsoft.AspNetCore.Mvc;
using Solo.DesignDocs.Data;
using Solo.Extensibility;
using Solo.Shared;

namespace Solo.DesignDocs.Controllers;

internal static class VaultAccess
{
    public static bool CanManage(ExtensionCaller caller) =>
        caller.IsSuperAdmin || caller.IsProjectOwner;

    public static bool CanWrite(ExtensionCaller caller) =>
        caller.IsProjectOwner || caller.Role == ProjectRole.ReadWrite;

    // Note imports intentionally admit super admins (see ImportTests).
    public static bool CanImport(ExtensionCaller caller) =>
        CanManage(caller) || caller.Role == ProjectRole.ReadWrite;

    public static async Task<(Vault? Vault, ActionResult? Error)> LockOpenVaultAsync(
        DesignDocsDbContext db,
        Guid projectId,
        Guid vaultId,
        CancellationToken ct,
        string? closedDetail = null)
    {
        var vault = await db.LockVaultAsync(projectId, vaultId, ct);
        if (vault is null)
        {
            return (null, new NotFoundResult());
        }

        if (vault.IsClosed)
        {
            return (null, new ObjectResult(new ProblemDetails
            {
                Status = 409,
                Title = "Design doc is closed",
                Detail = closedDetail,
            }) { StatusCode = 409 });
        }

        return (vault, null);
    }
}
