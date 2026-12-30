using Solo.Shared.Dtos;

namespace Solo.Shared.Extensibility;

/// <summary>
/// Contributes actions to task context and overflow menus (contract 1.8).
/// Annotate implementations with <see cref="TaskMenuContributorAttribute"/>; constructor
/// dependencies resolve from the host service provider. Item ids are scoped per contributor.
/// </summary>
public interface ISoloTaskMenuContributor
{
    /// <summary>Returns items for this task. Contributors that throw or exceed 1 second are skipped.</summary>
    ValueTask<IReadOnlyList<ContextMenuItem>> ItemsAsync(TaskMenuContext context, CancellationToken ct);

    /// <summary>Handles selection of an item returned by <see cref="ItemsAsync"/>.</summary>
    Task OnChosenAsync(string itemId, TaskMenuContext context);
}

/// <summary>Marks an <see cref="ISoloTaskMenuContributor"/> for the host to find.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class TaskMenuContributorAttribute : Attribute
{
    /// <summary>Ascending among contributors; ties break by extension id.</summary>
    public int Order { get; set; }
}

/// <summary>The task a menu is for.</summary>
/// <param name="CanWrite">
/// The board's own test for allowing edits: write access to the project, and an
/// open board.
/// </param>
public sealed record TaskMenuContext(TaskDto Task, Guid ProjectId, bool CanWrite);
