namespace Solo.Api.Services;

/// <summary>
/// Shared validation and magic-byte sniffing for uploaded or proxied images.
/// </summary>
internal static class ImageUploads
{
    public sealed record ValidationResult(byte[]? Bytes, string? ContentType, string? ErrorTitle, string? ErrorDetail);

    /// <summary>
    /// Validates and reads an uploaded <see cref="IFormFile"/> against size, declared type, and magic bytes.
    /// </summary>
    public static async Task<ValidationResult> ReadAsync(
        IFormFile? file,
        long maxBytes,
        string tooLargeDetail,
        IReadOnlyCollection<string> allowedTypes,
        string unsupportedTypeDetail,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            return new(null, null, "No file", "Attach an image file in the 'file' field.");
        }

        if (file.Length > maxBytes)
        {
            return new(null, null, "Too large", tooLargeDetail);
        }

        var contentType = file.ContentType.ToLowerInvariant();
        if (!allowedTypes.Contains(contentType, StringComparer.OrdinalIgnoreCase))
        {
            return new(null, null, "Unsupported type", unsupportedTypeDetail);
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();

        // The declared content type is echoed back on every later GET; check the bytes agree.
        if (!Matches(contentType, bytes))
        {
            return new(null, null, "Not an image", "The file contents don't match the declared image type.");
        }

        return new(bytes, contentType, null, null);
    }

    /// <summary>
    /// Checks whether <paramref name="bytes"/> begin with the signature expected for <paramref name="contentType"/>.
    /// </summary>
    public static bool Matches(string contentType, ReadOnlySpan<byte> bytes) =>
        contentType.ToLowerInvariant() switch
        {
            "image/png" => bytes.StartsWith(PngSignature),
            "image/jpeg" => bytes.StartsWith(JpegSignature),
            "image/gif" => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8),
            "image/webp" => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8),
            "image/svg+xml" => IsXml(bytes),
            _ => false,
        };

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static bool IsXml(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8Bom))
        {
            bytes = bytes[3..];
        }

        var start = 0;
        while (start < bytes.Length && char.IsWhiteSpace((char)bytes[start]))
        {
            start++;
        }

        return start < bytes.Length && bytes[start] == (byte)'<';
    }
}
