using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;
using Solo.Roadmap.Contracts;
using Solo.Shared;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;
using Solo.Shared.Hubs;

namespace Solo.Roadmap.Client;

public sealed partial class RoadmapPage
{
    /// <summary>Pixels per day column. Also written to --roadmap-day-width, so CSS and layout agree.</summary>
    public const int DayWidth = 40;

    /// <summary>Pixels per line of the grid.</summary>
    public const int RowHeight = 40;

    /// <summary>How wide a bar has to be before its assignees' avatars fit beside the name.</summary>
    private const int AvatarBarWidth = 200;

    /// <summary>Avatars of others on the page before the rest fold into a count, as in the task drawer.</summary>
    private const int MaxPresent = 4;

    private ElementReference _scroller;
    private DotNetObjectReference<RoadmapPage>? _self;
    private IJSObjectReference? _timelineHandle;

    /// <summary>
    /// The attach in flight. Attaching awaits the module import, and any render
    /// that lands meanwhile would otherwise start a second one — two sets of
    /// gesture handlers on one grid, and every click on it counted twice.
    /// </summary>
    private Task? _attaching;

    private (string Alias, Guid Roadmap)? _loadedFor;

    private ProjectSummaryDto? _project;

    /// <summary>Deleting the roadmap is the project owners', and the super admin's.</summary>
    private bool _canDelete;
    private RoadmapTimelineDto? _timeline;
    private List<RoadmapEntryDto> _entries = [];

    /// <summary>The roadmap's milestones, earliest first.</summary>
    private List<RoadmapMilestoneDto> _milestones = [];
    private TimelineWindow _window = new(default, default);
    private DateOnly _today;
    private (int First, int Last) _rendered;
    private Dictionary<Guid, ProjectMemberDto> _members = [];
    private readonly Dictionary<Guid, LabelDto> _labels = [];
    private readonly HashSet<Guid> _labelBoards = [];
    private string? _error;

    /// <summary>The entries selected for the bar menu to act on together.</summary>
    private readonly HashSet<Guid> _selected = [];

    /// <summary>Where a Shift-click's run of rows starts: the bar last clicked or Cmd/Ctrl-clicked.</summary>
    private Guid? _anchor;

    private IAsyncDisposable? _live;

    /// <summary>On a person's own roadmap, core's word that one of their tasks changed.</summary>
    private IAsyncDisposable? _liveAssigned;

    /// <summary>Who's signed in, on their own roadmap: a task they hand to someone else leaves it.</summary>
    private Guid _me;
    private IReadOnlyList<TopicPresenceEntry> _present = [];
    private PresenceMode _reported;
    private bool _gesturing;
    private bool _inDialog;

    /// <summary>This person's saves in flight, from the optimistic redraw to the server's answer.</summary>
    private int _saving;

    /// <summary>Counts this person's changes, so a read that started before one can tell it's behind.</summary>
    private int _edits;

    /// <summary>Someone else changed the roadmap and this page hasn't caught up yet.</summary>
    private bool _stale;

    private bool _catchingUp;

    [Inject] private ISoloClientApi Client { get; set; } = null!;

    [Inject] private ISoloTaskDrawer Drawer { get; set; } = null!;

    [Inject] private ISoloTaskPicker Picker { get; set; } = null!;

    [Inject] private ISoloContextMenu Menu { get; set; } = null!;

    [Inject] private IJSRuntime JS { get; set; } = null!;

    [Inject] private IDialogService Dialogs { get; set; } = null!;

    [Inject] private ISnackbar Snackbar { get; set; } = null!;

    [Inject] private NavigationManager Navigation { get; set; } = null!;

    [Inject] private ISoloLiveTopics Live { get; set; } = null!;

    [Parameter]
    public string ProjectAlias { get; set; } = "";

    [Parameter]
    public Guid RoadmapId { get; set; }

    /// <summary>
    /// The person's own roadmap instead of a project's: every task assigned to
    /// them, from all their projects, embedded on the dashboard rather than a
    /// page of its own. Rows and bars are theirs to move, and moving a bar
    /// plans the task without touching its dates. No header, no adding or
    /// removing, no milestones.
    /// </summary>
    [Parameter]
    public bool Personal { get; set; }

    private RoadmapApi Api => new(Client);

    /// <summary>The board's write rule: an owner, or a read/write member. A person's own roadmap is always theirs to arrange.</summary>
    private bool CanWrite =>
        Personal || (_project is { } project && (project.IsOwner || project.Role == ProjectRole.ReadWrite));

    private bool Loaded => _timeline is not null && (Personal || _project is not null);

    // -- Loading ------------------------------------------------------------------

    protected override void OnInitialized()
    {
        _self = DotNetObjectReference.Create(this);
        Drawer.Changed += OnDrawerChanged;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedFor is (var alias, var roadmap) &&
            string.Equals(alias, ProjectAlias, StringComparison.OrdinalIgnoreCase) && roadmap == RoadmapId)
        {
            return;
        }

        _loadedFor = (ProjectAlias, RoadmapId);
        await StopLiveAsync();
        await DetachTimelineAsync();
        _timeline = null;
        _error = null;
        _selected.Clear();
        _anchor = null;
        _gesturing = false;
        _stale = false;

        // In parallel with the reads, so the grid's first frame is already styled.
        var styles = RoadmapAssets.EnsureStylesAsync(JS, Api);
        await LoadAsync();
        await styles;
    }

    private async Task LoadAsync()
    {
        if (Personal)
        {
            await LoadMineAsync();
            return;
        }

        var canDelete = Api.IsSuperAdminAsync();
        try
        {
            _project = (await Api.ProjectsAsync()).FirstOrDefault(p =>
                string.Equals(p.Alias, ProjectAlias, StringComparison.OrdinalIgnoreCase));
            _canDelete = await canDelete || _project?.IsOwner == true;
            if (_project is null)
            {
                _error = "That project doesn't exist, or you aren't a member of it.";
                return;
            }

            // Listening before the read, so a change made while it's on its way isn't missed.
            await StartLiveAsync();
            Show(await Api.TimelineAsync(_project.Id, RoadmapId));
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            _error = "That roadmap doesn't exist — it may have been deleted.";
            await StopLiveAsync();
            return;
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            _error = "Couldn't load this roadmap.";
            await StopLiveAsync();
            return;
        }

        await LoadPeopleAndLabelsAsync();
        await CatchUpAsync();
    }

    private async Task LoadMineAsync()
    {
        try
        {
            _me = (await Api.MeAsync())?.Id ?? Guid.Empty;
            await StartLiveAsync();
            Show(await ReadTimelineAsync());
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            _error = "Couldn't load your roadmap.";
            await StopLiveAsync();
            return;
        }

        await LoadPeopleAndLabelsAsync();
        await CatchUpAsync();
    }

    /// <summary>
    /// The timeline as the server has it. A person's own is read with the
    /// browser's today, which is where a task new to it is anchored.
    /// </summary>
    private Task<RoadmapTimelineDto> ReadTimelineAsync() => Personal
        ? Api.MyTimelineAsync()
        : Api.TimelineAsync(_project!.Id, RoadmapId);

    /// <summary>Opens the roadmap: its rows, and a view around the day it starts on.</summary>
    private void Show(RoadmapTimelineDto timeline)
    {
        _timeline = timeline;
        _entries = timeline.Entries.ToList();
        _milestones = timeline.Milestones.OrderBy(m => m.Day).ToList();
        _today = DateOnly.FromDateTime(DateTime.Now);
        _window = TimelineWindow.Around(_today, timeline.Settings);

        // Until the browser reports the real viewport, render around where the
        // view is about to open.
        var start = _window.IndexOf(_window.Clamp(StartingDay()));
        _rendered = Viewport.Rendered((start, start + 40), _window.Days);
    }

    /// <summary>
    /// Takes the server's copy of an open roadmap without moving the view: the
    /// window, the scroll position and the columns drawn all stay put.
    /// </summary>
    private void Apply(RoadmapTimelineDto timeline)
    {
        _timeline = timeline;
        _entries = timeline.Entries.ToList();
        _milestones = timeline.Milestones.OrderBy(m => m.Day).ToList();
        _selected.IntersectWith(_entries.Select(e => e.Id));
    }

    /// <summary>Who's who and which colour each label is — fetched once, and never allowed to block the grid.</summary>
    private async Task LoadPeopleAndLabelsAsync()
    {
        try
        {
            var members = Personal ? (await Api.AssignedTasksAsync()).Members : await Api.MembersAsync(_project!.Id);
            _members = members
                .Where(m => m.UserId is not null)
                .GroupBy(m => m.UserId!.Value)
                .ToDictionary(g => g.Key, g => g.First());
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            // Bars and the missed table go without avatars.
        }

        await LoadLabelsAsync();
    }

    /// <summary>
    /// Labels are per board; fetch any board's whose tasks are on the roadmap and
    /// not yet known. True when that learned any.
    /// </summary>
    private async Task<bool> LoadLabelsAsync()
    {
        var learned = false;
        foreach (var boardId in _entries.Select(e => e.Task.BoardId).Distinct().Where(_labelBoards.Add).ToList())
        {
            try
            {
                foreach (var label in await Client.GetAsync<List<LabelDto>>($"api/boards/{boardId}/labels"))
                {
                    _labels[label.Id] = label;
                    learned = true;
                }
            }
            catch (Exception e) when (e is SoloApiException or HttpRequestException)
            {
                _labelBoards.Remove(boardId);
            }
        }

        return learned;
    }

    private async Task ReloadAsync()
    {
        if (!Personal && _project is null)
        {
            return;
        }

        try
        {
            Apply(await ReadTimelineAsync());
            await LoadLabelsAsync();
            await RefreshTimelineAsync();
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add("Couldn't refresh this roadmap.", Severity.Warning);
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_timeline is null || _error is not null)
        {
            return;
        }

        if (_timelineHandle is null)
        {
            _attaching ??= AttachTimelineAsync();
            await _attaching;
            return;
        }

        await RefreshTimelineAsync();
    }

    private async Task AttachTimelineAsync()
    {
        try
        {
            var module = await RoadmapAssets.ModuleAsync(JS, Api);
            _timelineHandle = await module.InvokeAsync<IJSObjectReference>("attach", _scroller, _self, new
            {
                dayWidth = DayWidth,
                rowHeight = RowHeight,
                days = _window.Days,
                canWrite = CanWrite,
                firstDay = _window.First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
            await ScrollToDayAsync(_window.IndexOf(StartingDay()));
        }
        catch (Exception e) when (e is JSException or InvalidOperationException)
        {
            // No module means no scroll tracking or gestures. The grid still
            // renders around the opening day, and clicks still open tasks.
        }
    }

    private async Task RefreshTimelineAsync()
    {
        if (_timelineHandle is null)
        {
            return;
        }

        try
        {
            await _timelineHandle.InvokeVoidAsync("configure",
                new { days = _window.Days, canWrite = CanWrite });
            await _timelineHandle.InvokeVoidAsync("refresh");
        }
        catch (JSDisconnectedException)
        {
        }
    }

    /// <remarks>
    /// The handle leaves the field before anything is awaited: a render landing
    /// mid-dispose would otherwise refresh through a reference already disposed.
    /// </remarks>
    private async Task DetachTimelineAsync()
    {
        var handle = _timelineHandle;
        _timelineHandle = null;
        _attaching = null;
        if (handle is null)
        {
            return;
        }

        try
        {
            await handle.InvokeVoidAsync("dispose");
            await handle.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }

    private async Task ScrollToDayAsync(int index)
    {
        if (_timelineHandle is not null)
        {
            await _timelineHandle.InvokeVoidAsync("scrollToDay", Math.Clamp(index, 0, _window.Days - 1));
        }
    }

    /// <summary>Where the view opens: the oldest start among rows in flight today, or today.</summary>
    private DateOnly StartingDay() =>
        Timeline.StartingDay(_entries.Select(Timeline.Span), _today);


    // -- The task drawer --------------------------------------------------------------

    private async Task OpenTaskAsync(RoadmapEntryDto entry)
    {
        try
        {
            await Drawer.OpenAsync(entry.Task.Id);
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add(e.Message, Severity.Error);
        }
    }

    /// <summary>Keeps a row in step with what the drawer did to its task.</summary>
    private void OnDrawerChanged(TaskDrawerChange change) => _ = InvokeAsync(async () =>
    {
        var entry = _entries.FirstOrDefault(e => e.Task.Id == change.TaskId);
        if (entry is null)
        {
            return;
        }

        _edits++;

        switch (change.Kind)
        {
            case TaskDrawerChangeKind.Saved when change.Task is { } saved:
                Replace(entry.Id, saved);
                if (Personal && !saved.AssigneeIds.Contains(_me))
                {
                    // Handed to someone else: no longer theirs to plan.
                    _entries.RemoveAll(e => e.Id == entry.Id);
                    _selected.Remove(entry.Id);
                }

                break;
            case TaskDrawerChangeKind.Deleted:
                _entries.Remove(entry);
                _selected.Remove(entry.Id);
                break;
            case TaskDrawerChangeKind.Moved:
                // Still in the project, on another board: the board alias in the
                // row is stale, and the timeline read knows the new one.
                await ReloadAsync();
                break;
        }

        StateHasChanged();
    });


    // -- The roadmap itself -------------------------------------------------------------

    private async Task RenameAsync()
    {
        if (_timeline is null || _project is null)
        {
            return;
        }

        var result = await AskAsync<RoadmapTitleDialog>("Rename roadmap",
            new DialogParameters<RoadmapTitleDialog>
            {
                { d => d.InitialTitle, _timeline.Title },
                { d => d.SaveText, "Rename" },
            });
        if (result is not { Canceled: false, Data: string title } || title == _timeline.Title)
        {
            return;
        }

        await using var saving = Saving();
        try
        {
            var renamed = await Api.RenameAsync(_project.Id, RoadmapId, title, _timeline.Version);
            _timeline = _timeline with { Title = renamed.Title, Version = renamed.Version };
            RoadmapNavEvents.Raise(_project.Id);
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            await ReloadAsync();
            Snackbar.Add("Someone else changed this roadmap first. It's been refreshed; try again.", Severity.Warning);
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add(e.Message, Severity.Error);
        }
    }

    private async Task DeleteAsync()
    {
        if (_timeline is null || _project is null)
        {
            return;
        }

        var result = await AskAsync<RoadmapConfirmDialog>("Delete roadmap",
            new DialogParameters<RoadmapConfirmDialog>
            {
                { d => d.Message, $"Delete the roadmap \"{_timeline.Title}\"? Its tasks stay where they are." },
            });
        if (result is not { Canceled: false })
        {
            return;
        }

        try
        {
            await Api.DeleteAsync(_project.Id, RoadmapId);
            RoadmapNavEvents.Raise(_project.Id);
            Navigation.NavigateTo($"projects/{_project.Alias}");
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add(e.Message, Severity.Error);
        }
    }

    /// <summary>Shows a dialog, with this person reported as editing for as long as it's open.</summary>
    private Task<DialogResult?> AskAsync<TDialog>(
        string title, DialogParameters<TDialog> parameters, DialogOptions? options = null)
        where TDialog : IComponent =>
        WhileEditingAsync(async () =>
        {
            var dialog = await Dialogs.ShowAsync<TDialog>(title, parameters, options ?? new DialogOptions());
            return await dialog.Result;
        });

    /// <summary>
    /// Reports this person as editing while <paramref name="ask"/> has a dialog
    /// open, the host's task picker included.
    /// </summary>
    private async Task<T> WhileEditingAsync<T>(Func<Task<T>> ask)
    {
        _inDialog = true;
        await ReportPresenceAsync();
        try
        {
            return await ask();
        }
        finally
        {
            _inDialog = false;
            await ReportPresenceAsync();
        }
    }


    // -- Rendering helpers -------------------------------------------------------------

    private RoadmapEntryDto? Find(string entryId) =>
        Guid.TryParse(entryId, out var id) ? _entries.FirstOrDefault(e => e.Id == id) : null;

    private TimelineLayout Layout() => Timeline.Layout(_entries, _window);

    private BarPlacement Place(RoadmapEntryDto entry) => _window.Place(Timeline.Span(entry));

    private static IEnumerable<string> RowIds(IEnumerable<RoadmapEntryDto> entries) =>
        RoadmapTimelineView.RowIds(entries);

    private sealed class Ranked(RoadmapEntryDto entry)
    {
        public RoadmapEntryDto Entry { get; } = entry;

        public decimal Rank { get; set; } = entry.Rank;
    }

    private RoadmapMilestoneDto? FindMilestone(string milestoneId) =>
        Guid.TryParse(milestoneId, out var id) ? _milestones.FirstOrDefault(m => m.Id == id) : null;

    private void Replace(Guid entryId, TaskDto task)
    {
        var index = _entries.FindIndex(e => e.Id == entryId);
        if (index >= 0)
        {
            _entries[index] = _entries[index] with { Task = task };
        }
    }

    private void Plan(Guid entryId, RoadmapScheduleDto? schedule)
    {
        var index = _entries.FindIndex(e => e.Id == entryId);
        if (index >= 0)
        {
            _entries[index] = _entries[index] with { Schedule = schedule };
        }
    }

    private string Serial(RoadmapEntryDto entry) =>
        RoadmapTimelineView.Serial(entry, _project?.Alias ?? ProjectAlias);

    private string BoardHref(RoadmapEntryDto entry) =>
        RoadmapTimelineView.BoardHref(entry, _project?.Alias ?? ProjectAlias);

    private static string Where(RoadmapEntryDto entry) => RoadmapTimelineView.Where(entry);

    private IReadOnlyList<ProjectMemberDto> Assignees(TaskDto task) =>
        task.AssigneeIds.Select(id => _members.GetValueOrDefault(id)).OfType<ProjectMemberDto>().ToList();

    private List<RoadmapEntryDto> Missed() => RoadmapTimelineView.Missed(_entries, _today);

    private string BodyStyle(TimelineLayout layout) =>
        RoadmapTimelineView.BodyStyle(layout, _window, _timeline!.Settings, DayWidth, RowHeight);

    private string BarClass(RoadmapEntryDto entry) =>
        RoadmapTimelineView.BarClass(entry, _selected.Contains(entry.Id), _today);

    private string BarStyle(RoadmapEntryDto entry, BarPlacement place) =>
        RoadmapTimelineView.BarStyle(entry, place, _window, _labels, DayWidth);

    private string BarTitle(RoadmapEntryDto entry, DaySpan span) =>
        RoadmapTimelineView.BarTitle(entry, span, _project?.Alias ?? ProjectAlias, Personal);

    private static string? Overrun(RoadmapEntryDto entry) => RoadmapTimelineView.Overrun(entry);

    private IEnumerable<RoadmapMilestoneDto> Placed() =>
        _milestones.Where(m => m.Day >= _window.First && m.Day <= _window.Last);

    private string MilestoneClass(RoadmapMilestoneDto milestone, string element) =>
        RoadmapTimelineView.MilestoneClass(milestone, element, CanWrite, _today, _timeline!.Settings);

    private string MilestoneStyle(RoadmapMilestoneDto milestone) =>
        RoadmapTimelineView.MilestoneStyle(milestone, _window, DayWidth);

    private static string MilestoneTitle(RoadmapMilestoneDto milestone) =>
        RoadmapTimelineView.MilestoneTitle(milestone);

    private string DayClass(DateOnly day) => RoadmapTimelineView.DayClass(day, _today);

    private static string Weekday(DateOnly day) => RoadmapTimelineView.Weekday(day);

    private IEnumerable<RoadmapTimelineView.MonthSegment> Months() =>
        RoadmapTimelineView.Months(_window, _rendered);
}
