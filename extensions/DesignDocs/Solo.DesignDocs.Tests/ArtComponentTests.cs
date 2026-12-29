using System.Net;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Solo.Client.State;
using Solo.DesignDocs.Client;
using Solo.DesignDocs.Contracts;
using Solo.Shared;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;

namespace Solo.DesignDocs.Tests;

public sealed class ArtComponentTests : ComponentTestBase
{
    private sealed class Drawer : ISoloTaskDrawer
    {
        public Task OpenAsync(Guid id,CancellationToken ct=default)=>Task.CompletedTask;
        public event Action<TaskDrawerChange>? Changed{add{}remove{}}
        public event Action? Closed{add{}remove{}}
    }
    private static readonly JsonSerializerOptions Web=new(JsonSerializerDefaults.Web);
    private readonly Guid _project=Guid.NewGuid(),_vault=Guid.NewGuid(),_note=Guid.NewGuid(),_me=Guid.NewGuid(),_ana=Guid.NewGuid();
    private readonly FakeLiveTopics _live=new();private readonly StubHttp _http=new();
    private ArtDto _art=null!;private BunitJSModuleInterop _js=null!;private IRenderedComponent<MudBlazor.MudDialogProvider> _dialogs=null!;
    private string Root=>$"/api/ext/design-docs/projects/{_project}/vaults/{_vault}";
    private ArtVersionDto Version(Guid by,string name="Boss.psd",Guid? preview=null)=>new(Guid.NewGuid(),Guid.NewGuid(),preview??Guid.NewGuid(),name,1_500_000,10,8,by,DateTimeOffset.UtcNow);
    private IRenderedComponent<NoteEditor> Mount(bool canWrite=true,bool available=true,bool admin=false,Action? routes=null)
    {
        Sample();routes?.Invoke();
        _http.RouteJson("api/users/me",new UserDto(_me,"alex@example.test","Alex",null,admin));
        _http.Route("colors",HttpStatusCode.OK,()=>new ColorDto(Guid.NewGuid(),0),HttpMethod.Post);_http.Route("colors",HttpStatusCode.OK,()=>Array.Empty<ColorDto>(),HttpMethod.Get);
        _http.Route($"vaults/{_vault}/art",HttpStatusCode.OK,()=>new ArtListDto(available,500,[_art]),HttpMethod.Get);
        _http.Route($"vaults/{_vault}/attachments",HttpStatusCode.OK,()=>new AttachmentListDto([],[],new Dictionary<Guid,string[]>()){Art=[_art]},HttpMethod.Get);
        _http.RouteJson($"vaults/{_vault}",new TreeDto(new(_vault,"Design",false,null,1),[],[new(_note,_vault,null,"Note","","0",[],null,null,1)]));
        _http.RouteJson($"api/projects/{_project}",new{id=_project,name="Game",members=new[]{new{id=Guid.NewGuid(),userId=_ana,email="ana@example.test",displayName="Ana"}}});
        Services.AddSingleton<ISoloClientApi>(_http.CreateClient());Services.AddSingleton<ISoloLiveTopics>(_live);
        Services.AddScoped<ISoloTaskPicker,TaskPickerService>();Services.AddSingleton<ISoloTaskDrawer>(new Drawer());Services.AddScoped<ISoloContextMenu>(sp=>sp.GetRequiredService<ContextMenuService>());
        _js=JSInterop.SetupModule(_=>true).SetupModule("mountEditor",_=>true);_dialogs=Render<MudBlazor.MudDialogProvider>();
        var cut=Render<NoteEditor>(p=>p.Add(x=>x.ProjectId,_project).Add(x=>x.CanWrite,canWrite).Add(x=>x.Note,new(_note,_vault,null,"Note","","0",[],null,null,1)));
        cut.WaitForState(()=>_live.Held.Any(h=>h.Topic==DocTopics.Vault(_vault)));
        cut.WaitForState(()=>_js.Invocations.Any(i=>i.Identifier=="artChanged"));return cut;
    }
    private ArtDto Sample()=>_art??=new(Guid.NewGuid(),_note,"Ogre",AttachmentPaths.ForNote(_note,"Boss.art"),Version(_ana,"Boss.kra"),[],4);
    [Fact]
    public async Task One_button_opens_the_file_picker_for_images_and_art()
    {
        var cut=Mount(available:false);await cut.Find("[aria-label=\"Add image or art\"]").ClickAsync(new());Assert.Contains(_js.Invocations,i=>i.Identifier=="chooseFiles");
        Assert.Empty(cut.FindAll("[aria-label=\"Add image\"],[aria-label=\"Add concept art\"]"));
    }

    private static NoteFileToAdd File(int key,string name,bool image=false,long size=400)=>new(key,name,size,image);
    private AngleSharp.Dom.IElement Upload=>DialogButton("Upload");
    private IReadOnlyList<IRenderedComponent<MudBlazor.MudSelect<NoteFileUse?>>> Choices=>_dialogs.FindComponents<MudBlazor.MudSelect<NoteFileUse?>>();
    private Task Live()=>_live.SendAsync(_project,DocTopics.Vault(_vault),"art",JsonSerializer.Serialize(new ArtChange(_art.Id,_art.Path),Web));
    private ArtDto Boss()=>_art=new(Guid.NewGuid(),_note,"Boss",AttachmentPaths.ForNote(_note,"Boss.art"),Version(_ana),[],4);
    private Task<IReadOnlyList<NoteFileChoice>?> Add(IRenderedComponent<NoteEditor> cut,params NoteFileToAdd[] files)
    {
        var asking=cut.InvokeAsync(()=>cut.Instance.AddFiles(files));_dialogs.WaitForAssertion(()=>Assert.Equal(files.Length,_dialogs.FindAll(".design-docs-note-files li").Count));return asking;
    }
    private void Pictures(string? url)=>_js.Setup<string?>("filePicture",_=>true).SetResult(url);

    [Fact]
    public async Task Art_of_another_note_is_named_with_its_note_and_not_replaced_unasked()
    {
        _art=Boss() with{NoteId=Guid.NewGuid()};var cut=Mount();Pictures(null);var asking=Add(cut,File(1,"Boss.psd"));
        _dialogs.WaitForAssertion(()=>Assert.False(Upload.HasAttribute("disabled")));
        Assert.Equal(NoteFileUse.Art,Assert.Single(Choices).Instance.Value);
        await Upload.ClickAsync(new());Assert.Equal([new(1,"art")],await asking);
    }
    [Fact]
    public async Task Each_file_is_what_the_dialog_said_and_a_new_version_is_made_from_the_one_shown()
    {
        var boss=Boss();var cut=Mount();Pictures("blob:p");var asking=Add(cut,File(1,"boss.psd"),File(2,"Tree.png",true));
        _dialogs.WaitForAssertion(()=>Assert.False(Upload.HasAttribute("disabled")));
        Assert.Equal([NoteFileUse.Replace(boss.Id),NoteFileUse.Image],Choices.Select(c=>c.Instance.Value!.Value));Assert.Equal(2,_dialogs.FindAll("img[src=\"blob:p\"]").Count);
        Assert.Contains("stays in the version history",_dialogs.Markup);
        // Somebody else replaces it, and then goes back to an older one of this person's.
        foreach(var by in new[]{_ana,_me}){_art=boss with{Current=Version(by)};await cut.InvokeAsync(Live);}
        await Upload.ClickAsync(new());var chosen=await asking;
        Assert.Equal([new(1,"replace",new(boss.Id,new(boss.Current.Id,boss.Current.PreviewFileId))),new(2,"image")],chosen);
    }
    [Fact]
    public async Task Ones_own_upload_that_ends_meanwhile_is_gone_on_from()
    {
        var boss=Boss();var file=Guid.NewGuid();var mine=Version(_me) with{FileId=file};
        var cut=Mount(routes:()=>_http.Route($"/art/{boss.Id}/versions",HttpStatusCode.OK,()=>_art=boss with{Current=mine},HttpMethod.Post));Pictures("blob:p");
        var asking=Add(cut,File(1,"boss.psd"));_dialogs.WaitForAssertion(()=>Assert.False(Upload.HasAttribute("disabled")));
        await cut.InvokeAsync(()=>cut.Instance.ReplaceArt(boss.Id,file,null,boss.Current.Id));
        await Upload.ClickAsync(new());Assert.Equal(mine.Id,Assert.Single((await asking)!).Replacing!.Current.Id);
    }
    [Fact]
    public async Task Art_that_is_deleted_meanwhile_has_to_be_chosen_again()
    {
        var boss=Boss();var cut=Mount();Pictures("blob:p");var asking=Add(cut,File(1,"boss.psd"));_dialogs.WaitForAssertion(()=>Assert.False(Upload.HasAttribute("disabled")));
        // Another of the same title takes its place on the list, but not in what was chosen.
        Boss();await cut.InvokeAsync(Live);
        _dialogs.WaitForAssertion(()=>Assert.Contains("Choose again",_dialogs.Markup));Assert.True(Upload.HasAttribute("disabled"));Assert.Null(Assert.Single(Choices).Instance.Value);
        await _dialogs.InvokeAsync(()=>Choices[0].Instance.ValueChanged.InvokeAsync(NoteFileUse.Art));await Upload.ClickAsync(new());
        Assert.Equal([new(1,"art")],await asking);Assert.NotEqual(boss.Id,_art.Id);
    }
    [Fact]
    public async Task A_file_can_be_left_out_and_calling_it_off_adds_nothing()
    {
        var cut=Mount();Pictures("blob:p");var asking=Add(cut,File(1,"a.png",true),File(2,"b.png",true));
        await _dialogs.Find("[aria-label=\"Leave out a.png\"]").ClickAsync(new());_dialogs.WaitForAssertion(()=>Assert.False(Upload.HasAttribute("disabled")));
        await Upload.ClickAsync(new());Assert.Equal([new(2,"image")],await asking);
        asking=Add(cut,File(3,"a.png",true));await DialogButton("Cancel").ClickAsync(new());Assert.Null(await asking);
    }
    [Theory,InlineData(false),InlineData(true)]
    public async Task Without_file_storage_art_is_refused_with_the_reason_and_a_super_admin_is_taken_there(bool admin)
    {
        var cut=Mount(available:false,admin:admin);Pictures(null);_js.Setup<bool>("waitForSave",_=>true).SetResult(true);
        var asking=Add(cut,File(1,"boss.psd"));_dialogs.WaitForAssertion(()=>Assert.Contains("needs file storage",_dialogs.Markup));Assert.True(Upload.HasAttribute("disabled"));
        await (admin?DialogButton("Open settings"):DialogButton("Cancel")).ClickAsync(new());Assert.Null(await asking);
        Assert.Equal(admin,Services.GetRequiredService<NavigationManager>().Uri.EndsWith("/settings"));
    }
    [Fact]
    public async Task Someone_who_can_only_read_is_not_asked()
    {
        var cut=Mount(canWrite:false);Assert.Null(await cut.InvokeAsync(()=>cut.Instance.AddFiles([File(1,"a.png",true)])));
    }
    [Fact]
    public async Task Art_is_described_with_its_title_its_file_and_who_made_each_version()
    {
        _art=new(Guid.NewGuid(),_note,"Ogre",AttachmentPaths.ForNote(_note,"Boss.art"),Version(_ana,"Boss.kra"),[Version(_me)],4);
        var cut=Mount();var art=JsonSerializer.SerializeToElement(await cut.InvokeAsync(()=>cut.Instance.Art(_art.Path)),Web);
        Assert.Equal("Ogre",art.GetProperty("title").GetString());Assert.Equal("Ogre.kra",art.GetProperty("fileName").GetString());
        Assert.Equal("Ana",art.GetProperty("current").GetProperty("author").GetString());Assert.False(art.GetProperty("current").GetProperty("mine").GetBoolean());
        Assert.True(art.GetProperty("conflicts")[0].GetProperty("mine").GetBoolean());Assert.Equal(_art.Current.PreviewFileId,art.GetProperty("current").GetProperty("previewFileId").GetGuid());
        Assert.Null(await cut.InvokeAsync(()=>cut.Instance.Art(AttachmentPaths.ForNote(Guid.NewGuid(),"Boss.art"))));
        // One list serves every artwork in the note, until a message says that something changed.
        var lists=_http.Paths.Count(p=>p==$"GET {Root}/art");await cut.InvokeAsync(()=>cut.Instance.Art(_art.Path));Assert.Equal(lists,_http.Paths.Count(p=>p==$"GET {Root}/art"));
        await cut.InvokeAsync(()=>_live.SendAsync(_project,DocTopics.Vault(_vault),"art",JsonSerializer.Serialize(new ArtChange(_art.Id,_art.Path),Web)));
        Assert.Contains(_js.Invocations,i=>i.Identifier=="artChanged"&&(string?)i.Arguments[0]==_art.Path);
        await cut.InvokeAsync(()=>cut.Instance.Art(_art.Path));Assert.Equal(lists+1,_http.Paths.Count(p=>p==$"GET {Root}/art"));
    }
    [Fact]
    public async Task Adding_and_replacing_send_the_stored_files_and_the_version_replaced()
    {
        Guid file=Guid.NewGuid(),preview=Guid.NewGuid();
        var cut=Mount(routes:()=>{_http.Route($"/art/notes/{_note}",HttpStatusCode.OK,()=>_art,HttpMethod.Post);_http.Route($"/art/{_art.Id}/versions",HttpStatusCode.OK,()=>_art,HttpMethod.Post);});
        Assert.Equal(new(_art.Path),await cut.InvokeAsync(()=>cut.Instance.AddArt(file,preview)));
        Assert.Equal(new(_art.Path),await cut.InvokeAsync(()=>cut.Instance.ReplaceArt(_art.Id,file,null,_art.Current.Id)));
        var bodies=_http.Bodies.Where(b=>b.Contains(file.ToString())).Select(b=>JsonDocument.Parse(b).RootElement).ToList();
        Assert.Equal(preview,bodies[0].GetProperty("previewFileId").GetGuid());Assert.Equal(_art.Current.Id,bodies[1].GetProperty("baseVersionId").GetGuid());
    }
    [Fact]
    public async Task A_refusal_comes_back_as_an_answer_rather_than_an_exception()
    {
        var cut=Mount(routes:()=>_http.Route($"/art/notes/{_note}",HttpStatusCode.Conflict,new{title="Design doc is closed"},HttpMethod.Post));
        var result=await cut.InvokeAsync(()=>cut.Instance.AddArt(Guid.NewGuid(),null));Assert.Null(result.Path);Assert.Contains("closed",result.Error);Assert.DoesNotContain("   at ",result.Error);
    }
    [Fact]
    public async Task Deleting_art_sends_its_version_and_says_that_its_history_goes_too()
    {
        var cut=Mount(routes:()=>_http.Route("/art/",HttpStatusCode.NoContent,(object?)null,HttpMethod.Delete));
        var asking=cut.InvokeAsync(()=>cut.Instance.ConfirmRemoveAttachment(_art.Path,false));
        _dialogs.WaitForAssertion(()=>Assert.Contains("“Ogre”",_dialogs.Markup));Assert.Contains("concept art stays stored",_dialogs.Markup);
        await _dialogs.FindAll("button").Single(b=>b.TextContent.Trim()=="Delete permanently").ClickAsync(new());
        _dialogs.WaitForAssertion(()=>Assert.Contains("with all its versions",_dialogs.Markup));
        await _dialogs.FindAll("button").Last(b=>b.TextContent.Trim()=="Delete permanently").ClickAsync(new());Assert.Equal("delete",await asking);
        Assert.True(await cut.InvokeAsync(()=>cut.Instance.DeleteAttachment(_art.Path,false,_art.Id.ToString(),4)));
        Assert.Contains($"DELETE {Root}/art/{_art.Id}?version=4",_http.Paths);
        Assert.False(await cut.InvokeAsync(()=>cut.Instance.DeleteAttachment(_art.Path,false,_art.Id.ToString(),null)));
        Assert.Single(_http.Paths,p=>p.StartsWith("DELETE"));
    }
    private async Task<Task> OpenAttachments(IRenderedComponent<NoteEditor> cut)
    {
        _js.Setup<string[]>("embedTargets").SetResult([]);
        var opening=cut.Find("[aria-label=\"Attachments\"]").ClickAsync(new());_dialogs.WaitForAssertion(()=>Assert.Single(_dialogs.FindAll(".design-docs-attachment-row")));
        await Task.Yield();return opening;
    }
    [Fact]
    public async Task Art_replaced_after_the_list_was_opened_is_replaced_as_the_version_listed()
    {
        var boss=Boss();var cut=Mount();var opening=await OpenAttachments(cut);
        _art=boss with{Current=Version(_ana),Version=9};await cut.InvokeAsync(Live);
        await _dialogs.Find("[aria-label=\"Replace Boss\"]").ClickAsync(new());await opening;
        var shown=JsonSerializer.SerializeToElement(Assert.Single(_js.Invocations,i=>i.Identifier=="replaceArt").Arguments[0],Web);
        Assert.Equal(boss.Current.Id,shown.GetProperty("current").GetProperty("id").GetGuid());
    }
    [Fact]
    public async Task Art_changed_after_the_list_was_opened_is_not_deleted_until_it_was_seen()
    {
        var boss=Boss();var cut=Mount(routes:()=>{
            _http.Route($"/art/{boss.Id}?version=4",HttpStatusCode.Conflict,new{title=DocProblems.ContentChanged,detail="Refresh and try again."},HttpMethod.Delete);
            _http.Route($"/art/{boss.Id}?version=9",HttpStatusCode.NoContent,(object?)null,HttpMethod.Delete);});
        var opening=await OpenAttachments(cut);
        async Task Delete(bool refused=false){var deleting=_dialogs.Find("[aria-label^=\"Delete \"]").ClickAsync(new());_dialogs.WaitForAssertion(()=>DialogButton("Delete permanently"));await DialogButton("Delete permanently").ClickAsync(new());if(refused){_dialogs.WaitForAssertion(()=>Assert.Contains("changed after you opened it",_dialogs.Markup));await DialogButton("OK").ClickAsync(new());}await deleting;}
        _art=boss with{Title="Boss, repainted",Current=Version(_ana,"b.kra"),Version=9};await cut.InvokeAsync(Live);await Delete(refused:true);
        Assert.Contains($"DELETE {Root}/art/{boss.Id}?version=4",_http.Paths);
        var row=Assert.Single(_dialogs.FindAll(".design-docs-attachment-row"));Assert.Contains("Boss, repainted",row.TextContent);Assert.Contains("KRA",row.TextContent);
        await Delete();Assert.Contains($"DELETE {Root}/art/{boss.Id}?version=9",_http.Paths);
        _dialogs.WaitForAssertion(()=>Assert.Empty(_dialogs.FindAll(".design-docs-attachment-row")));
        await DialogButton("Close").ClickAsync(new());await opening;
    }
    [Fact]
    public async Task Art_renamed_in_the_list_can_be_deleted_from_it()
    {
        var boss=Boss();var cut=Mount(routes:()=>{_http.Route($"/art/{boss.Id}",HttpStatusCode.OK,()=>_art=boss with{Title="Ogre",Version=5},HttpMethod.Put);_http.Route("/art/",HttpStatusCode.NoContent,(object?)null,HttpMethod.Delete);});
        var opening=await OpenAttachments(cut);var renaming=_dialogs.Find("[aria-label=\"Rename Boss\"]").ClickAsync(new());
        _dialogs.WaitForAssertion(()=>Assert.Single(_dialogs.FindAll("input[value=\"Boss\"]")));await _dialogs.Find("input[value=\"Boss\"]").InputAsync(new(){Value="Ogre"});
        await _dialogs.FindAll("button").Last(b=>b.TextContent.Trim() is "Save" or "Rename" or "OK").ClickAsync(new());await renaming;
        var deleting=_dialogs.Find("[aria-label=\"Delete Ogre\"]").ClickAsync(new());_dialogs.WaitForAssertion(()=>DialogButton("Delete permanently"));await DialogButton("Delete permanently").ClickAsync(new());await deleting;
        Assert.Contains($"DELETE {Root}/art/{boss.Id}?version=5",_http.Paths);await DialogButton("Close").ClickAsync(new());await opening;
    }
    [Fact]
    public async Task History_lists_who_and_when_and_makes_an_older_version_current()
    {
        var older=Version(_me,"first.psd");
        var cut=Mount(routes:()=>{_http.Route($"/art/{_art.Id}/versions",HttpStatusCode.OK,()=>new[]{_art.Current,older},HttpMethod.Get);_http.Route($"/art/{_art.Id}/current",HttpStatusCode.OK,()=>_art,HttpMethod.Put);});
        var showing=cut.InvokeAsync(()=>cut.Instance.ArtHistory(_art.Id));
        _dialogs.WaitForAssertion(()=>Assert.Equal(2,_dialogs.FindAll(".design-docs-art-versions li").Count));
        var rows=_dialogs.FindAll(".design-docs-art-versions li");Assert.Contains("Ana",rows[0].TextContent);Assert.Contains("Current",rows[0].TextContent);
        Assert.Contains("You",rows[1].TextContent);Assert.Contains("first.psd · 1.5 MB",rows[1].TextContent);Assert.Empty(rows[0].QuerySelectorAll("[aria-label^=\"Make\"]"));
        await rows[1].QuerySelector("[aria-label^=\"Make\"]")!.ClickAsync(new());await showing;
        var body=JsonDocument.Parse(_http.Bodies.Last(b=>b.Contains("versionId"))).RootElement;
        Assert.Equal(older.Id,body.GetProperty("versionId").GetGuid());Assert.Equal(_art.Current.Id,body.GetProperty("baseVersionId").GetGuid());
    }
    [Fact]
    public void The_attachments_list_knows_art_by_its_path_and_shows_its_title()
    {
        var art=new ArtDto(Guid.NewGuid(),_note,"Ogre",AttachmentPaths.ForNote(_note,"Boss sketch.art"),Version(_ana,"Boss.KRA"),[],1);
        var tree=new TreeDto(new(_vault,"Design",false,null,1),[],[new(_note,_vault,null,"Note","","0",[],null,null,1)]);
        var raw=art.Path.Replace(" ","%20")+"|300";
        var item=Assert.Single(AttachmentCatalog.Build(new([],[],new Dictionary<Guid,string[]>()){Art=[art]},tree,_note,[raw,"Boss sketch.art"]));
        Assert.Equal(("Ogre","concept art","KRA 1.5 MB"),(item.Name,item.Kind,item.Detail));Assert.Equal([_note],item.EmbeddedIn);Assert.Equal([raw],item.Targets);
    }

    private async Task<(IRenderedComponent<VaultTransfer> Cut,Task Export)> Export(params ArtDto[] art)
    {
        _http.Route($"vaults/{_vault}/art",HttpStatusCode.OK,()=>new ArtListDto(true,500,art),HttpMethod.Get);
        _http.RouteJson($"vaults/{_vault}/images",Array.Empty<ImageDto>());_http.RouteJson($"vaults/{_vault}/sketches",Array.Empty<SketchDto>());
        var tree=new TreeDto(new(_vault,"Design",false,null,1),[],[new(_note,_vault,null,"Note","","0",[],null,null,1)]);_http.RouteJson($"vaults/{_vault}",tree);
        Services.AddSingleton<ISoloClientApi>(_http.CreateClient());
        var module=JSInterop.SetupModule(_=>true);_js=module.SetupModule("createTransfer",_=>true);_js.SetupVoid("export",_=>true).SetVoidResult();_js.SetupVoid("dispose",_=>true).SetVoidResult();
        _dialogs=Render<MudBlazor.MudDialogProvider>();
        var cut=Render<VaultTransfer>(p=>p.Add(x=>x.ProjectId,_project).Add(x=>x.Tree,tree));
        var export=cut.InvokeAsync(cut.Instance.Export);await Task.Yield();return (cut,export);
    }
    private JsonElement Exported()=>JsonSerializer.SerializeToElement(Assert.Single(_js.Invocations,i=>i.Identifier=="export").Arguments[0],Web);
    private AngleSharp.Dom.IElement DialogButton(string text)=>_dialogs.FindAll("button").Single(b=>b.TextContent.Trim()==text);

    [Fact]
    public async Task An_export_takes_the_originals_only_when_asked_to()
    {
        var art=Sample();var (cut,export)=await Export(art);
        _dialogs.WaitForAssertion(()=>Assert.Contains("Include original art files (1 file, 1.5 MB)",_dialogs.Markup));
        await _dialogs.Find("input[type=checkbox]").ChangeAsync(new(){Value=true});await DialogButton("Export").ClickAsync(new());await export;
        var sent=Exported();Assert.True(sent.GetProperty("originals").GetBoolean());
        var item=Assert.Single(sent.GetProperty("art").EnumerateArray());
        Assert.Equal("Ogre.kra",item.GetProperty("fileName").GetString());Assert.Equal(art.Current.FileId,item.GetProperty("fileId").GetGuid());Assert.Equal(art.Current.PreviewFileId,item.GetProperty("previewFileId").GetGuid());
        cut.WaitForAssertion(()=>Assert.Contains("Export ready.",cut.Markup));
    }
    [Fact]
    public async Task Originals_too_large_for_a_ZIP_cannot_be_included_and_calling_it_off_exports_nothing()
    {
        var art=Sample();var (_,export)=await Export(art with{Current=art.Current with{Size=600L*1024*1024,PreviewFileId=null}});
        _dialogs.WaitForAssertion(()=>Assert.Contains("a ZIP can hold 512 MB",_dialogs.Markup));
        Assert.True(_dialogs.Find("input[type=checkbox]").HasAttribute("disabled"));Assert.Contains("1 artwork has no preview",_dialogs.Markup);
        await DialogButton("Cancel").ClickAsync(new());await export;Assert.DoesNotContain(_js.Invocations,i=>i.Identifier=="export");
    }
    [Fact]
    public async Task A_vault_without_art_exports_without_a_question()
    {
        var (_,export)=await Export();await export;Assert.False(Exported().GetProperty("originals").GetBoolean());Assert.DoesNotContain("Include original",_dialogs.Markup);
    }
}
