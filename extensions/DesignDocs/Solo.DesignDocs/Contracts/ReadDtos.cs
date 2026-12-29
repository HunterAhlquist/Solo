namespace Solo.DesignDocs.Contracts;

// Every design doc in a project with its notes, without their text. Length is the note's, in characters.
public sealed record OutlineDto(IReadOnlyList<OutlineVaultDto> Vaults);
public sealed record OutlineVaultDto(Guid Id, string Name, bool IsClosed, IReadOnlyList<OutlineNoteDto> Notes);
public sealed record OutlineNoteDto(Guid Id, string Path, string Url, int Length, DateTimeOffset? LastEditedAt);

// More says that further notes matched than were asked for.
public sealed record NoteSearchDto(IReadOnlyList<NoteMatchDto> Notes, bool More);
public sealed record NoteMatchDto(Guid Id, Guid VaultId, string Vault, bool IsClosed, string Path, string Url,
    IReadOnlyList<NoteSnippetDto> Snippets);
// Offset is where the snippet starts, for reading on from there.
public sealed record NoteSnippetDto(int Offset, string Text);

// One piece of a note. NextOffset is null at the end. MayBeBehind says that someone's edits
// were not in the saved text yet when it was read.
public sealed record NoteTextDto(Guid Id, string Path, string Url, Guid VaultId, string Vault, bool IsClosed,
    Guid ProjectId, string ProjectAlias, IReadOnlyList<TextHeadingDto> Headings, int Offset, int? NextOffset,
    int TotalLength, string Text, bool MayBeBehind, DateTimeOffset? LastEditedAt);
public sealed record TextHeadingDto(int Level, string Text, int Offset);

// What a note shows in place of an embed. Kind is "image", "sketch" or "concept art", and Text what a
// sketch's text boxes say, in no order: the picture has them too, but not every alphabet.
public sealed record NotePictureDto(Guid NoteId, string Path, string Url, Guid ProjectId, string Name, string Kind,
    string ContentType, int Width, int Height, IReadOnlyList<string> Text, byte[] Data);
