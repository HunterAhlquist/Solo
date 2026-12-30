using System.Net;
using System.Net.Http.Json;
using Solo.Client.Auth;

namespace Solo.Client.Offline;

public sealed class OfflineCacheHandler(OfflineCache cache, SessionExpiry? expiry = null) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var epoch = await cache.Epoch();
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath.TrimStart('/');
        var eligible = request.Method == HttpMethod.Get && uri.Query.Length == 0 && OfflineCache.Supports(path);
        var cached = eligible ? await cache.Read(path) : null;

        // Signing out can invalidate the account during any interop call, including IsOffline.
        async Task<HttpResponseMessage?> FallbackAsync()
        {
            if (cached is null || epoch != await cache.Epoch()) return null;
            var content = new ByteArrayContent(Convert.FromBase64String(cached.Data));
            if (cached.ContentType is { } type) content.Headers.ContentType = new(type);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        if (cached is not null && await cache.IsOffline() && await FallbackAsync() is { } offline)
        {
            return offline;
        }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (cached is not null) attempt.CancelAfter(TimeSpan.FromSeconds(5));

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, attempt.Token);
        }
        catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            await cache.Network(false);
            return await FallbackAsync() ?? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = JsonContent.Create(new
                {
                    title = "Server unavailable",
                    detail = "Downloaded vaults remain available offline. Reconnect before using online features.",
                }),
            };
        }

        if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
        {
            await cache.Network(false);
            var fallback = await FallbackAsync();
            if (fallback is null) return response;
            response.Dispose();
            return fallback;
        }

        await cache.Network(true);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await cache.Lock(epoch);
            expiry?.NotifyExpired();
        }
        else if (eligible && response.IsSuccessStatusCode)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var stored = new OfflineCache.CachedResponse(Convert.ToBase64String(bytes), response.Content.Headers.ContentType?.MediaType);
            await cache.Write(path, stored, epoch);
        }

        return response;
    }
}
