namespace Solo.DesignDocs.Contracts;

// One stored version of an artwork. Name is what its file was uploaded as; FileId and
// PreviewFileId are ids in Solo's file storage. The size in pixels is the preview's.
public sealed record ArtVersionDto(Guid Id,Guid FileId,Guid? PreviewFileId,string Name,long Size,int? Width,int? Height,Guid CreatedBy,DateTimeOffset CreatedAt);
// Conflicts are the versions sent by someone who hadn't seen the current one yet, until
// anyone chooses between them.
public sealed record ArtDto(Guid Id,Guid NoteId,string Title,string Path,ArtVersionDto Current,IReadOnlyList<ArtVersionDto> Conflicts,uint Version)
{
    // What every download of it is called: the title people see, with the type of the version.
    public string FileName {get;init;} = Title + ArtNames.Extension(Current.Name);
}
// Available is false when the instance has no file storage: what is there can still be listed.
public sealed record ArtListDto(bool Available,long MaxFileBytes,IReadOnlyList<ArtDto> Art);
// Path is where a device that was out of reach has embedded it already. Otherwise the instance chooses.
public sealed record NewArt(Guid FileId,Guid? PreviewFileId,string? Path=null);
// Again: BaseVersionId is what this person's save before this one became, from an app they still
// have it open in. People press Save often, and each one shouldn't push out an older version.
public sealed record NewArtVersion(Guid FileId,Guid? PreviewFileId,Guid BaseVersionId,bool Again=false);
public sealed record ArtTitle(string Title,uint Version);
public sealed record ArtChoice(Guid VersionId,Guid BaseVersionId);
public sealed record ArtChange(Guid Id,string Path);

public static class ArtNames
{
    // Including the dot. An unusual ending is part of the name rather than a type.
    public static string Extension(string name)
    {
        var dot=name.LastIndexOf('.');
        return dot>0&&name.Length-dot is >1 and <=11&&name.AsSpan(dot+1).ContainsAnyExcept(Letters)==false?name[dot..].ToLowerInvariant():"";
    }
    // A title is part of a path and of an embed, so it can't hold what either treats as syntax.
    public static string Title(string name)
    {
        var title=new string(name[..^Extension(name).Length].Select(c=>char.IsControl(c)||"/\\:#[]|".Contains(c)?'-':c).ToArray()).Trim();
        if(title.Length>200)title=title[..200].Trim();
        return title is "" or "." or ".."?"Concept art":title;
    }
    private static readonly System.Buffers.SearchValues<char> Letters=System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
}
