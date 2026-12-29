namespace Solo.Data.Entities;

/// <summary>
/// A finished file in file storage. The bytes are on disk under the row's id;
/// this is everything else about them.
/// </summary>
/// <remarks>
/// <para>Never modified once stored: an extension that replaces a file stores a
/// new one and points at that. So a failed upload can't damage what was there,
/// and a copy cached under an id never goes stale.</para>
///
/// <para>Not audited. What an upload means — this art was replaced, by whom — is
/// in the rows of the extension that asked for it.</para>
/// </remarks>
public class StoredFile : INotAudited
{
    /// <summary>The id of the upload that made it, which is what makes completing one twice harmless.</summary>
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    /// <summary>
    /// The extension the file belongs to. No foreign key, as for
    /// <see cref="ExtensionGrant"/>: purging an extension deletes its files explicitly.
    /// </summary>
    public required string ExtensionId { get; set; }

    /// <summary>The name it was uploaded under. Never part of a path on the server.</summary>
    public required string Name { get; set; }

    /// <summary>What the bytes were seen to be, not what the uploader said they were.</summary>
    public required string ContentType { get; set; }

    public long Size { get; set; }

    /// <summary>Hex, lower case.</summary>
    public required string Sha256 { get; set; }

    public Guid UploadedBy { get; set; }

    public DateTimeOffset UploadedAt { get; set; }

    /// <summary>
    /// When the daily sweep first found nothing pointing at the file, or null
    /// while something does. Deleted once this is old enough.
    /// </summary>
    public DateTimeOffset? UnreferencedSince { get; set; }
}

/// <summary>
/// An upload that hasn't finished. Which pieces have arrived is not here: each
/// is a file of its own on disk, so the row and the disk can't disagree.
/// </summary>
public class FileUpload : INotAudited
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid ProjectId { get; set; }

    public required string ExtensionId { get; set; }

    public required string Name { get; set; }

    public long Size { get; set; }

    public Guid UserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
