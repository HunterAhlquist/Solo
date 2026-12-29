using Microsoft.AspNetCore.Routing;

namespace Solo.AI.Protocol;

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

    // The one the tools can't do without, and as new as the rest of them but the picture.
    private const string Outline = Prefix + "projects/{projectId:guid}/outline";

    private const string Picture = Prefix + "notes/{key}/picture";

    private readonly Lazy<bool> _available = new(() => Has(endpoints, Outline));
    private readonly Lazy<bool> _pictures = new(() => Has(endpoints, Picture));

    public bool Available => _available.Value;

    /// <summary>Whether it also shows what a note embeds, which it does from 1.9.0.</summary>
    public bool Pictures => _available.Value && _pictures.Value;

    private static bool Has(EndpointDataSource endpoints, string route) => endpoints.Endpoints.OfType<RouteEndpoint>()
        .Any(e => string.Equals(e.RoutePattern.RawText?.TrimStart('/'), route, StringComparison.OrdinalIgnoreCase));
}
