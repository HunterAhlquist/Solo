using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Solo.Roadmap.Contracts;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;

namespace Solo.Roadmap.Client;

/// <summary>
/// Manages a project's roadmap list, live updates, and create/rename dialogs
/// for roadmap list surfaces (sidebar nav, project home, and project card).
/// </summary>
internal sealed class RoadmapListState(
    ISoloClientApi client,
    ISoloLiveTopics live,
    IJSRuntime js,
    Func<ProjectSummaryDto> getProject,
    bool offersCreate,
    Func<Task> onChanged) : IAsyncDisposable
{
    private IAsyncDisposable? _live;

    private ProjectSummaryDto Project => getProject();

    public bool CanCreate { get; private set; }
    public List<RoadmapSummaryDto>? Roadmaps { get; private set; }
    public string? Error { get; private set; }

    private RoadmapApi Api => new(client);

    public string Href(RoadmapSummaryDto roadmap) => $"projects/{Project.Alias}/roadmaps/{roadmap.Id}";

    public async Task InitializeAsync()
    {
        RoadmapNavEvents.Changed += OnRoadmapsChanged;
        _ = RoadmapAssets.EnsureStylesAsync(js, Api);

        // IsOwner rides in with the project; only non-owners need to check super-admin status.
        var canCreate = offersCreate && !Project.IsOwner
            ? Api.IsSuperAdminAsync()
            : Task.FromResult(Project.IsOwner);

        await LoadAsync();
        CanCreate = offersCreate && await canCreate;
        _live = await live.SubscribeAsync(Project.Id, RoadmapTopics.List, _ => ReloadAsync());
    }

    public async Task ReloadAsync()
    {
        await LoadAsync();
        await onChanged();
    }

    public async Task CreateAsync(IDialogService dialogs, ISnackbar snackbar, NavigationManager navigation)
    {
        var dialog = await dialogs.ShowAsync<RoadmapTitleDialog>($"New roadmap in {Project.Name}");
        if (await dialog.Result is not { Canceled: false, Data: string title })
        {
            return;
        }

        try
        {
            var created = await Api.CreateAsync(Project.Id, title);
            RoadmapNavEvents.Raise(Project.Id);
            navigation.NavigateTo($"projects/{Project.Alias}/roadmaps/{created.Id}");
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            snackbar.Add(e.Message, Severity.Error);
        }
    }

    public async Task RenameAsync(RoadmapSummaryDto roadmap, IDialogService dialogs, ISnackbar snackbar)
    {
        var dialog = await dialogs.ShowAsync<RoadmapTitleDialog>("Rename roadmap",
            new DialogParameters<RoadmapTitleDialog>
            {
                { d => d.InitialTitle, roadmap.Title },
                { d => d.SaveText, "Rename" },
            });
        if (await dialog.Result is not { Canceled: false, Data: string title } || title == roadmap.Title)
        {
            return;
        }

        try
        {
            await Api.RenameAsync(Project.Id, roadmap.Id, title, roadmap.Version);
            RoadmapNavEvents.Raise(Project.Id);
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            await ReloadAsync();
            snackbar.Add("Someone else changed this roadmap first. It's been refreshed; try again.", Severity.Warning);
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            snackbar.Add(e.Message, Severity.Error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        RoadmapNavEvents.Changed -= OnRoadmapsChanged;
        if (_live is not null)
        {
            await _live.DisposeAsync();
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            Roadmaps = await Api.ListAsync(Project.Id);
            Error = null;
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Error = "Couldn't load roadmaps.";
        }
    }

    private void OnRoadmapsChanged(Guid projectId)
    {
        if (projectId == Project.Id)
        {
            _ = ReloadAsync();
        }
    }
}
