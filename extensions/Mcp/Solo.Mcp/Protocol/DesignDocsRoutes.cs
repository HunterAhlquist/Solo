using Microsoft.AspNetCore.Routing;

namespace Solo.Mcp.Protocol;

/// <summary>
/// Whether this instance has a Design Docs that can be read here.
/// </summary>
/// <remarks>
/// <para>Design Docs is another package, which an instance may not have, or may have in a version from
/// before it offered these endpoints. Asking for the route itself answers both at once, with no version
/// to compare and no request that could fail. It also keeps the two packages strangers: neither
/// references the other, and either can be removed.</para>
///
/// <para>Read once. The host loads extensions at startup only, so the answer can't change while it
/// runs. Lazily, because this is built before the host has mapped its endpoints.</para>
/// </remarks>
public sealed class DesignDocsRoutes(EndpointDataSource endpoints)
{
    public const string Prefix = "api/ext/design-docs/";

    // The one the tools can't do without, and as new as the rest of them.
    private const string Outline = Prefix + "projects/{projectId:guid}/outline";

    private readonly Lazy<bool> _available = new(() => endpoints.Endpoints.OfType<RouteEndpoint>()
        .Any(e => string.Equals(e.RoutePattern.RawText?.TrimStart('/'), Outline, StringComparison.OrdinalIgnoreCase)));

    public bool Available => _available.Value;
}
