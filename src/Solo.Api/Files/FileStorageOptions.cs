namespace Solo.Api.Files;

public sealed class FileStorageOptions
{
    public const string Section = "Files";

    /// <summary>
    /// Where stored files are kept: a mounted volume in a deployment. Unset
    /// means file storage is off, and unlike themes and extensions it has no
    /// default path. A folder nobody mounted is inside the container, and what
    /// people put in it would be gone at the next update.
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>The largest single file.</summary>
    public int MaxFileMB { get; set; } = 500;

    /// <summary>Uploads are refused rather than leave the disk with less than this.</summary>
    public int MinimumFreeGB { get; set; } = 2;

    public long MaxFileBytes => MaxFileMB * 1024L * 1024;

    public long MinimumFreeBytes => MinimumFreeGB * 1024L * 1024 * 1024;
}
