using Solo.DesignDocs.Client;
using Solo.DesignDocs.Contracts;

namespace Solo.DesignDocs.Tests;

// The same cases as the app for iPhone, iPad and Mac has in NoteFilesTests.swift.
public sealed class NoteFileUsesTests
{
    private static readonly NoteFileUse Image=NoteFileUse.Image,Concept=NoteFileUse.Art;
    private static ArtVersionDto Version(string name)=>new(Guid.NewGuid(),Guid.NewGuid(),null,name,5,null,null,Guid.NewGuid(),DateTimeOffset.UtcNow);
    private static readonly Guid Here=Guid.NewGuid();
    private static ArtDto Art(string title,string type,Guid? note=null)=>new(Guid.NewGuid(),note??Here,title,$"attachments/x/{title}.art",Version($"{title}.{type}"),[],1);
    private static NoteFileUse New(ArtDto art)=>NoteFileUse.Replace(art.Id);
    private static NoteFileToAdd File(string name,long size=10,bool? image=null)=>new(1,name,size,image??ArtNames.Extension(name) is ".png" or ".tiff" or ".heic");
    private static IReadOnlyList<NoteFileUse> Offered(string name,ArtDto[]? art=null,long size=10,bool pictured=true,bool available=true,long limit=100)=>
        NoteFileUses.Offered(File(name,size),pictured,new(available,limit,art??[]),Here);

    [Fact]
    public void A_file_is_offered_as_what_it_most_likely_is()
    {
        Assert.Equal([Image,Concept],Offered("Boss.png"));Assert.Equal([Concept],Offered("Boss.PSD"));Assert.Equal([Concept,Image],Offered("Boss.tiff"));
        Assert.Equal([Concept],Offered("Boss.procreate",pictured:false));Assert.Equal([Concept],Offered("Boss.png",pictured:false));Assert.Equal([Concept],Offered("Notes.pdf"));
    }
    [Fact]
    public void Art_of_the_same_name_is_replaced_by_what_it_is_kept_as()
    {
        ArtDto drawn=Art("Boss","psd"),painted=Art("Boss","png"),other=Art("Ogre","psd"),clip=Art("Boss","clip");
        Assert.Equal([New(drawn),Concept],Offered("boss.psd",[drawn,other]));Assert.Equal([New(drawn),Concept],Offered("Boss.kra",[drawn]));
        Assert.Equal([Image,Concept,New(drawn)],Offered("Boss.png",[drawn]));Assert.Equal([New(painted),Image,Concept],Offered("Boss.png",[painted]));
        Assert.Equal(New(clip),Offered("Boss.clip",[drawn,clip])[0]);
    }
    [Fact]
    public void Two_files_are_not_both_the_next_version_of_one_artwork()
    {
        var drawn=Art("Boss","psd");IReadOnlyList<NoteFileUse> offers=[New(drawn),Concept];
        Assert.Equal([Concept,Concept],NoteFileUses.Settled([(offers,null),(offers,null)]));Assert.Equal([Concept,New(drawn)],NoteFileUses.Settled([(offers,null),(offers,New(drawn))]));
        Assert.Equal([null],NoteFileUses.Settled([([],null)]));
    }
    [Fact]
    public void Art_that_shares_a_title_is_never_replaced_by_guess_and_can_be_told_apart()
    {
        ArtDto one=Art("Boss","psd"),two=Art("Boss","psd"),clip=Art("Boss","clip");
        Assert.Equal([Concept,New(one),New(two)],Offered("Boss.psd",[one,two]));Assert.Equal([Concept,New(one),New(clip)],Offered("Boss.kra",[one,clip]));
        two=two with{NoteId=Guid.NewGuid()};clip=clip with{NoteId=Guid.NewGuid()};
        var labels=new[]{one,two,clip}.Select(a=>NoteFileUses.Label(a,[one,two,clip],Here,id=>id==Here?"Ogres":id==two.NoteId?"Trolls":null)).ToList();
        Assert.Equal(["“Boss.psd” in Ogres","“Boss.psd” in Trolls","“Boss.clip”"],labels);Assert.Equal("“Boss”",NoteFileUses.Label(one,[one],Here,_=>"Ogres"));
        Assert.Contains(", changed ",NoteFileUses.Label(one,[one,two],Here,_=>null));
    }
    // The whole vault's art can be replaced from any note, but not without being asked for.
    [Fact]
    public void Art_of_another_note_is_only_replaced_when_that_is_chosen()
    {
        ArtDto own=Art("Boss","kra"),far=Art("Boss","psd",Guid.NewGuid()),painted=Art("Boss","png",Guid.NewGuid());
        Assert.Equal([Concept,New(far)],Offered("Boss.psd",[far]));Assert.Equal([Image,Concept,New(painted)],Offered("Boss.png",[painted]));
        Assert.Equal([New(own),Concept,New(far)],Offered("Boss.psd",[far,own]));Assert.Equal("“Boss” in Trolls",NoteFileUses.Label(far,[far],Here,_=>"Trolls"));
    }
    [Fact]
    public void A_choice_that_is_gone_is_not_exchanged_for_another()
    {
        ArtDto one=Art("Boss","psd"),two=Art("Boss","psd");var offers=Offered("Boss.psd",[two]);
        Assert.Equal(New(two),offers[0]);Assert.Equal([null],NoteFileUses.Settled([(offers,New(one))]));Assert.Equal([Concept],NoteFileUses.Settled([(offers,Concept)]));
    }
    [Fact]
    public void Without_concept_art_there_are_still_pictures()
    {
        Assert.Equal([Image],Offered("Boss.png",available:false));Assert.Empty(Offered("Boss.psd",available:false));
        Assert.Equal([Image],NoteFileUses.Offered(File("Boss.png"),true,null,Here));Assert.Empty(NoteFileUses.Offered(File("Boss.psd"),true,null,Here));
        Assert.Contains("file storage",NoteFileUses.Refusal(File("Boss.psd"),new(false,0,[])));Assert.Contains("hasn’t said",NoteFileUses.Refusal(File("Boss.psd"),null));
    }
    [Fact]
    public void What_is_too_large_or_empty_or_a_folder_is_not_offered()
    {
        Assert.Empty(Offered("Boss.psd",size:101));Assert.Equal([Image],Offered("Boss.png",size:101));Assert.Equal([Concept],Offered("Boss.psd",size:101,limit:0));Assert.Empty(Offered("Boss.png",size:0));
        var list=new ArtListDto(true,500_000_000,[]);var folder=new NoteFileToAdd(1,"Boss",96,false,true);Assert.Empty(NoteFileUses.Offered(folder,false,list,Here));
        Assert.Equal("A folder can’t be added.",NoteFileUses.Refusal(folder,list));Assert.Equal("This file is empty.",NoteFileUses.Refusal(File("a.png",0),list));Assert.Contains("500 MB",NoteFileUses.Refusal(File("a.psd",600_000_000),list));
    }
    [Fact]
    public void What_is_replaced_is_the_version_that_was_shown()
    {
        var shown=Art("Boss","psd");ArtVersionDto other=Version("Boss.psd"),mine=Version("Boss.psd"),next=Version("Boss.psd");
        ArtStep[] before=[new(shown.Current.Id,other)];var seen=new SeenArt();
        seen.See([shown],before);seen.See([shown with{Current=other}],before);
        Assert.Equal(shown.Current,seen.Version(shown with{Current=other},before));
        // One's own uploads that end meanwhile are gone on from, but not past what someone does then.
        ArtStep[] steps=[..before,new(shown.Current.Id,mine),new(mine.Id,next)];
        Assert.Equal(next,seen.Version(shown with{Current=next},steps));Assert.Equal(next,seen.Version(shown with{Current=mine},steps));
        Assert.Equal(shown.Current,seen.Version(shown with{Current=next},[..before,new(other.Id,next)]));
    }
}
