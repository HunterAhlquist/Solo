using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.JSInterop;

namespace Solo.Client.Auth;

/// <summary>
/// Supplies the OIDC <em>ID token</em> for API calls and the SignalR handshake.
///
/// The API validates bearer tokens with <c>ValidAudience = ClientId</c>, which is
/// the ID token's audience — and Google's access tokens are opaque strings, not
/// JWTs, so they could never validate. The ID token is the only thing that works.
///
/// Where it comes from depends on the provider, and only this class needs to know:
/// <list type="bullet">
/// <item>Google Identity Services hands the ID token over directly.</item>
/// <item>For code + PKCE providers, Blazor's <see cref="IAccessTokenProvider"/> only
/// ever exposes the access token, so we read the ID token out of the session store
/// oidc-client writes. Requesting an access token first is what triggers a silent
/// renewal, so the stored ID token we then read is fresh.</item>
/// <item>Inside an app that hosts the client (<see cref="Hosting.HostShell"/>) it is
/// not an ID token at all but the Solo session the app handed over, which the API
/// takes as a bearer credential whatever the provider.</item>
/// </list>
/// </summary>
public sealed class IdTokenProvider(
    IServiceProvider services,
    IJSRuntime js,
    AppConfig config,
    GoogleIdentityService google,
    Hosting.HostShell? shell = null)
{
    public async ValueTask<string?> GetTokenAsync()
    {
        if (shell is { IsHosted: true })
        {
            return await js.InvokeAsync<string?>("solo.session.token");
        }

        if (config.UsesSessionSignIn)
        {
            return await google.GetTokenAsync();
        }

        // Absent when the instance has no OIDC provider configured yet (pre-setup).
        if (services.GetService(typeof(IAccessTokenProvider)) is not IAccessTokenProvider accessTokens)
        {
            return null;
        }

        try
        {
            await accessTokens.RequestAccessToken();
        }
        catch (AccessTokenNotAvailableException)
        {
            // Not signed in, or the session can't be renewed silently. Either way
            // there is no token to attach; the API answers 401 and the router
            // sends the user to sign in.
            return null;
        }

        return await js.InvokeAsync<string?>("solo.auth.idToken");
    }

    /// <summary>
    /// The access token a code + PKCE sign-in holds, for the one thing it is good for
    /// here: the provider's UserInfo, which has the profile picture an Entra ID token
    /// lacks. Null for every other kind of sign-in.
    /// </summary>
    public async ValueTask<string?> GetProviderAccessTokenAsync()
    {
        if (shell is { IsHosted: true } || config.UsesSessionSignIn ||
            services.GetService(typeof(IAccessTokenProvider)) is not IAccessTokenProvider accessTokens)
        {
            return null;
        }

        try
        {
            var result = await accessTokens.RequestAccessToken();
            return result.TryGetToken(out var token) ? token.Value : null;
        }
        catch (AccessTokenNotAvailableException)
        {
            return null;
        }
    }

    /// <summary>Whether requests carry the web app's session cookie (see <see cref="GoogleIdentityService"/>).</summary>
    public async ValueTask<bool> HoldsSessionCookieAsync() =>
        shell is not { IsHosted: true } && config.UsesSessionSignIn && await google.HoldsSessionCookieAsync();
}
