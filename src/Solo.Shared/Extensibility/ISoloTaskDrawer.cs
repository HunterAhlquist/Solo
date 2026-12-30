using Solo.Shared.Dtos;

namespace Solo.Shared.Extensibility;

/// <summary>Opens the host's task detail drawer from extension client pages.</summary>
public interface ISoloTaskDrawer
{
    /// <summary>Opens the task drawer over the current page.</summary>
    Task OpenAsync(Guid taskId, CancellationToken ct = default);

    /// <summary>Raised after the drawer saves, moves, or deletes the open task.</summary>
    event Action<TaskDrawerChange>? Changed;

    event Action? Closed;
}

/// <summary>What happened to the task open in the host drawer.</summary>
/// <param name="Task">
/// The task as it now stands: the saved DTO, or the moved one with its new board
/// and number. Null when the task was deleted or can no longer be read.
/// </param>
public sealed record TaskDrawerChange(TaskDrawerChangeKind Kind, Guid TaskId, TaskDto? Task);

public enum TaskDrawerChangeKind
{
    /// <summary>A field, the checklist or the assignees changed — here or remotely.</summary>
    Saved = 0,

    /// <summary>Moved to another board. The drawer then follows it there, as it does on a board.</summary>
    Moved = 1,

    /// <summary>Deleted, or no longer readable by this user.</summary>
    Deleted = 2,
}
