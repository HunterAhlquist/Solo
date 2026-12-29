using Microsoft.AspNetCore.Components;

namespace Solo.Shared.Extensibility;

/// <summary>Draws Markdown as Solo draws descriptions and comments (contract 1.19).</summary>
/// <remarks>
/// Use it for any Markdown a person didn't write on this screen themselves. Raw
/// HTML and script links are taken out, <c>||SERIAL||</c> becomes a link to the
/// task, and link providers label the links they claim. A second renderer in an
/// extension would have to repeat all of that and keep it right.
/// </remarks>
public interface ISoloMarkdownRenderer
{
    RenderFragment Render(string? markdown, SoloMarkdownOptions? options = null);
}

public sealed record SoloMarkdownOptions
{
    /// <summary>
    /// False to show an image as a link to it. Drawing one sends a request to
    /// wherever its address says, with whatever the address carries, and nobody
    /// has to click. Turn it off for text something other than a person wrote,
    /// after reading what it shouldn't send away.
    /// </summary>
    public bool Images { get; init; } = true;
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class MarkdownEditorActionAttribute : Attribute
{
    public int Order { get; set; }
}

/// <summary>Contributes insertion actions to descriptions and comments (contract 1.10).</summary>
public interface ISoloMarkdownEditorAction
{
    /// <summary>The host omits failed contributors or those that exceed one second.</summary>
    ValueTask<IReadOnlyList<MarkdownEditorButton>> ButtonsAsync(MarkdownEditorContext context, CancellationToken ct);

    /// <summary>Text to replace the selection, or null to leave the editor unchanged.</summary>
    Task<string?> OnChosenAsync(string buttonId, MarkdownEditorContext context, CancellationToken ct);
}

public sealed record MarkdownEditorButton(string Id, string Label)
{
    public string? Icon { get; init; }
}

public sealed record MarkdownEditorContext(Guid ProjectId, MarkdownSurface Surface, Guid EntityId, string? SelectedText);
public enum MarkdownSurface { TaskDescription, EpicDescription, Comment }

[AttributeUsage(AttributeTargets.Class)]
public sealed class MarkdownLinkProviderAttribute : Attribute
{
    public int Order { get; set; }
}

/// <summary>Supplies link labels on each render. Providers control their caches.</summary>
public interface ISoloMarkdownLinkProvider
{
    /// <summary>Claims a URL without I/O.</summary>
    bool Claims(string url);

    /// <summary>Returns plain-text labels by URL. Omitted URLs retain their written labels.</summary>
    ValueTask<IReadOnlyDictionary<string, string>> LabelsAsync(IReadOnlyList<string> urls, CancellationToken ct);
}
