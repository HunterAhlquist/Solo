namespace Solo.Extensibility;

/// <summary>
/// The files this extension keeps in the instance's file storage (contract
/// 1.18). Inject it with <c>[FromKeyedServices("your-id")]</c>, as for
/// <see cref="IExtensionFieldStore"/>.
/// </summary>
/// <remarks>
/// <para>For files people replace as a whole and that are too large for a
/// column. The browser uploads one with <c>solo.files.upload</c>, which hands
/// back its id; send that id to your own endpoint, check it with
/// <see cref="GetAsync"/>, and keep it in your own table.</para>
///
/// <para>A file never changes. To replace one, upload another and point at that
/// instead. There is deliberately no delete: your rows and core's files can't
/// share a transaction, and your rows also go through cascades you never see.
/// Stop referring to a file, and core deletes it about a week later — which it
/// knows by asking your <see cref="ISoloFileReferences"/>, so you have to
/// register one before anything can be uploaded for you.</para>
/// </remarks>
public interface ISoloFiles
{
    /// <summary>
    /// False when the instance has no working file storage, which is how an
    /// instance starts out: it takes a volume the operator sets up. Hide what
    /// needs it.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>The largest file this instance takes.</summary>
    long MaxFileBytes { get; }

    /// <summary>
    /// The file, or null unless it is this extension's, in this project, and the
    /// caller can read the project. Before you point a row at a file someone
    /// uploaded, also check that <see cref="SoloFile.UploadedBy"/> is the caller.
    /// </summary>
    Task<SoloFile?> GetAsync(Guid projectId, Guid fileId, CancellationToken ct = default);

    /// <summary>The file's bytes, on the same terms as <see cref="GetAsync"/>. The caller disposes the stream.</summary>
    Task<Stream?> OpenReadAsync(Guid projectId, Guid fileId, CancellationToken ct = default);
}

/// <summary>A stored file.</summary>
/// <param name="Name">The name it was uploaded under, which is the uploader's to choose. Not a path.</param>
/// <param name="ContentType">
/// What the bytes were seen to be: <c>image/png</c>, <c>image/jpeg</c> or
/// <c>image/webp</c>, and <c>application/octet-stream</c> for everything else.
/// </param>
/// <param name="Sha256">Hex, lower case.</param>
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
/// Tells core which stored files an extension still uses (contract 1.18).
/// Register it with <c>services.AddFileReferences&lt;T&gt;()</c>.
/// </summary>
/// <remarks>
/// Called by a daily sweep, outside any request and with no caller: read your
/// own tables, not <see cref="ISoloQuery"/>. A file you leave out of the answer
/// for seven days is deleted, so answer for every row that holds an id, old
/// versions included. If you throw, or the extension isn't loaded, nothing of
/// yours is deleted that day.
/// </remarks>
public interface ISoloFileReferences
{
    /// <summary>Those of <paramref name="fileIds"/> that any of your rows refers to.</summary>
    Task<IReadOnlySet<Guid>> InUseAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken ct);
}

/// <summary>Records the references type so the host can tell whose it is without creating one.</summary>
public sealed record FileReferencesRegistration(Type ReferencesType);
