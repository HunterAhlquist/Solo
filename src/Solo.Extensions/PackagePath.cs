using System.Text.RegularExpressions;

namespace Solo.Extensions;

/// <summary>Relative package paths safe to use in URLs and generated CSS.</summary>
public static partial class PackagePath
{
    public static string? Normalize(string raw)
    {
        var path = raw.Replace('\\', '/');
        if (path.StartsWith('/') || !AllowedCharacters().IsMatch(path)) return null;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or "..")) return null;
        return string.Join('/', segments);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._/-]+\z")]
    private static partial Regex AllowedCharacters();
}
