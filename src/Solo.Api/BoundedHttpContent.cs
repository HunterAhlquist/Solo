namespace Solo.Api;

/// <summary>
/// Reads an <see cref="HttpContent"/> body up to a hard byte ceiling so an
/// oversized or streaming outbound response cannot exhaust server memory.
/// </summary>
public static class BoundedHttpContent
{
    public static async Task<byte[]?> ReadBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(16 * 1024, maxBytes)];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
