using MudBlazor;
using Solo.DesignDocs.Contracts;
namespace Solo.DesignDocs.Client;

internal static class DocDialogs
{
    public static async Task<string?> Name(IDialogService dialogs, string title, string initial="", string label="Name", int maxLength=200)
    {
        var d=await dialogs.ShowAsync<DocNameDialog>(title,new DialogParameters<DocNameDialog>{{x=>x.InitialName,initial},{x=>x.Label,label},{x=>x.MaxLength,maxLength}});
        return await d.Result is {Canceled:false,Data:string name}?name:null;
    }
    // "remove" takes only the embed out of the note; "delete" also deletes the stored attachment.
    public static async Task<string?> RemoveAttachment(IDialogService dialogs,string name,string kind)
    {
        var d=await dialogs.ShowAsync<DocRemoveAttachmentDialog>("Remove "+kind,
            new DialogParameters<DocRemoveAttachmentDialog>{{x=>x.Name,name},{x=>x.Kind,kind}});
        if(await d.Result is not {Canceled:false,Data:string choice})return null;
        if(choice!="delete")return "remove";
        return await Confirm(dialogs,"Delete "+kind,
            $"Delete “{name}” permanently? It is deleted from the vault{(kind=="concept art"?" with all its versions":"")} and cannot be recovered. Other notes that embed it will show it as unavailable.",
            "Delete permanently")?"delete":null;
    }
    // For art whose file holds no picture that can be read: "choose" one, "keep" the one shown now, or go on with "none".
    public static async Task<string?> ArtPreview(IDialogService dialogs,string name,bool canKeep,string? problem)
    {
        var d=await dialogs.ShowAsync<ArtPreviewDialog>("No preview in this file",new DialogParameters<ArtPreviewDialog>{{x=>x.Name,name},{x=>x.CanKeep,canKeep},{x=>x.Problem,problem}});
        return await d.Result is {Canceled:false,Data:string choice}?choice:null;
    }
    // For art with changes on this computer that were never uploaded: go on with "mine", or start over from the "current" version.
    public static async Task<string?> ChooseEdit(IDialogService dialogs,string title,bool changed,IReadOnlyList<string> beside)
    {
        var d=await dialogs.ShowAsync<EditChoiceDialog>("Changes that weren’t uploaded",new DialogParameters<EditChoiceDialog>{{x=>x.Title,title},{x=>x.Changed,changed},{x=>x.Beside,beside}});
        return await d.Result is {Canceled:false,Data:string choice}?choice:null;
    }
    // Whether the originals are kept on this device too; null when the download was called off.
    public static async Task<bool?> Download(IDialogService dialogs,IReadOnlyList<ArtDto> art,long? room)
    {
        var d=await dialogs.ShowAsync<DownloadDialog>("Download vault",new DialogParameters<DownloadDialog>{{x=>x.Art,art},{x=>x.Room,room}});
        return await d.Result is {Canceled:false,Data:bool originals}?originals:null;
    }
    // Whether the originals go into the ZIP too; null when the export was called off.
    public static async Task<bool?> Export(IDialogService dialogs,IReadOnlyList<ArtDto> art)
    {
        var d=await dialogs.ShowAsync<ExportDialog>("Export zip",new DialogParameters<ExportDialog>{{x=>x.Art,art}});
        return await d.Result is {Canceled:false,Data:bool originals}?originals:null;
    }
    public static async Task<bool> Confirm(IDialogService dialogs,string title,string message,string action="Delete",Color color=Color.Error)
    {
        var d=await dialogs.ShowAsync<DocConfirmDialog>(title,new DialogParameters<DocConfirmDialog>{{x=>x.Message,message},{x=>x.ConfirmText,action},{x=>x.ConfirmColor,color}});
        return await d.Result is {Canceled:false};
    }
    // For what must be seen above the attachment viewer, which dims a snackbar and can cover it.
    public static async Task Tell(IDialogService dialogs,string title,string message)
    {
        var d=await dialogs.ShowAsync<DocConfirmDialog>(title,new DialogParameters<DocConfirmDialog>{{x=>x.Message,message},{x=>x.ConfirmText,"OK"},{x=>x.ConfirmColor,Color.Primary},{x=>x.Tells,true}});
        await d.Result;
    }
}
