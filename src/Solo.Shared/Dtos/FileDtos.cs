using System.ComponentModel.DataAnnotations;

namespace Solo.Shared.Dtos;

/// <summary>Limits of file storage (contract 1.18) that are part of its protocol rather than of an instance's settings.</summary>
public static class FileLimits
{
    public const int NameLength = 255;

    /// <summary>
    /// What an upload is cut into. Well under the 100 MB request body that
    /// Cloudflare's Free and Pro plans allow, and small enough to send again
    /// when a connection drops.
    /// </summary>
    public const int PieceBytes = 8 * 1024 * 1024;
}

/// <summary>A file in file storage, as the API shows it (contract 1.18).</summary>
public sealed record SoloFileDto(
    Guid Id,
    Guid ProjectId,
    string Name,
    string ContentType,
    long Size,
    string Sha256,
    Guid UploadedBy,
    DateTimeOffset UploadedAt);

/// <summary>Starts an upload into file storage, on behalf of an extension that keeps files there.</summary>
public sealed class StartFileUploadRequest
{
    public Guid ProjectId { get; set; }

    [Required, StringLength(64)]
    public string ExtensionId { get; set; } = string.Empty;

    [Required, StringLength(FileLimits.NameLength)]
    public string Name { get; set; } = string.Empty;

    [Range(1, long.MaxValue)]
    public long Size { get; set; }
}

/// <summary>
/// An unfinished upload: what is still to send. Piece <c>n</c> is the bytes from
/// <c>n * PieceSize</c>, <paramref name="PieceSize"/> long except for the last.
/// They can be sent in any order, at once, and more than once.
/// </summary>
/// <param name="Held">
/// What has arrived. Before resuming, compare these with the file at hand: one
/// edited since can be the same size, and sending only its missing pieces would
/// make a file that is half of each.
/// </param>
public sealed record FileUploadDto(
    Guid Id, string Name, long Size, int PieceSize, IReadOnlyList<int> Missing, IReadOnlyList<FilePieceDto> Held);

/// <summary>A piece of an unfinished upload that has arrived. <paramref name="Sha256"/> is hex, lower case.</summary>
public sealed record FilePieceDto(int Number, string Sha256);

/// <summary>
/// Finishes an upload. Says which content the caller means, so that two clients
/// carrying on the same upload with different versions of a file can't finish it
/// as a mixture of both, or take the other's file for their own.
/// </summary>
public sealed class CompleteFileUploadRequest
{
    /// <summary>
    /// The SHA-256 of every piece, in order: what sending it answered with, or
    /// for one that was there already, what the caller compared it to.
    /// </summary>
    [Required]
    public IReadOnlyList<string> Pieces { get; set; } = [];
}

public sealed class FileTicketRequest
{
    /// <summary>What to call the download; the uploaded name when left out.</summary>
    [StringLength(FileLimits.NameLength)]
    public string? Name { get; set; }
}

/// <summary>An app-relative address that downloads one file, once, without a credential.</summary>
public sealed record FileTicketDto(string Url, DateTimeOffset ExpiresAt);

/// <summary>
/// File storage as Admin settings shows it. <paramref name="Problem"/> is why a
/// configured folder can't be used; both it and <paramref name="Directory"/> are
/// null when file storage is off.
/// </summary>
public sealed record FileStorageDto(
    string? Directory,
    string? Problem,
    long MaxFileBytes,
    int FileCount,
    long TotalBytes,
    long? FreeBytes);
