using System.Text.RegularExpressions;
using Solo.DesignDocs.Client;
using Solo.DesignDocs.Contracts;
namespace Solo.DesignDocs.Tests;

public sealed class AttachmentCatalogTests
{
    private static readonly Guid Vault=Guid.NewGuid();
    private static NoteDto Note(Guid id,string name,Guid? folder=null)=>new(id,Vault,folder,name,"","0",[],null,null,1);
    private static ImageDto Image(string path)=>new(Guid.NewGuid(),path,"image/png",4,3,10,1);
    private static SketchDto Sketch(Guid note,string name)=>new(Guid.NewGuid(),note,name,"A4","portrait","dots",null,null,1);

    [Fact]
    public void Embed_targets_skip_code_and_keep_both_embed_forms()
    {
        var markdown="![[a.png|wide]] ![alt](b%20c.webp \"t\")\n`![[inline.png]]`\n```\n![[fenced.png]]\n```\n![[Map.sketch]]";
        Assert.Equal(["a.png|wide","b%20c.webp","Map.sketch"],AttachmentPaths.EmbedTargets(markdown));
        Assert.Equal("b c.webp",AttachmentPaths.Target("b%20c.webp"));Assert.Equal("a.png",AttachmentPaths.Target("a.png|wide"));
    }
    [Fact]
    public void Link_targets_are_names_without_heading_or_alias_and_no_embeds()=>
        Assert.Equal(["Plot","b/Map.md","c","Plot"],NoteMarks.Links("[[Plot]] ![[a.png]] [[b/Map.md#Top|the map]] ![[d|3]][[c|]] [[]] ![[unfinished\nsee [[Plot]]"));

    // The patterns say what the editor reads as an embed or a link, and are too slow for a note made to be.
    private static readonly Regex Embed=new(@"!\[\[([^\]]+)\]\]|!\[[^\]]*\]\((?:<([^>]+)>|([^\s)]+))(?:\s+""[^""]*"")?\)");
    private static readonly Regex Link=new(@"(?<!!)\[\[([^\]#|]+)(?:#[^\]|]*)?(?:\|[^\]]*)?\]\]");
    [Fact]
    public void Marks_are_what_the_patterns_find()
    {
        string[] parts=["!","[","]","(",")","<",">","\"","#","|"," ","\n","a","![[","]]","![","](","[["];
        var random=new Random(4);
        for(var i=0;i<300_000;i++){
            var text=string.Concat(Enumerable.Range(0,random.Next(1,16)).Select(_=>parts[random.Next(parts.Length)]));
            var embeds=Embed.Matches(text).Select(m=>m.Groups[1].Success?m.Groups[1].Value:m.Groups[2].Success?m.Groups[2].Value:m.Groups[3].Value);
            Assert.True(embeds.SequenceEqual(NoteMarks.Embeds(text)),$"embeds of {text}");
            Assert.True(Link.Matches(text).Select(m=>m.Groups[1].Value).SequenceEqual(NoteMarks.Links(text)),$"links of {text}");
        }
    }

    // Every short text of these marks, over and over: some match everywhere, and some look as if they were about to.
    [Fact]
    public void No_note_is_slow_to_read()
    {
        string[] parts=["![","[[","](","<",">","]"," ",")","\"","a","#","|","`","\n```","\n~~~","\n"];
        var random=new Random(5);
        string[] known=["![](<a)","![a](|)![a](<a","![](<","![[","![](a \"","[[","[[a#","[[a#b|","```\n","`a","![](<a> ","[[a]"];
        var units=known.Concat(Enumerable.Range(0,400).Select(_=>string.Concat(Enumerable.Range(0,random.Next(2,9)).Select(_=>parts[random.Next(parts.Length)]))));
        Parallel.ForEach(units,unit=>{
            var note=string.Concat(Enumerable.Repeat(unit,1_000_000/unit.Length));
            var time=System.Diagnostics.Stopwatch.StartNew();
            var found=AttachmentPaths.EmbedTargets(note).Length+NoteMarks.Links(note).Count();
            Assert.True(time.Elapsed<TimeSpan.FromSeconds(5),$"{unit} took {time.Elapsed}, for {found}");
        });
    }
    [Fact]
    public void Owners_come_from_attachment_paths_only()
    {
        var note=Guid.NewGuid();
        Assert.Equal(note,AttachmentPaths.Owner(AttachmentPaths.ForNote(note,"photo.png")));
        Assert.Null(AttachmentPaths.Owner("assets/photo.png"));Assert.Null(AttachmentPaths.Owner("attachments/not-a-key/photo.png"));
    }
    [Fact]
    public void Each_attachment_knows_where_it_is_embedded_and_what_no_note_embeds()
    {
        Guid here=Guid.NewGuid(),other=Guid.NewGuid();
        var mine=Image(AttachmentPaths.ForNote(here,"photo.png"));var lost=Image(AttachmentPaths.ForNote(here,"old.png"));var legacy=Image("art/logo.png");
        var map=Sketch(here,"Map");var flow=Sketch(other,"Flow");var unused=Sketch(other,"Unused");
        var list=new AttachmentListDto([mine,lost,legacy],[map,flow,unused],new Dictionary<Guid,string[]>{
            // The saved copy of this note is stale; the editor's live targets win.
            [here]=["old.png"],
            [other]=["Flow.sketch","logo.png",mine.Path,"Map.sketch"]});
        var tree=new TreeDto(new(Vault,"Design",false,null,1),[],[Note(here,"Here"),Note(other,"Other")]);
        var items=AttachmentCatalog.Build(list,tree,here,[mine.Path+"|300","Map.sketch",flow.Path]).ToDictionary(i=>i.Id);
        Assert.Equal(new HashSet<Guid>{here,other},items[mine.Id].EmbeddedIn.ToHashSet());Assert.Equal([mine.Path+"|300"],items[mine.Id].Targets);
        Assert.Empty(items[lost.Id].EmbeddedIn);Assert.Equal(here,items[lost.Id].OwnerId);
        // Only the owning note resolves a sketch by its bare name.
        Assert.Equal([here],items[map.Id].EmbeddedIn);
        Assert.Equal(new HashSet<Guid>{here,other},items[flow.Id].EmbeddedIn.ToHashSet());Assert.Equal("Other",items[flow.Id].OwnerName);Assert.True(items[flow.Id].InThisNote(here));
        Assert.Empty(items[unused.Id].EmbeddedIn);Assert.False(items[unused.Id].InThisNote(here));
        Assert.Null(items[legacy.Id].OwnerId);Assert.Equal([other],items[legacy.Id].EmbeddedIn);Assert.Equal("4 × 3",items[legacy.Id].Detail);
    }
    [Fact]
    public void An_ambiguous_file_name_embeds_nothing()
    {
        Guid a=Guid.NewGuid(),b=Guid.NewGuid();var first=Image(AttachmentPaths.ForNote(a,"photo.png"));var second=Image(AttachmentPaths.ForNote(b,"photo.png"));
        var tree=new TreeDto(new(Vault,"Design",false,null,1),[],[Note(a,"A"),Note(b,"B")]);
        var items=AttachmentCatalog.Build(new([first,second],[],new Dictionary<Guid,string[]>{[a]=[],[b]=[]}),tree,a,["photo.png"]);
        Assert.All(items,i=>Assert.Empty(i.EmbeddedIn));
    }
}
