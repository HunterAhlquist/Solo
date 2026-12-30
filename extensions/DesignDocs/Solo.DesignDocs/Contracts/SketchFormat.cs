namespace Solo.DesignDocs.Contracts;

/// <summary>The pages a sketch can be drawn on. The page dialog offers these, and the server takes no others.</summary>
public static class SketchFormat
{
    public static readonly IReadOnlyList<string> PageSizes = ["A3", "A4", "A5", "Letter"];
    public static readonly IReadOnlyList<string> Orientations = ["portrait", "landscape"];
    public static readonly IReadOnlyList<string> Patterns = ["empty", "grid", "notebook", "dots"];

    public static bool IsValid(string? pageSize, string? orientation, string? pattern) =>
        PageSizes.Contains(pageSize) && Orientations.Contains(orientation) && Patterns.Contains(pattern);
}
