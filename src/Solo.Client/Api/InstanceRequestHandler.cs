using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace Solo.Client.Api;

/// <summary>Checks the destination before reading the instance cache or attaching credentials.</summary>
internal sealed class InstanceRequestHandler(InstanceConnection instance) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var origin = instance.BaseAddress;
        var target = request.RequestUri;
        if (target is null || target.Scheme != origin.Scheme || target.Port != origin.Port ||
            target.UserInfo.Length != 0 || !target.IdnHost.Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Solo API requests must stay on the instance origin.");
        }

        // Fetch handles redirects after the .NET handlers return control to the browser.
        request.SetBrowserRequestMode(BrowserRequestMode.SameOrigin);
        return base.SendAsync(request, ct);
    }
}
