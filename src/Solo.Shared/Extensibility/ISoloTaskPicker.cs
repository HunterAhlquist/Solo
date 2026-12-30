using Solo.Shared.Dtos;

namespace Solo.Shared.Extensibility;

/// <summary>Host-provided task search and selection dialog scoped to readable tasks.</summary>
public interface ISoloTaskPicker
{
    /// <summary>Opens the picker for one project; returns the chosen task, or null if cancelled.</summary>
    Task<TaskDto?> PickAsync(Guid projectId, TaskPickerOptions? options = null, CancellationToken ct = default);

    /// <summary>
    /// Opens the picker across open-board tasks assigned to the signed-in user.
    /// Ignores <see cref="TaskPickerOptions.IncludeClosedBoards"/>.
    /// </summary>
    Task<TaskDto?> PickAssignedAsync(TaskPickerOptions? options = null, CancellationToken ct = default);
}

/// <summary>What the picker asks for and leaves out.</summary>
public sealed record TaskPickerOptions
{
    /// <summary>Initially include completed work, for references rather than scheduling.</summary>
    public bool IncludeFinished { get; init; }

    /// <summary>Initially include closed boards. The person may change either filter.</summary>
    public bool IncludeClosedBoards { get; init; }

    /// <summary>The dialog's title. "Pick a task" when not given.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Tasks not to offer at all, such as the ones already linked to whatever
    /// the caller is adding to.
    /// </summary>
    public IReadOnlySet<Guid> Exclude { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// What the picker says when there are tasks but <see cref="Exclude"/>
    /// covers every one, such as "Every task is already on this roadmap."
    /// </summary>
    public string? AllExcludedText { get; init; }
}
