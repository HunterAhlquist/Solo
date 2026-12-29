namespace Solo.DesignDocs.Data;

// Artwork made in another app, kept as a file. Path is what notes embed and never changes:
// not when the art is replaced, renamed, or saved as another type of file.
public sealed class ConceptArt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid NoteId { get; set; }
    public Guid VaultId { get; set; }
    public string Title { get; set; } = "";
    public string Path { get; set; } = "";
    // No foreign key: the versions already have one to this row, and both are added at once.
    public Guid CurrentVersionId { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public uint Version { get; set; }
}
public sealed class ConceptArtVersion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ArtId { get; set; }
    // Files in core's storage. ArtFileReferences is what keeps them from being swept.
    public Guid SourceFileId { get; set; }
    public Guid? PreviewFileId { get; set; }
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    // Uploaded over a version its artist hadn't seen, and nobody has chosen between them yet.
    public bool IsConflict { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    // When it was last put aside: replaced, or not chosen in a conflict. The history keeps the last
    // ones by this and not by their age, since an old version can have been the current one all along.
    public DateTimeOffset? LeftAt { get; set; }
}
