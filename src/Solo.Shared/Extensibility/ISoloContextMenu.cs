namespace Solo.Shared.Extensibility;

/// <summary>
/// Displays a context menu (OS-native in the desktop shell; host-rendered in browsers).
/// Performs no authorization checks—omit disallowed actions before showing.
/// </summary>
public interface ISoloContextMenu
{
    /// <summary>
    /// Shows <paramref name="items"/> at (<paramref name="clientX"/>, <paramref name="clientY"/>)
    /// and returns the selected <see cref="ContextMenuItem.Id"/>, or null if dismissed, empty, or cancelled.
    /// Opening a new menu or navigating dismisses any active menu.
    /// </summary>
    Task<string?> ShowAsync(
        double clientX, double clientY, IReadOnlyList<ContextMenuItem> items, CancellationToken ct = default);
}

/// <summary>An action entry in <see cref="ISoloContextMenu"/>.</summary>
/// <param name="Id">Identifier returned by <see cref="ISoloContextMenu.ShowAsync"/> when chosen.</param>
/// <param name="Label">Visible action label (the only text rendered by native menus).</param>
public sealed record ContextMenuItem(string Id, string Label)
{
    /// <summary>Optional MudBlazor icon name (browser menus only; ignored in native menus).</summary>
    public string? Icon { get; init; }

    /// <summary>Highlights destructive actions in browser menus (ignored in native menus).</summary>
    public bool Danger { get; init; }

    /// <summary>Disables selection for this item.</summary>
    public bool Disabled { get; init; }

    /// <summary>Renders a divider above this item unless it is first.</summary>
    public bool SeparatorBefore { get; init; }
}
