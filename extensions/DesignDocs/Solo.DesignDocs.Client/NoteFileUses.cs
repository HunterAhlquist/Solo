using Solo.DesignDocs.Contracts;
namespace Solo.DesignDocs.Client;

// Files on their way into a note: dropped on it, pasted, or chosen with the palette's one button
// for them. Whatever way they came, the same dialog says what each is about to become, and
// nothing is sent until the person says so. The app for iPhone, iPad and Mac has the same rules
// (NoteFiles.swift); keep the two alike.

public enum NoteFileKind { Image, Art, Replace }
// ArtId is the art a file is to be the next version of.
public readonly record struct NoteFileUse(NoteFileKind Kind,Guid? ArtId=null)
{
    public static readonly NoteFileUse Image=new(NoteFileKind.Image),Art=new(NoteFileKind.Art);
    public static NoteFileUse Replace(Guid art)=>new(NoteFileKind.Replace,art);
}
// What the script has. Image is whether its type is a picture's; Folder, that it is no file at all.
public sealed record NoteFileToAdd(int Key,string Name,long Size,bool Image,bool Folder=false);
// What the script is told: "image", "art", or "replace" with the art as it was shown.
public sealed record NoteFileChoice(int Key,string Use,ReplacedArt? Replacing=null);
public sealed record ReplacedArt(Guid Id,ReplacedVersion Current);
public sealed record ReplacedVersion(Guid Id,Guid? PreviewFileId);
// What was put in the place of which version from here. Nobody else's came between.
public sealed record ArtStep(Guid From,ArtVersionDto To);

public static class NoteFileUses
{
    // Files only an art app opens again. A picture made of one would leave the file itself behind, so
    // that isn't offered. A TIFF can be either.
    private static readonly HashSet<string> ArtOnly=[".psd",".psb",".kra",".ora",".procreate",".clip",".af",".afphoto",".afdesign",".xcf"];
    private static readonly HashSet<string> Layered=[..ArtOnly,".tif",".tiff"];
    public static bool Fits(string title,string name)=>string.Equals(title,ArtNames.Title(name),StringComparison.CurrentCultureIgnoreCase);

    // What a file can be added as, the likeliest first. Only art of the note itself, `here`, is ever the likeliest: another
    // note's of the same name may be of something else altogether, and is there to be chosen. `pictured` is whether a picture could be read from it;
    // `list` is null until the instance has said what it has and takes.
    public static IReadOnlyList<NoteFileUse> Offered(NoteFileToAdd file,bool pictured,ArtListDto? list,Guid here)
    {
        if(file.Folder||file.Size<=0)return [];
        var type=ArtNames.Extension(file.Name);var picture=pictured&&file.Image&&!ArtOnly.Contains(type);
        if(list is not {Available:true}||list.MaxFileBytes>0&&file.Size>list.MaxFileBytes)return picture?[NoteFileUse.Image]:[];
        var named=list.Art.Where(a=>Fits(a.Title,file.Name)).ToList();var own=named.Where(a=>a.NoteId==here).ToList();var same=own.Where(a=>ArtNames.Extension(a.Current.Name)==type).ToList();
        // A plain picture called what the art is may only be a picture of it, unless pictures are what the art is kept as.
        var fitting=same.Count>0?same:picture?[]:own;
        // Where more than one fits, which of them is for the person to say.
        var likely=fitting.Count==1?fitting:[];
        var defaults = new List<NoteFileUse>();
        if (picture && Layered.Contains(type))
        {
            defaults.Add(NoteFileUse.Art);
            defaults.Add(NoteFileUse.Image);
        }
        else if (picture)
        {
            defaults.Add(NoteFileUse.Image);
            defaults.Add(NoteFileUse.Art);
        }
        else
        {
            defaults.Add(NoteFileUse.Art);
        }
        return [..likely.Select(a=>NoteFileUse.Replace(a.Id)), ..defaults, ..named.Except(likely).Select(a=>NoteFileUse.Replace(a.Id))];
    }

    // What each of several files is to be: what was chosen for it, or else the likeliest. One artwork that
    // several files could be the next version of is replaced by none of them unless somebody says by which.
    // A choice that can no longer be had is null and not the next best thing: the vault changes while this
    // is asked, and what was agreed to was that one.
    public static IReadOnlyList<NoteFileUse?> Settled(IReadOnlyList<(IReadOnlyList<NoteFileUse> Offered,NoteFileUse? Chosen)> files)
    {
        var wanted=files.Select(f=>f.Chosen??First(f.Offered)).ToList();
        return files.Select((file,index)=>{
            if(file.Chosen is {} chosen)return file.Offered.Contains(chosen)?chosen:(NoteFileUse?)null;
            var use=wanted[index];if(use is not {Kind:NoteFileKind.Replace}||wanted.Count(w=>w==use)<2)return use;
            return First(file.Offered.Where(o=>o.Kind!=NoteFileKind.Replace));
        }).ToList();
    }
    private static NoteFileUse? First(IEnumerable<NoteFileUse> uses){foreach(var use in uses)return use;return null;}

    // What to call an artwork a file could replace. Titles need not differ: where another has the same one,
    // what else is known of it is said too. So is the note of one that isn't `here`.
    public static string Label(ArtDto art,IReadOnlyList<ArtDto> all,Guid here,Func<Guid,string?> note)
    {
        var twins=all.Where(a=>a.Id!=art.Id&&string.Equals(a.Title,art.Title,StringComparison.CurrentCultureIgnoreCase)).ToList();
        string In(ArtDto a)=>note(a.NoteId) is {} name?$" in {name}":"";
        if(twins.Count==0)return $"“{art.Title}”"+(art.NoteId==here?"":In(art));
        string Known(ArtDto a)=>$"“{a.FileName}”"+In(a);
        var label=Known(art);return twins.Any(a=>Known(a)==label)?$"{label}, changed {art.Current.CreatedAt.ToLocalTime():G}":label;
    }

    // Why a file can't be added as anything.
    public static string Refusal(NoteFileToAdd file, ArtListDto? list)
    {
        if (file.Folder) return "A folder can’t be added.";
        if (file.Size <= 0) return "This file is empty.";
        if (list is null) return "This file can only be added as concept art, and Solo hasn’t said yet whether it takes any.";
        if (!list.Available) return "This file can only be added as concept art, which needs file storage. A super admin can turn it on.";
        return $"This file is larger than the {AttachmentCatalog.FileSize(list.MaxFileBytes)} this instance takes.";
    }
}

// Which version of each artwork somebody has seen, so that a file is never sent as if it had been made
// from one that came later.
public sealed class SeenArt
{
    private readonly Dictionary<Guid,(ArtVersionDto Version,int Steps)> _seen=[];
    // What becomes the current version later doesn't count as seen, for nothing says that it did: not even one
    // that this person made, which somebody else may have gone back to.
    public void See(IEnumerable<ArtDto> art,IReadOnlyList<ArtStep> steps){foreach(var one in art)_seen.TryAdd(one.Id,(one.Current,steps.Count));}
    // The version that was shown, or that this person's own uploads since have put in its place. Sent from
    // there, the instance keeps what came from anyone else beside the new one, and not under it.
    public ArtVersionDto Version(ArtDto art,IReadOnlyList<ArtStep> steps)=>
        _seen.TryGetValue(art.Id,out var seen)?steps.Skip(seen.Steps).Aggregate(seen.Version,(now,step)=>step.From==now.Id?step.To:now):art.Current;
}
