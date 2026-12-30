namespace Solo.Client.Auth;

/// <summary>
/// Validates post-sign-in <c>returnUrl</c> targets so an attacker-crafted link
/// to <c>/signin?returnUrl=…</c> cannot bounce the user off-origin after authenticating.
/// </summary>
public static class SafeReturnUrl
{
    public static string Normalize(string? returnUrl, string? baseUri = null)
    {
        if (string.IsNullOrWhiteSpace(returnUrl) || returnUrl[0] != '/')
        {
            return "/";
        }

        if (returnUrl.Length > 1 && returnUrl[1] is '/' or '\\')
        {
            return "/";
        }

        foreach (var ch in returnUrl)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                return "/";
            }
        }

        var queryOrFragment = returnUrl.IndexOfAny(['?', '#']);
        var pathPart = queryOrFragment >= 0 ? returnUrl.AsSpan(0, queryOrFragment) : returnUrl.AsSpan();
        if (pathPart.Contains('\\'))
        {
            return "/";
        }

        if (IsSignInPath(pathPart))
        {
            return "/";
        }

        if (!string.IsNullOrEmpty(baseUri) && Uri.TryCreate(baseUri, UriKind.Absolute, out var origin))
        {
            if (!Uri.TryCreate(origin, returnUrl, out var resolved)
                || resolved.Scheme != origin.Scheme
                || !string.Equals(resolved.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
                || resolved.Port != origin.Port)
            {
                return "/";
            }
        }

        return returnUrl;
    }

    private static bool IsSignInPath(ReadOnlySpan<char> path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed.Equals("/signin", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("/signin/", StringComparison.OrdinalIgnoreCase);
    }
}
