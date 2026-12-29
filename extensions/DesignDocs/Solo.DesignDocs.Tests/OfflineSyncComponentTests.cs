using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using Solo.DesignDocs.Client;
using Solo.DesignDocs.Contracts;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;

namespace Solo.DesignDocs.Tests;

public sealed class OfflineSyncComponentTests : ComponentTestBase
{
    private readonly BunitJSModuleInterop _module;private readonly StubHttp _http=new();
    public OfflineSyncComponentTests()
    {
        this.AddAuthorization().SetAuthorized("Alex");
        _http.RouteJson("api/users/me",new UserDto(Guid.NewGuid(),"alex@example.test","Alex",null,false));
        Services.AddSingleton<ISoloClientApi>(_http.CreateClient());_module=JSInterop.SetupModule(_=>true);
    }
    [Fact]
    public async Task Removing_the_last_download_shows_a_plain_cloud_and_an_empty_list_message()
    {
        var popovers=Render<MudPopoverProvider>();var cut=Render<OfflineSync>();
        await cut.InvokeAsync(()=>cut.Instance.Changed(new(){Vaults=[new(){Id=Guid.NewGuid().ToString(),Name="Vault",Ready=true}]}));
        Assert.Equal(Icons.Material.Filled.Cloud,cut.FindComponent<MudMenu>().Instance.Icon);
        await cut.InvokeAsync(()=>cut.Instance.Changed(new()));
        Assert.Equal(Icons.Material.Filled.Cloud,cut.FindComponent<MudMenu>().Instance.Icon);
        cut.Find("button").Click();popovers.WaitForAssertion(()=>Assert.Contains("No downloaded vaults.",popovers.Markup));
        Assert.DoesNotContain("Downloaded vaults are synced",popovers.Markup);
    }
    [Fact]
    public async Task A_javascript_failure_shows_a_short_warning_without_its_stack_trace()
    {
        _module.Setup<OfflineSync.RemovalResult>("offlineAction",i=>Equals(i.Arguments[0],"forget"))
            .SetException(new JSException("Removal failed\n@https://test.invalid/design-docs.js:123\nwasm-function[298]"));
        var popovers=Render<MudPopoverProvider>();var dialogs=Render<MudDialogProvider>();var cut=Render<OfflineSync>();
        await cut.InvokeAsync(()=>cut.Instance.Changed(new(){Vaults=[new(){Id=Guid.NewGuid().ToString(),Name="Vault",Ready=true}]}));
        cut.Find("button").Click();
        var removing=popovers.FindAll(".mud-menu-item").Single(e=>e.TextContent.Contains("Remove download")).ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        dialogs.WaitForAssertion(()=>Assert.Contains("Open editors will switch to online saving",dialogs.Markup));
        await dialogs.FindAll("button").Single(b=>b.TextContent.Trim()=="Remove").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await removing;
        var snackbar=Assert.Single(Services.GetRequiredService<ISnackbar>().ShownSnackbars);
        Assert.Equal("Could not remove this download. Try again.",snackbar.Message?.ToString());
    }
    [Fact]
    public void Every_script_the_editor_loads_later_is_kept_for_use_offline()
    {
        var cut=Render<OfflineSync>();
        cut.WaitForAssertion(()=>Assert.Single(_module.Invocations["startOffline"]));
        var options=System.Text.Json.JsonSerializer.SerializeToElement(_module.Invocations["startOffline"].Single().Arguments[1]);
        var kept=options.GetProperty("assets").EnumerateArray().Select(url=>url.GetString()!.Split('?')[0].Split('/')[^1]).ToList();
        // A worker is its own file, fetched when it is first needed, which can be long after the connection went.
        foreach(var file in new[]{"design-docs.js","design-docs.css","spelling-worker.js","art-worker.js"})Assert.Contains(file,kept);
    }
    [Fact]
    public async Task Removing_the_last_download_also_refreshes_the_open_vaults_download_button()
    {
        var project=Guid.NewGuid();var vault=Guid.NewGuid();var status=new OfflineVaultButton.DownloadStatus{Ready=true};
        _module.Setup<OfflineVaultButton.DownloadStatus>("offlineStatus",_=>true).SetResult(status);
        var sync=Render<OfflineSync>();var button=Render<OfflineVaultButton>(p=>p.Add(x=>x.ProjectId,project).Add(x=>x.VaultId,vault));
        await sync.InvokeAsync(()=>sync.Instance.Changed(new(){Vaults=[new(){Id=vault.ToString(),ProjectId=project,Ready=true}]}));
        button.WaitForAssertion(()=>Assert.Equal(Icons.Material.Filled.OfflinePin,button.FindComponent<MudIconButton>().Instance.Icon));
        Assert.True(button.FindComponent<MudIconButton>().Instance.Disabled);
        status.Ready=false;await sync.InvokeAsync(()=>sync.Instance.Changed(new()));
        button.WaitForAssertion(()=>Assert.Equal(Icons.Material.Filled.CloudDownload,button.FindComponent<MudIconButton>().Instance.Icon));
        Assert.False(button.FindComponent<MudIconButton>().Instance.Disabled);
    }
    private IRenderedComponent<OfflineVaultButton> Button(Guid project,Guid vault,OfflineVaultButton.DownloadStatus status,long? room,params long[] sizes)
    {
        _http.RouteJson($"vaults/{vault}/art",new ArtListDto(true,500_000_000,[..sizes.Select((size,n)=>new ArtDto(Guid.NewGuid(),Guid.NewGuid(),"Ogre "+n,$"attachments/x/{n}.art",
            new(Guid.NewGuid(),Guid.NewGuid(),null,"Ogre.psd",size,null,null,Guid.NewGuid(),DateTimeOffset.UtcNow),[],1))]));
        _module.Setup<OfflineVaultButton.DownloadStatus>("offlineStatus",_=>true).SetResult(status);_module.Setup<long?>("offlineRoom").SetResult(room);
        _module.SetupVoid("offlineAction",_=>true).SetVoidResult();
        return Render<OfflineVaultButton>(p=>p.Add(x=>x.ProjectId,project).Add(x=>x.VaultId,vault));
    }
    private object? Originals()=>_module.Invocations.Single(i=>i.Identifier=="offlineAction"&&Equals(i.Arguments[0],"pin")).Arguments[3];
    [Fact]
    public async Task Originals_come_with_a_download_unless_the_person_says_otherwise()
    {
        var dialogs=Render<MudDialogProvider>();var button=Button(Guid.NewGuid(),Guid.NewGuid(),new(),5_000_000,40_000_000,60_000_000);
        var downloading=button.Find("button").ClickAsync(new());
        dialogs.WaitForAssertion(()=>Assert.Contains("(2 files, 100",dialogs.Markup));Assert.Contains("won’t all fit",dialogs.Markup);
        Assert.DoesNotContain(_module.Invocations,i=>i.Identifier=="offlineAction");
        await dialogs.Find("input[type=checkbox]").ChangeAsync(new(){Value=false});Assert.DoesNotContain("won’t all fit",dialogs.Markup);
        await dialogs.FindAll("button").Single(b=>b.TextContent.Trim()=="Download").ClickAsync(new());await downloading;
        Assert.Equal(false,Originals());
    }
    [Fact]
    public async Task A_vault_without_concept_art_downloads_without_a_question()
    {
        var dialogs=Render<MudDialogProvider>();var button=Button(Guid.NewGuid(),Guid.NewGuid(),new(),null);
        await button.Find("button").ClickAsync(new());Assert.Equal(true,Originals());Assert.Empty(dialogs.FindAll(".mud-dialog"));
    }
    [Fact]
    public void The_button_says_how_many_originals_are_still_to_come()
    {
        var button=Button(Guid.NewGuid(),Guid.NewGuid(),new(){Ready=true,Left=3},null);
        button.WaitForAssertion(()=>Assert.Equal(Icons.Material.Filled.Downloading,button.FindComponent<MudIconButton>().Instance.Icon));
        Assert.Contains("3 art files are still to come",button.Find("button").GetAttribute("aria-label"));
    }
    [Fact]
    public async Task The_menu_shows_the_file_on_its_way_and_switches_between_originals_and_previews()
    {
        _module.SetupVoid("offlineAction",_=>true).SetVoidResult();
        var id=Guid.NewGuid().ToString();var popovers=Render<MudPopoverProvider>();var cut=Render<OfflineSync>();
        OfflineSync.SyncStatus Status(bool originals)=>new(){Transfer=new(){Name="Ogre"},Vaults=[new(){Id=id,Name="Vault",Ready=true,Art=new(){Originals=originals,Left=originals?1:0,LeftBytes=originals?2_000_000:0,Total=2,TotalBytes=9_000_000}}]};
        await cut.InvokeAsync(()=>cut.Instance.Changed(Status(true)));await cut.InvokeAsync(()=>cut.Instance.Moved(new(){Name="Ogre",Share=.456}));
        cut.Find("button").Click();popovers.WaitForAssertion(()=>Assert.Contains("Downloading “Ogre” · 45%",popovers.Markup));Assert.Contains("1 art file still to download",popovers.Markup);
        await popovers.FindAll(".mud-menu-item").Single(e=>e.TextContent.Contains("Keep only previews")).ClickAsync(new());
        Assert.Equal(["originals",null,id,false],_module.Invocations.Last(i=>i.Identifier=="offlineAction").Arguments);
        await cut.InvokeAsync(()=>cut.Instance.Changed(Status(false)));cut.Find("button").Click();
        popovers.WaitForAssertion(()=>Assert.Contains("Download original art files (9",popovers.Markup));
    }
}
