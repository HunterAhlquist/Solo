using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Solo.Api.Files;
using Solo.DesignDocs.Contracts;
using Solo.Shared.Dtos;
namespace Solo.DesignDocs.Tests;

public sealed partial class VaultTests
{
    private sealed class DocsFactory(string connectionString,string files):SoloApiFactory(connectionString,[PackageDirectory("design-docs")])
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);builder.UseSetting("Files:Directory",files);builder.UseSetting("Files:MinimumFreeGB","0");
        }
    }
    private async Task<Guid> Stored(HttpClient client,byte[] bytes,string name)
    {
        var upload=await client.PostJson<FileUploadDto>("/api/files/uploads",new{projectId=_project.Id,extensionId="design-docs",name,size=bytes.Length});
        (await client.PutAsync($"/api/files/uploads/{upload.Id}/pieces/0",new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
        return (await client.PostJson<SoloFileDto>($"/api/files/uploads/{upload.Id}/complete",new{pieces=new[]{Convert.ToHexStringLower(SHA256.HashData(bytes))}})).Id;
    }
    private Task<Guid> Source(HttpClient client,string name="Boss sketch.psd")=>Stored(client,RandomNumberGenerator.GetBytes(64),name);
    private async Task<ArtDto> NewArtOn(VaultDto vault,NoteDto note,string name="Boss sketch.psd")
        =>await _writer.PostJson<ArtDto>($"{Root}/{vault.Id}/art/notes/{note.Id}",new NewArt(await Source(_writer,name),await Stored(_writer,Pixel,"preview.png")));
    private async Task<ArtDto> ReplaceArt(HttpClient client,VaultDto vault,ArtDto art,Guid basis,string name="Boss sketch.psd",bool again=false)
        =>await client.PostJson<ArtDto>($"{Root}/{vault.Id}/art/{art.Id}/versions",new NewArtVersion(await Source(client,name),await Stored(client,Pixel,"preview.png"),basis,again));
    private async Task<IReadOnlyList<ArtDto>> ArtIn(VaultDto vault)=>(await _reader.GetJson<ArtListDto>($"{Root}/{vault.Id}/art")).Art;

    [SkippableFact]
    public async Task Concept_art_is_added_listed_and_readable_by_a_reader_who_cannot_change_it()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var root=$"{Root}/{vault.Id}/art";
        await using var viewer=await ConnectTopic(DocTopics.Vault(vault.Id),"reader");
        var art=await NewArtOn(vault,note);
        Assert.Equal("Boss sketch",art.Title);Assert.Equal("Boss sketch.psd",art.FileName);Assert.Equal(AttachmentPaths.ForNote(note.Id,"Boss sketch.art"),art.Path);
        Assert.Equal((1,1),(art.Current.Width,art.Current.Height));Assert.Equal(64,art.Current.Size);Assert.Empty(art.Conflicts);
        Assert.Equal(art.Path,(await viewer.Next("art")).GetProperty("path").GetString());
        var list=await _reader.GetJson<ArtListDto>(root);Assert.True(list.Available);Assert.Equal(500L*1024*1024,list.MaxFileBytes);
        Assert.Equal(art.Id,Assert.Single(list.Art).Id);
        Assert.Equal(art.Id,Assert.Single((await _reader.GetJson<AttachmentListDto>($"{Root}/{vault.Id}/attachments")).Art).Id);
        Assert.Equal(Pixel,await _reader.GetByteArrayAsync($"/api/files/{art.Current.PreviewFileId}"));
        Assert.Equal(64,(await _reader.GetByteArrayAsync($"/api/files/{art.Current.FileId}")).Length);
        Assert.Single(await _reader.GetJson<List<ArtVersionDto>>($"{root}/{art.Id}/versions"));

        foreach(var refused in new[]{
            await _reader.PostAsJsonAsync($"{root}/notes/{note.Id}",new NewArt(art.Current.FileId,null)),
            await _reader.PostAsJsonAsync($"{root}/{art.Id}/versions",new NewArtVersion(art.Current.FileId,null,art.Current.Id)),
            await _reader.PutAsJsonAsync($"{root}/{art.Id}/current",new ArtChoice(art.Current.Id,art.Current.Id)),
            await _reader.PutAsJsonAsync($"{root}/{art.Id}",new ArtTitle("No",art.Version)),
            await _reader.DeleteAsync($"{root}/{art.Id}/conflicts/{art.Current.Id}"),
            await _reader.DeleteAsync($"{root}/{art.Id}?version={art.Version}")})Assert.Equal(HttpStatusCode.Forbidden,refused.StatusCode);
    }
    [SkippableFact]
    public async Task Art_added_on_a_device_keeps_the_path_its_note_already_embeds_and_comes_with_the_download()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var other=await _writer.PostJson<NoteDto>($"{Root}/{vault.Id}/notes",new ItemChange("Another",null));var url=$"{Root}/{vault.Id}/art/notes/{note.Id}";
        var path=AttachmentPaths.ForNote(note.Id,"Boss-k3f9.art");var request=new NewArt(await Source(_writer),null,path);
        var art=await _writer.PostJson<ArtDto>(url,request);Assert.Equal((path,"Boss sketch"),(art.Path,art.Title));
        // The answer never arrived, and the device sends it again.
        Assert.Equal(art.Id,(await _writer.PostJson<ArtDto>(url,request)).Id);
        Assert.Equal(HttpStatusCode.Conflict,(await _writer.PostAsJsonAsync(url,new NewArt(await Source(_writer),null,path))).StatusCode);
        foreach(var refused in new[]{AttachmentPaths.ForNote(other.Id,"Boss.art"),"attachments/Boss.art",AttachmentPaths.ForNote(note.Id,"Boss.png"),AttachmentPaths.ForNote(note.Id,"../Boss.art"),AttachmentPaths.ForNote(note.Id,"")})
            Assert.Equal(HttpStatusCode.BadRequest,(await _writer.PostAsJsonAsync(url,new NewArt(await Source(_writer),null,refused))).StatusCode);
        var download=(await _reader.GetJson<OfflineManifest>($"{Root}/{vault.Id}/offline")).Art!;
        Assert.True(download.Available);Assert.Equal((art.Id,art.Current.FileId),(Assert.Single(download.Art).Id,download.Art[0].Current.FileId));
    }
    [SkippableFact]
    public async Task Concept_art_with_the_same_file_name_gets_its_own_path_and_repeating_a_request_adds_nothing()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var url=$"{Root}/{vault.Id}/art/notes/{note.Id}";
        await NewArtOn(vault,note);var second=await NewArtOn(vault,note);
        Assert.Equal(AttachmentPaths.ForNote(note.Id,"Boss sketch-2.art"),second.Path);Assert.Equal("Boss sketch",second.Title);
        var request=new NewArt(second.Current.FileId,second.Current.PreviewFileId);
        Assert.Equal(second.Id,(await _writer.PostJson<ArtDto>(url,request)).Id);Assert.Equal(2,(await ArtIn(vault)).Count);
        var replacement=new NewArtVersion(await Source(_writer),null,second.Current.Id);
        var replaced=await _writer.PostJson<ArtDto>($"{Root}/{vault.Id}/art/{second.Id}/versions",replacement);
        var again=await _writer.PostJson<ArtDto>($"{Root}/{vault.Id}/art/{second.Id}/versions",replacement);
        Assert.Equal(replaced.Current.Id,again.Current.Id);Assert.Empty(again.Conflicts);
    }
    [SkippableTheory]
    [InlineData("a[b]#c|d:e.kra","a-b--c-d-e")]
    [InlineData(".psd",".psd")]
    [InlineData("  .psd","Concept art")]
    [InlineData("Boss v2.final version","Boss v2.final version")]
    public async Task A_title_comes_from_the_file_name_without_what_an_embed_cannot_hold(string file,string title)
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);
        Assert.Equal(title,(await NewArtOn(vault,note,file)).Title);
    }
    [SkippableFact]
    public async Task Replacing_keeps_the_path_and_title_and_the_name_follows_the_new_type()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var art=await NewArtOn(vault,note);
        await using var viewer=await ConnectTopic(DocTopics.Vault(vault.Id),"reader");
        var replaced=await ReplaceArt(_writer,vault,art,art.Current.Id,"boss_FINAL_v3.KRA");
        Assert.Equal(art.Path,replaced.Path);Assert.Equal("Boss sketch.kra",replaced.FileName);Assert.NotEqual(art.Current.FileId,replaced.Current.FileId);Assert.NotEqual(art.Version,replaced.Version);
        Assert.Equal(art.Id,(await viewer.Next("art")).GetProperty("id").GetGuid());
        var history=await _reader.GetJson<List<ArtVersionDto>>($"{Root}/{vault.Id}/art/{art.Id}/versions");
        Assert.Equal(["boss_FINAL_v3.KRA","Boss sketch.psd"],history.Select(v=>v.Name));
        var renamed=await _writer.PutJson<ArtDto>($"{Root}/{vault.Id}/art/{art.Id}",new ArtTitle("Ogre",replaced.Version));
        Assert.Equal("Ogre.kra",renamed.FileName);Assert.Equal(art.Path,renamed.Path);
        Assert.Equal(HttpStatusCode.Conflict,(await _writer.PutAsJsonAsync($"{Root}/{vault.Id}/art/{art.Id}",new ArtTitle("Troll",replaced.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await _writer.PutAsJsonAsync($"{Root}/{vault.Id}/art/{art.Id}",new ArtTitle("a/b",renamed.Version))).StatusCode);
        // Going back to an older version is a choice from the history, with nothing uploaded.
        var back=await _writer.PutJson<ArtDto>($"{Root}/{vault.Id}/art/{art.Id}/current",new ArtChoice(art.Current.Id,replaced.Current.Id));
        Assert.Equal(art.Current.Id,back.Current.Id);Assert.Equal("Ogre.psd",back.FileName);
        Assert.Equal(HttpStatusCode.Conflict,(await _writer.PutAsJsonAsync($"{Root}/{vault.Id}/art/{art.Id}/current",new ArtChoice(replaced.Current.Id,replaced.Current.Id))).StatusCode);
    }
    [SkippableTheory]
    [InlineData(true)][InlineData(false)]
    public async Task Two_replacements_of_the_same_version_keep_both_files_until_someone_chooses(bool mine)
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var art=await NewArtOn(vault,note);var url=$"{Root}/{vault.Id}/art/{art.Id}";
        // At the same moment: the vault's lock decides whose is current, and neither is lost.
        var results=await Task.WhenAll(ReplaceArt(_writer,vault,art,art.Current.Id,"writer.psd"),ReplaceArt(_admin,vault,art,art.Current.Id,"admin.psd"));
        var now=Assert.Single(await ArtIn(vault));var late=Assert.Single(now.Conflicts);
        Assert.NotEqual(now.Current.CreatedBy,late.CreatedBy);Assert.Equal(new[]{"admin.psd","writer.psd"},new[]{now.Current.Name,late.Name}.Order());
        Assert.Single(results,r=>r.Conflicts.Count==0);Assert.Equal(64,(await _reader.GetByteArrayAsync($"/api/files/{late.FileId}")).Length);
        // Deleting needs a look at the conflict first: its arrival moved the version.
        Assert.Equal(HttpStatusCode.Conflict,(await _writer.DeleteAsync($"{url}?version={results.Single(r=>r.Conflicts.Count==0).Version}")).StatusCode);
        ArtDto settled;
        if(mine)settled=await _writer.PutJson<ArtDto>(url+"/current",new ArtChoice(late.Id,now.Current.Id));
        else{var response=await _writer.DeleteAsync($"{url}/conflicts/{late.Id}");response.EnsureSuccessStatusCode();settled=(await response.Content.ReadFromJsonAsync<ArtDto>(TestClients.Json))!;}
        Assert.Empty(settled.Conflicts);Assert.Equal(mine?late.Id:now.Current.Id,settled.Current.Id);
        Assert.Equal(3,(await _reader.GetJson<List<ArtVersionDto>>(url+"/versions")).Count);
    }
    [SkippableFact]
    public async Task Saves_from_an_app_go_on_as_one_version_and_beside_someone_elses_as_one_conflict()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var art=await NewArtOn(vault,note);var url=$"{Root}/{vault.Id}/art/{art.Id}";
        async Task<Guid[]> History()=>(await _reader.GetJson<List<ArtVersionDto>>(url+"/versions")).Select(v=>v.Id).ToArray();
        var first=await ReplaceArt(_writer,vault,art,art.Current.Id);
        var saved=await ReplaceArt(_writer,vault,art,first.Current.Id,"later.psd",again:true);
        // The version it was opened from stays in the history; the save in between doesn't.
        Assert.Equal([saved.Current.Id,art.Current.Id],await History());Assert.Equal("later.psd",saved.Current.Name);Assert.Empty(saved.Conflicts);
        // Nobody writes over what someone else saved.
        var theirs=await ReplaceArt(_admin,vault,art,saved.Current.Id,"admin.psd",again:true);
        Assert.Equal([theirs.Current.Id,saved.Current.Id,art.Current.Id],await History());
        // Saving on beside theirs is one version to choose between, however often.
        var beside=await ReplaceArt(_writer,vault,art,saved.Current.Id,"mine.psd",again:true);
        beside=await ReplaceArt(_writer,vault,art,Assert.Single(beside.Conflicts).Id,"mine too.psd",again:true);var conflict=Assert.Single(beside.Conflicts);
        Assert.Equal(("mine too.psd",theirs.Current.Id),(conflict.Name,beside.Current.Id));
        // Once it is settled for theirs, a further save has to be chosen between again.
        (await _writer.DeleteAsync($"{url}/conflicts/{conflict.Id}")).EnsureSuccessStatusCode();
        beside=await ReplaceArt(_writer,vault,art,conflict.Id,"still mine.psd",again:true);
        Assert.Equal(("still mine.psd",theirs.Current.Id),(Assert.Single(beside.Conflicts).Name,beside.Current.Id));
        // After ten minutes it is a version of its own.
        await using(var connection=new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();await using var command=new NpgsqlCommand("UPDATE ext_design_docs.\"ConceptArtVersions\" SET \"CreatedAt\"=\"CreatedAt\"-interval '11 minutes' WHERE \"Id\"=@id",connection);
            command.Parameters.AddWithValue("id",theirs.Current.Id);Assert.Equal(1,await command.ExecuteNonQueryAsync());
        }
        var later=await ReplaceArt(_admin,vault,art,theirs.Current.Id,"admin later.psd",again:true);
        Assert.Contains(theirs.Current.Id,await History());Assert.NotEqual(theirs.Current.Id,later.Current.Id);
    }
    [SkippableFact]
    public async Task History_keeps_ten_replaced_versions_and_never_drops_the_current_one_or_a_conflict()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var art=await NewArtOn(vault,note);var url=$"{Root}/{vault.Id}/art/{art.Id}";
        var first=art.Current;var now=await ReplaceArt(_writer,vault,art,first.Id);
        now=await ReplaceArt(_writer,vault,art,first.Id,"late.psd");var conflict=Assert.Single(now.Conflicts);
        for(var i=0;i<12;i++)now=await ReplaceArt(_writer,vault,art,now.Current.Id);
        var history=await _reader.GetJson<List<ArtVersionDto>>(url+"/versions");
        Assert.Equal(12,history.Count);Assert.Contains(history,v=>v.Id==conflict.Id);Assert.Contains(history,v=>v.Id==now.Current.Id);Assert.DoesNotContain(history,v=>v.Id==first.Id);
        // The oldest one left, made current, survives the replacements that would have pushed it out.
        var oldest=history.Where(v=>v.Id!=conflict.Id).Last();now=await _writer.PutJson<ArtDto>(url+"/current",new ArtChoice(oldest.Id,now.Current.Id));
        Assert.Contains(await _reader.GetJson<List<ArtVersionDto>>(url+"/versions"),v=>v.Id==oldest.Id);Assert.Equal(oldest.Id,now.Current.Id);
        // Replaced after that, it is the version before the current one, however long ago it was uploaded.
        for(var i=0;i<10;i++){now=await ReplaceArt(_writer,vault,art,now.Current.Id);Assert.Contains(await _reader.GetJson<List<ArtVersionDto>>(url+"/versions"),v=>v.Id==oldest.Id);}
        now=await ReplaceArt(_writer,vault,art,now.Current.Id);Assert.DoesNotContain(await _reader.GetJson<List<ArtVersionDto>>(url+"/versions"),v=>v.Id==oldest.Id);
        // And the side of a conflict that isn't chosen goes into the history then, not back to when it arrived.
        (await _writer.DeleteAsync($"{url}/conflicts/{conflict.Id}")).EnsureSuccessStatusCode();
        history=await _reader.GetJson<List<ArtVersionDto>>(url+"/versions");Assert.Equal(11,history.Count);Assert.Contains(history,v=>v.Id==conflict.Id);
        // Asked for again much later, that changes nothing: the next one out is still the one put aside first.
        for(var i=0;i<9;i++)now=await ReplaceArt(_writer,vault,art,now.Current.Id);
        history=await _reader.GetJson<List<ArtVersionDto>>(url+"/versions");Assert.Contains(history,v=>v.Id==conflict.Id);
        (await _writer.DeleteAsync($"{url}/conflicts/{conflict.Id}")).EnsureSuccessStatusCode();now=await ReplaceArt(_writer,vault,art,now.Current.Id);
        var left=await _reader.GetJson<List<ArtVersionDto>>(url+"/versions");Assert.DoesNotContain(left,v=>v.Id==conflict.Id);
        Assert.All(history.Where(v=>v.Id!=conflict.Id),v=>Assert.Contains(left,l=>l.Id==v.Id));
    }
    [SkippableFact]
    public async Task Only_your_own_finished_uploads_in_this_project_can_be_attached()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var url=$"{Root}/{vault.Id}/art/notes/{note.Id}";
        var mine=await Source(_writer);var theirs=await Source(_admin);
        async Task<HttpStatusCode> Add(Guid file,Guid? preview)=>(await _writer.PostAsJsonAsync(url,new NewArt(file,preview))).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest,await Add(Guid.NewGuid(),null));Assert.Equal(HttpStatusCode.BadRequest,await Add(theirs,null));
        Assert.Equal(HttpStatusCode.BadRequest,await Add(mine,await Stored(_admin,Pixel,"preview.png")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,await Add(mine,mine));
        var other=await _admin.PostJson<ProjectDto>("/api/projects",new{name="Other",alias="OTHER"});var otherRoot=$"/api/ext/design-docs/projects/{other.Id}/vaults";
        var otherVault=await _admin.PostJson<VaultDto>(otherRoot,new NameRequest("Design"));var otherNote=await _admin.PostJson<NoteDto>($"{otherRoot}/{otherVault.Id}/notes",new ItemChange("Note",null));
        Assert.Equal(HttpStatusCode.BadRequest,(await _admin.PostAsJsonAsync($"{otherRoot}/{otherVault.Id}/art/notes/{otherNote.Id}",new NewArt(theirs,null))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await _writer.PostAsJsonAsync($"{Root}/{vault.Id}/art/notes/{Guid.NewGuid()}",new NewArt(mine,null))).StatusCode);
        Assert.Empty(await ArtIn(vault));
        // Without a preview it can still be added, and a replacement can keep the preview there was, whoever made that.
        var bare=await _writer.PostJson<ArtDto>(url,new NewArt(mine,null));Assert.Null(bare.Current.PreviewFileId);
        var drawn=await ReplaceArt(_writer,vault,bare,bare.Current.Id);
        var kept=await _admin.PostJson<ArtDto>($"{Root}/{vault.Id}/art/{bare.Id}/versions",new NewArtVersion(theirs,drawn.Current.PreviewFileId,drawn.Current.Id));
        Assert.Equal(drawn.Current.PreviewFileId,kept.Current.PreviewFileId);Assert.Equal(1,kept.Current.Width);
    }
    [SkippableFact]
    public async Task A_closed_vault_keeps_its_concept_art_as_it_is()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var art=await NewArtOn(vault,note);var url=$"{Root}/{vault.Id}/art/{art.Id}";var file=await Source(_writer);
        await _admin.PutJson<VaultDto>($"{Root}/{vault.Id}",new VaultChange(vault.Name,true,vault.Version));
        foreach(var refused in new[]{
            await _writer.PostAsJsonAsync($"{Root}/{vault.Id}/art/notes/{note.Id}",new NewArt(file,null)),
            await _writer.PostAsJsonAsync(url+"/versions",new NewArtVersion(file,null,art.Current.Id)),
            await _writer.PutAsJsonAsync(url+"/current",new ArtChoice(art.Current.Id,art.Current.Id)),
            await _writer.PutAsJsonAsync(url,new ArtTitle("No",art.Version)),
            await _writer.DeleteAsync($"{url}?version={art.Version}")})Assert.Equal(HttpStatusCode.Conflict,refused.StatusCode);
        Assert.Equal(art.Version,Assert.Single(await ArtIn(vault)).Version);
    }
    [SkippableFact]
    public async Task Deleting_the_note_removes_the_files_after_the_sweep_and_history_keeps_them_until_then()
    {
        postgres.SkipUnlessDockerAvailable();var vault=await Vault();var note=await NewNote(vault);var art=await NewArtOn(vault,note);
        var replaced=await ReplaceArt(_writer,vault,art,art.Current.Id);var sweep=_factory.Services.GetRequiredService<FileSweepService>();
        Guid[] all=[art.Current.FileId,art.Current.PreviewFileId!.Value,replaced.Current.FileId,replaced.Current.PreviewFileId!.Value];
        await sweep.RunAsync(DateTimeOffset.UtcNow,default);await sweep.RunAsync(DateTimeOffset.UtcNow.AddDays(20),default);
        foreach(var id in all)Assert.Equal(HttpStatusCode.OK,(await _reader.GetAsync($"/api/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await _writer.DeleteAsync($"{Root}/{vault.Id}/notes/{note.Id}?version={note.Version}")).StatusCode);
        Assert.Empty(await ArtIn(vault));
        await sweep.RunAsync(DateTimeOffset.UtcNow.AddDays(20),default);await sweep.RunAsync(DateTimeOffset.UtcNow.AddDays(28),default);
        foreach(var id in all)Assert.Equal(HttpStatusCode.NotFound,(await _reader.GetAsync($"/api/files/{id}")).StatusCode);
    }
}
