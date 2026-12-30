namespace Solo.Api;

internal static class BoundedHttpContent
{
    /// <summary>
    /// Reads <paramref name="content"/> into memory up to <paramref name="maxBytes"/>.
    /// Returns <see langword="null"/> if the declared or streamed length exceeds the limit.
    /// </summary>
    public static async Task<byte[]?> ReadBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(16 * 1024, Math.Max(1, maxBytes))];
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

    /// <summary>Slices past a leading UTF-8 BOM so byte-based System.Text.Json APIs match stream deserialization.</summary>
    public static ReadOnlyMemory<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsMemory(3)
            : bytes;
}
