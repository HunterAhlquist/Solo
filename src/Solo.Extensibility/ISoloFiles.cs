namespace Solo.Extensibility;

/// <summary>
/// Keyed service (<c>[FromKeyedServices("your-id")]</c>) for reading immutable files
/// uploaded through <c>solo.files.upload</c> (contract 1.18). Requires registering an
/// <see cref="ISoloFileReferences"/> implementation so unreferenced files are swept after 7 days.
/// </summary>
public interface ISoloFiles
{
    /// <summary>False when file storage is not configured on this instance.</summary>
    bool IsAvailable { get; }

    /// <summary>Maximum allowed upload size in bytes.</summary>
    long MaxFileBytes { get; }

    /// <summary>
    /// Returns file metadata if the file belongs to this extension and project and is readable
    /// by the caller; otherwise null. Verify <see cref="SoloFile.UploadedBy"/> before attaching.
    /// </summary>
    Task<SoloFile?> GetAsync(Guid projectId, Guid fileId, CancellationToken ct = default);

    /// <summary>Opens a read stream for the file under the same access checks as <see cref="GetAsync"/>.</summary>
    Task<Stream?> OpenReadAsync(Guid projectId, Guid fileId, CancellationToken ct = default);
}

/// <summary>Metadata for a stored file.</summary>
/// <param name="Name">Uploader-supplied filename (not a path).</param>
/// <param name="ContentType">Sniffed media type (<c>image/png</c>, <c>image/jpeg</c>, <c>image/webp</c>, or <c>application/octet-stream</c>).</param>
/// <param name="Sha256">Lower-case hex SHA-256 digest.</param>
public sealed record SoloFile(
    Guid Id,
    Guid ProjectId,
    string Name,
    string ContentType,
    long Size,
    string Sha256,
    Guid UploadedBy,
    DateTimeOffset UploadedAt);

/// <summary>
/// Reports which stored file ids this extension still references during the daily sweep (contract 1.18).
/// Register with <c>services.AddFileReferences&lt;T&gt;()</c>. Runs without an HTTP caller; query your own tables.
/// </summary>
public interface ISoloFileReferences
{
    /// <summary>Returns the subset of <paramref name="fileIds"/> still referenced by this extension.</summary>
    Task<IReadOnlySet<Guid>> InUseAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken ct);
}

/// <summary>Records the references type so the host can tell whose it is without creating one.</summary>
public sealed record FileReferencesRegistration(Type ReferencesType);
