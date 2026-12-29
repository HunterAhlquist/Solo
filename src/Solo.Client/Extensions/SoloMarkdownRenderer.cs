using Microsoft.AspNetCore.Components;
using Solo.Client.Components;
using Solo.Shared.Extensibility;

namespace Solo.Client.Extensions;

/// <summary>
/// Hands extensions the component core draws descriptions and comments with,
/// which their assemblies can't reference.
/// </summary>
public sealed class SoloMarkdownRenderer : ISoloMarkdownRenderer
{
    public RenderFragment Render(string? markdown, SoloMarkdownOptions? options = null) => builder =>
    {
        builder.OpenComponent<SoloMarkdown>(0);
        builder.AddComponentParameter(1, nameof(SoloMarkdown.Value), markdown);
        builder.AddComponentParameter(2, nameof(SoloMarkdown.Images), options?.Images ?? true);
        builder.CloseComponent();
    };
}
