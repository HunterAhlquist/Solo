using System.Net;
using System.Net.Sockets;

namespace Solo.Api;

/// <summary>
/// An <see cref="SocketsHttpHandler"/> that will only connect to public
/// addresses. For the two places the server fetches a URL it did not choose.
/// </summary>
/// <remarks>
/// <para>Those are the SSO <c>picture</c> claim out of an OIDC token
/// (<c>AvatarConstants</c>) and the release manifests an update check reads —
/// including the feed URL a third-party extension names in its own
/// <c>extension.json</c>. On a self-hosted instance the API can reach the
/// database, the container network and the LAN, so an attacker-chosen URL is a
/// way to ask the server to make requests on its behalf.</para>
///
/// <para>The guard sits on the socket rather than on the URL, and that is the
/// whole point: a hostname is resolved to an address and the <em>address</em>
/// is what gets vetted, so it holds for a DNS name pointing at
/// <c>127.0.0.1</c>, for cloud metadata endpoints, and for redirects — which
/// <see cref="HttpClient"/> follows on its own, with no further chance to
/// inspect the target. Checking the URL instead leaves a window between
/// resolving a name and connecting to it.</para>
/// </remarks>
internal static class PublicOnlyHttpHandler
{
    public const int MaxRedirects = 5;

    public static HttpMessageHandler Create() => new HttpsRedirectHandler(CreateSocketHandler());

    internal static SocketsHttpHandler CreateSocketHandler() => new()
    {
        // Pooled outbound fetchers serve unrelated users/feeds and must not share cookies,
        // traverse forward proxies that bypass the socket guard, or silently downgrade redirects.
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var reachable = addresses.Where(address => !TrustedProxies.IsPrivate(address)).ToArray();
            if (reachable.Length == 0)
            {
                throw new HttpRequestException(
                    $"Refusing to fetch from a non-public address ({context.DnsEndPoint.Host}).");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(reachable, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };
}

/// <summary>
/// Follows HTTPS-only redirects up to <see cref="PublicOnlyHttpHandler.MaxRedirects"/>
/// hops, refusing plaintext downgrades and stripping <c>Authorization</c> across origins.
/// </summary>
internal sealed class HttpsRedirectHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        EnsureHttps(request.RequestUri);

        var current = request;
        var ownedRequest = false;
        try
        {
            var redirects = 0;
            while (true)
            {
                var response = await base.SendAsync(current, ct);
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    return response;
                }

                if (redirects >= PublicOnlyHttpHandler.MaxRedirects)
                {
                    response.Dispose();
                    throw new HttpRequestException("Too many redirects.");
                }

                redirects++;

                Uri? nextUri;
                if (location.IsAbsoluteUri)
                {
                    nextUri = location;
                }
                else if (!Uri.TryCreate(current.RequestUri!, location, out nextUri))
                {
                    response.Dispose();
                    throw new HttpRequestException("Refusing to follow a redirect with an invalid location.");
                }
                if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    response.Dispose();
                    throw new HttpRequestException("Refusing to follow a redirect to a non-HTTPS address.");
                }

                var nextMethod = response.StatusCode == HttpStatusCode.SeeOther && current.Method != HttpMethod.Head
                    ? HttpMethod.Get
                    : current.Method;
                var next = CloneForRedirect(current, nextMethod, nextUri);
                response.Dispose();

                if (ownedRequest)
                {
                    current.Dispose();
                }

                current = next;
                ownedRequest = true;
            }
        }
        finally
        {
            if (ownedRequest)
            {
                current.Dispose();
            }
        }
    }

    private static void EnsureHttps(Uri? uri)
    {
        if (uri is null || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpRequestException("Refusing to fetch a non-HTTPS address.");
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static HttpRequestMessage CloneForRedirect(HttpRequestMessage source, HttpMethod method, Uri destination)
    {
        var clone = new HttpRequestMessage(method, destination);
        var sameOrigin = source.RequestUri is not null &&
            string.Equals(source.RequestUri.IdnHost, destination.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            source.RequestUri.Port == destination.Port;

        foreach (var header in source.Headers)
        {
            if (!sameOrigin && string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }
}
