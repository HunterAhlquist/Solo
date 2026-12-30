using System.Net;
using System.Net.Http;

namespace Solo.Shared.Extensibility;

/// <summary>
/// Authenticated HTTP client injected into extension client pages, sharing the host's
/// credential, base address, and ProblemDetails handling.
/// </summary>
public interface ISoloClientApi
{
    /// <summary>Resolves a relative path to an absolute URL for in-browser fetches (stylesheets, images).</summary>
    Uri Resolve(string relativePath);

    /// <summary>
    /// Resolves a relative path to the public instance URL for copy/paste into external tools.
    /// Differs from <see cref="Resolve"/> in the desktop shell, which proxies from localhost.
    /// </summary>
    Uri ResolveExternal(string relativePath);

    /// <summary>Sends a GET request and deserializes JSON; throws <see cref="SoloApiException"/> on error.</summary>
    Task<T> GetAsync<T>(string path, CancellationToken ct = default);

    /// <summary>Sends a JSON request and deserializes the response body.</summary>
    Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default);

    /// <summary>Sends a GET request and returns raw bytes and media type (contract 1.10).</summary>
    Task<SoloBinary> GetBytesAsync(string path, CancellationToken ct = default);

    /// <summary>Sends raw bytes and deserializes a JSON response (contract 1.10).</summary>
    Task<T> SendBytesAsync<T>(HttpMethod method, string path, byte[] content, string contentType,
        CancellationToken ct = default);

    /// <summary>
    /// Streams server-sent events as they arrive (contract 1.19). Throws <see cref="SoloApiException"/>
    /// on a non-success status before the first event; cancelling aborts the server request.
    /// </summary>
    // Default body preserves binary compatibility for pre-1.19 wrapper types.
    IAsyncEnumerable<SoloServerEvent> StreamAsync(
        HttpMethod method, string path, object? body = null, CancellationToken ct = default) =>
        throw new NotSupportedException($"{GetType().Name} does not pass on streamed responses.");

    /// <summary>Sends a request whose response body is ignored (for example, 204 No Content).</summary>
    Task SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default);
}

public sealed record SoloBinary(byte[] Content, string? ContentType);

/// <summary>One server-sent event (contract 1.19). <paramref name="Type"/> defaults to <c>"message"</c>.</summary>
public sealed record SoloServerEvent(string Type, string Data);

/// <summary>Non-success API response carrying ProblemDetails metadata.</summary>
public class SoloApiException(HttpStatusCode statusCode, string? title, string? detail)
    : Exception(detail ?? title ?? $"The request failed with status {(int)statusCode}.")
{
    /// <summary>The server's Retry-After delay, when supplied (contract 1.10).</summary>
    public TimeSpan? RetryAfter { get; init; }

    public HttpStatusCode StatusCode { get; } = statusCode;

    public string? Title { get; } = title;

    public string? Detail { get; } = detail;
}
