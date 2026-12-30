using Microsoft.JSInterop;
using Solo.Shared.Hubs;

namespace Solo.Client.Api;

/// <summary>
/// Resolves API calls against the page origin and shareable links against the instance.
/// </summary>
public sealed class InstanceConnection
{
    public InstanceConnection(string baseAddress)
    {
        // A trailing slash makes relative Uri composition behave: without it,
        // the last path segment of the base is discarded.
        BaseAddress = new Uri(baseAddress.EndsWith('/') ? baseAddress : baseAddress + '/');
        // Overwritten at startup when the desktop shell answers; see below.
        ExternalAddress = BaseAddress;
    }

    public Uri BaseAddress { get; }

    /// <summary>
    /// The server address to share outside the app. On desktop, <see cref="BaseAddress"/>
    /// points to a local proxy instead.
    /// </summary>
    public Uri ExternalAddress { get; private set; }

    public Uri Resolve(string relativePath) => new(BaseAddress, relativePath.TrimStart('/'));

    /// <summary>As <see cref="Resolve"/>, but against <see cref="ExternalAddress"/>.</summary>
    public Uri ResolveExternal(string relativePath) => new(ExternalAddress, relativePath.TrimStart('/'));

    public Uri HubUri => Resolve(BoardHubConstants.Path);

    /// <summary>
    /// Asks the desktop shell which instance it is pointed at. A no-op on the
    /// web build, where the bridge is absent and the page origin is already the
    /// answer.
    /// </summary>
    /// <remarks>
    /// Called once at startup, before the first render, rather than by whichever
    /// page happens to need it — the answer cannot change without a restart, and
    /// a page should not have to know the shell exists.
    /// </remarks>
    public async Task ResolveExternalAddressAsync(IJSRuntime js)
    {
        try
        {
            var configured = await js.InvokeAsync<string?>("solo.desktop.instanceUrl");
            if (!string.IsNullOrWhiteSpace(configured) &&
                Uri.TryCreate(configured, UriKind.Absolute, out var address))
            {
                ExternalAddress = WithTrailingSlash(address);
            }
        }
        catch (JSException)
        {
            // No bridge, or an older shell that does not answer: the page origin
            // stays the best answer available.
        }
    }

    private static Uri WithTrailingSlash(Uri address) =>
        address.AbsoluteUri.EndsWith('/') ? address : new Uri(address.AbsoluteUri + '/');
}
