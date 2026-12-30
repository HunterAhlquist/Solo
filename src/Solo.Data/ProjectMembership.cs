using Microsoft.EntityFrameworkCore;
using Solo.Data.Domain;
using Solo.Shared;

namespace Solo.Data;

/// <summary>The membership fields used for project access and live subscriptions.</summary>
public sealed record ProjectMembership(ProjectRole Role, bool IsOwner)
{
    public static IQueryable<ProjectMembership> For(SoloDbContext db, Guid userId, Guid projectId) =>
        db.ProjectMembers.AsNoTracking()
            .Where(m => m.ProjectId == projectId && m.UserId == userId)
            .Select(m => new ProjectMembership(m.Role, m.IsOwner));

    public static async Task<bool> AllowsAsync(
        SoloDbContext db, Guid userId, bool isSuperAdmin, Guid projectId,
        ProjectAccessLevel level, CancellationToken ct)
    {
        var membership = await For(db, userId, projectId).FirstOrDefaultAsync(ct);
        return AccessPolicy.Allows(membership?.Role, membership?.IsOwner ?? false, isSuperAdmin, level);
    }
}
