using Solo.Shared.Dtos;

namespace Solo.Extensibility;

/// <summary>
/// Read-only access to core Solo data, pre-scoped to the current caller's project memberships.
/// </summary>
public interface ISoloQuery
{
    /// <summary>Projects the caller can read, or empty if the caller has no memberships.</summary>
    Task<IReadOnlyList<ProjectSummaryDto>> ProjectsAsync(CancellationToken ct = default);

    /// <summary>Boards in a project, or empty when the caller cannot read the project.</summary>
    Task<IReadOnlyList<BoardDto>> BoardsAsync(Guid projectId, CancellationToken ct = default);

    Task<IReadOnlyList<EpicDto>> EpicsAsync(Guid boardId, CancellationToken ct = default);

    Task<IReadOnlyList<TaskDto>> TasksAsync(Guid boardId, CancellationToken ct = default);

    /// <summary>A single task, or null when missing or unreadable by the caller.</summary>
    Task<TaskDto?> TaskAsync(Guid taskId, CancellationToken ct = default);

    /// <summary>Identities of a readable task's assignees, or empty when unreadable.</summary>
    Task<IReadOnlyList<AssigneeIdentity>> TaskAssigneeIdentitiesAsync(Guid taskId, CancellationToken ct = default);

    /// <summary>True when the caller has write access to the board's owning project.</summary>
    Task<bool> CanWriteBoardAsync(Guid boardId, CancellationToken ct = default);

    /// <summary>Project members (including pending invites), or empty when unreadable (contract 1.8).</summary>
    Task<IReadOnlyList<ProjectMemberDto>> MembersAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>A single comment, or null when missing or unreadable (contract 1.8).</summary>
    Task<CommentDto?> CommentAsync(Guid commentId, CancellationToken ct = default);

    /// <summary>A task's comments oldest first, or empty when unreadable (contract 1.8).</summary>
    Task<IReadOnlyList<CommentDto>> TaskCommentsAsync(Guid taskId, CancellationToken ct = default);

    /// <summary>
    /// Tasks assigned to the caller on open boards across their projects, excluding tasks
    /// finished more than 12 days ago (contract 1.13). Empty for anonymous callers.
    /// </summary>
    Task<AssignedTasksDto> AssignedTasksAsync(CancellationToken ct = default);

    /// <summary>
    /// The authenticated caller, with empty <see cref="ExtensionCaller.UserId"/> when anonymous.
    /// Project role and owner flags are populated on project-scoped routes.
    /// </summary>
    Task<ExtensionCaller> CallerAsync(CancellationToken ct = default);
}

public sealed record AssigneeIdentity(Guid UserId, string Issuer, string Subject);
