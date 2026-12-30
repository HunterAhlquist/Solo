using Microsoft.EntityFrameworkCore;
using Solo.Data;
using Solo.Extensibility;
using Solo.Extensions;

namespace Solo.Api.Auth;

/// <summary>Gives hooks the caller and the project resolved during authorization.</summary>
public sealed class ExtensionCallerAccessor(CurrentUserAccessor currentUser, SoloDbContext db)
    : IExtensionCallerAccessor
{
    public async ValueTask<(ExtensionCaller Caller, Guid? ProjectId)> CurrentAsync(
        HttpContext http, CancellationToken ct)
    {
        var user = currentUser.User;
        var projectId = http.Items.TryGetValue(ProjectAccessHandler.ProjectIdItem, out var raw) && raw is Guid id
            ? id
            : (Guid?)null;

        if (user is null)
        {
            return (new ExtensionCaller(Guid.Empty, null, null, false, null, false), projectId);
        }

        var membership = projectId is null
            ? null
            : await ProjectMembership.For(db, user.Id, projectId.Value).FirstOrDefaultAsync(ct);

        return (
            new ExtensionCaller(user.Id, user.Email, user.DisplayName, currentUser.IsSuperAdmin,
                membership?.Role, membership?.IsOwner ?? false),
            projectId);
    }
}
