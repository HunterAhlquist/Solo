using Microsoft.JSInterop;

namespace Solo.Client.Auth;

/// <summary>
/// Lends scripts the credential API calls carry, for the requests that can't go
/// through .NET: a stored file sent or read that way would be held whole in
/// WebAssembly memory (see <c>js/files.js</c>).
/// </summary>
/// <remarks>
/// Asked for each request rather than read out of storage by the script, since
/// with a code + PKCE provider it is this side that renews an ID token about to
/// run out, and a large upload outlasts one.
/// </remarks>
public sealed class BrowserCredential(IdTokenProvider tokens, SessionExpiry expiry, IJSRuntime js) : IDisposable
{
    private DotNetObjectReference<BrowserCredential>? _self;

    public async Task ConnectAsync()
    {
        _self ??= DotNetObjectReference.Create(this);
        try
        {
            await js.InvokeVoidAsync("solo.files.connect", _self);
        }
        catch (JSException)
        {
            // A cached page can boot without the script. Transfers fail then,
            // which is no reason for the rest of the app not to start.
        }
    }

    /// <summary>The bearer token, or null when the web app's cookie is what signs requests in.</summary>
    [JSInvokable]
    public async Task<string?> GetToken() => await tokens.GetTokenAsync() is { Length: > 0 } token ? token : null;

    /// <summary>The instance refused it, which <see cref="IdTokenMessageHandler"/> can't see from here.</summary>
    [JSInvokable]
    public void Refused() => expiry.NotifyExpired();

    public void Dispose() => _self?.Dispose();
}
