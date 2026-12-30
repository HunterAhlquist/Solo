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
    // -- From roadmap.js --------------------------------------------------------------

    [JSInvokable]
    public Task OnViewport(double scrollLeft, double width) => InvokeAsync(() =>
    {
        var visible = Viewport.Visible(scrollLeft, width, DayWidth, _window.Days);
        if (Viewport.NeedsRecut(visible, _rendered, _window.Days))
        {
            _rendered = Viewport.Rendered(visible, _window.Days);
            StateHasChanged();
        }
    });

    /// <summary>A bar picked up (or put down) to drag or resize.</summary>
    [JSInvokable]
    public Task OnGesture(bool active) => InvokeAsync(async () =>
    {
        _gesturing = active;
        await ReportPresenceAsync();
        await CatchUpAsync();
    });

    /// <summary>A plain click on a bar: the selection gives way to the task it opens.</summary>
    [JSInvokable]
    public Task OnBarClick(string entryId) => InvokeAsync(async () =>
    {
        if (Find(entryId) is not { } entry)
        {
            return;
        }

        _anchor = entry.Id;
        if (_selected.Count > 0)
        {
            _selected.Clear();
            StateHasChanged();
        }

        await OpenTaskAsync(entry);
    });

    /// <summary>
    /// Cmd-click (Ctrl-click off a Mac) adds a bar to the selection or takes it
    /// out; Shift-click selects the run of rows from the last one clicked.
    /// </summary>
    [JSInvokable]
    public Task OnBarSelect(string entryId, bool range) => InvokeAsync(() =>
    {
        if (CanWrite && Find(entryId) is { } entry)
        {
            Select(entry, range);
            StateHasChanged();
        }
    });

    /// <summary>
    /// The bars a box dragged across the grid touched, scrolled out of view or
    /// not. <paramref name="additive"/> (Cmd/Ctrl or Shift held) keeps what was
    /// already selected.
    /// </summary>
    [JSInvokable]
    public Task OnMarquee(string[] entryIds, bool additive) => InvokeAsync(() =>
    {
        if (!CanWrite)
        {
            return;
        }

        if (!additive)
        {
            _selected.Clear();
            _anchor = null;
        }

        _selected.UnionWith(entryIds.Select(Find).OfType<RoadmapEntryDto>().Select(e => e.Id));
        StateHasChanged();
    });

    /// <summary>A click on the grid away from the bars, or Escape.</summary>
    [JSInvokable]
    public Task OnClearSelection() => InvokeAsync(() =>
    {
        if (_selected.Count > 0)
        {
            _selected.Clear();
            StateHasChanged();
        }
    });

    [JSInvokable]
    public Task OnBarMenu(string entryId, double clientX, double clientY) =>
        Find(entryId) is { } entry
            ? InvokeAsync(() => ShowBarMenuAsync(entry, clientX, clientY))
            : Task.CompletedTask;

    /// <summary>
    /// A right-click (or a long press) on a day no bar covers, on
    /// <paramref name="line"/> of the grid: a task added from it goes on that
    /// line's row if it fits there.
    /// </summary>
    [JSInvokable]
    public Task OnDayMenu(int index, int line, double clientX, double clientY) => InvokeAsync(async () =>
    {
        if (_selected.Count > 0)
        {
            _selected.Clear();
            StateHasChanged();
        }

        if (!CanWrite)
        {
            return;
        }

        var day = _window.DayAt(Math.Clamp(index, 0, _window.Days - 1));

        // The row by an entry on it rather than its place, which a change heard
        // while the picker is open could shift.
        var lines = Layout().Lines;
        var beside = line >= 0 && line < lines.Count ? lines[line].Entries[0].Id : (Guid?)null;
        // Milestones are a project's, and a person's own roadmap spans projects.
        var items = new List<ContextMenuItem>
        {
            new(AddItem, $"Add a task on {Dates.Day(day)}") { Icon = Icons.Material.Filled.Add },
        };
        if (!Personal)
        {
            items.Add(new ContextMenuItem(AddMilestoneItem, $"Add a milestone on {Dates.Day(day)}")
            {
                Icon = Icons.Material.Filled.Flag,
            });
        }

        switch (await Menu.ShowAsync(clientX, clientY, items))
        {
            case AddItem:
                await PickAsync(day, beside);
                break;
            case AddMilestoneItem:
                await AddMilestoneAsync(day);
                break;
        }
    });

    /// <summary>A click on a milestone's flag or line, without dragging it: writers get its dialog.</summary>
    [JSInvokable]
    public Task OnMilestoneClick(string milestoneId) =>
        CanWrite && FindMilestone(milestoneId) is { } milestone
            ? InvokeAsync(() => EditMilestoneAsync(milestone))
            : Task.CompletedTask;

    /// <summary>A right-click (or a long press) on a milestone's flag or line.</summary>
    [JSInvokable]
    public Task OnMilestoneMenu(string milestoneId, double clientX, double clientY) => InvokeAsync(async () =>
    {
        if (!CanWrite || FindMilestone(milestoneId) is not { } milestone)
        {
            return;
        }

        switch (await Menu.ShowAsync(clientX, clientY,
                [
                    new ContextMenuItem(EditItem, "Edit milestone") { Icon = Icons.Material.Filled.Edit },
                    new ContextMenuItem(RemoveItem, "Delete milestone")
                    {
                        Icon = Icons.Material.Filled.Delete,
                        Danger = true,
                        SeparatorBefore = true,
                    },
                ]))
        {
            case EditItem:
                await EditMilestoneAsync(milestone);
                break;
            case RemoveItem:
                await DeleteMilestoneAsync(milestone);
                break;
        }
    });

    /// <summary>A milestone's flag or line dropped on column <paramref name="index"/>.</summary>
    [JSInvokable]
    public Task OnMilestoneMove(string milestoneId, int index) => InvokeAsync(() =>
    {
        if (CanWrite && FindMilestone(milestoneId) is { } milestone)
        {
            // As with a bar, the line settles where it was dropped and the save finishes on its own.
            _ = SaveMilestoneAsync(milestone,
                milestone with { Day = _window.DayAt(Math.Clamp(index, 0, _window.Days - 1)) });
        }
    });

    /// <summary>Delete, or Cmd-Delete on a Mac: the selection comes off the roadmap, as from the bar menu.</summary>
    [JSInvokable]
    public Task OnRemoveSelected() => InvokeAsync(async () =>
    {
        if (CanWrite && _selected.Count > 0)
        {
            await RemoveAsync(_entries.Where(e => _selected.Contains(e.Id)).ToList());
            StateHasChanged();
        }
    });

    /// <summary>
    /// A bar dropped up or down, taking the rest of the selection with it when
    /// it's part of one. With <paramref name="join"/>, they go on row
    /// <paramref name="row"/> beside its bars, if none overlaps another; without,
    /// they land together on rows of their own just above row
    /// <paramref name="row"/> (the row count: below the last), in the order they
    /// had, bars that shared a row still sharing one. Moved here at once, as the
    /// server will move them, then saved; a failed save puts them back.
    /// </summary>
    [JSInvokable]
    public Task OnRowDrop(string entryId, int row, bool join) => InvokeAsync(async () =>
    {
        if (!CanWrite || Find(entryId) is not { } dropped)
        {
            return;
        }

        var rows = Layout().Rows;
        var moving = Dragged(dropped);
        var movingIds = moving.Select(e => e.Id).ToHashSet();
        var staying = rows.Select(r => r.Where(e => !movingIds.Contains(e.Id)).ToList()).ToList();
        var ranked = _entries.Select(e => new Ranked(e)).ToList();
        Guid? joinId = null, preceding = null, following = null;
        if (join)
        {
            // roadmap.js offers a row only where everything fits; this is the
            // page's own check of the same, against its own copy.
            if (row < 0 || row >= rows.Count || staying[row] is not [var beside, ..] ||
                !Timeline.Fits(moving.Select(Place), staying[row].Select(Place)))
            {
                return;
            }

            joinId = beside.Id;
            RoadmapRanking.TryJoin(ranked, movingIds, beside.Id, r => r.Entry.Id, r => r.Rank, (r, rank) => r.Rank = rank);
        }
        else
        {
            // Named by rows that stay, as the server finds them: a row whose
            // every bar is moving is gone from between them.
            row = Math.Clamp(row, 0, rows.Count);
            preceding = staying.Take(row).LastOrDefault(r => r.Count > 0)?[0].Id;
            following = staying.Skip(row).FirstOrDefault(r => r.Count > 0)?[0].Id;
            RoadmapRanking.TryApplyBlockMove(ranked, movingIds, preceding, following,
                r => r.Entry.Id, r => r.Rank, (r, rank) => r.Rank = rank);
        }

        var before = _entries;
        var after = ranked.Select(r => r.Entry with { Rank = r.Rank }).ToList();
        if (RowIds(after).SequenceEqual(RowIds(before)))
        {
            return;
        }

        await using var saving = Saving();
        _entries = after;
        StateHasChanged();
        try
        {
            if (moving.Count == 1)
            {
                await (Personal
                    ? Api.RerankMineAsync(dropped.Id, preceding, following, joinId)
                    : Api.RerankAsync(_project!.Id, RoadmapId, dropped.Id, preceding, following, joinId));
            }
            else
            {
                await (Personal
                    ? Api.RerankManyMineAsync([.. movingIds], preceding, following, joinId)
                    : Api.RerankManyAsync(_project!.Id, RoadmapId, [.. movingIds], preceding, following, joinId));
            }
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            _entries = before;
            var what = moving.Count == 1 ? Serial(dropped) : $"{moving.Count} tasks";
            Snackbar.Add($"Couldn't move {what}: {e.Message}", Severity.Error);
            StateHasChanged();
        }
    });

    /// <summary>
    /// A row dragged <paramref name="days"/> along the timeline, with the rest of
    /// the selection when it's part of one: every bar moves the same number of
    /// days, keeping its length, and they all stop when the first reaches the
    /// window's edge. A task with dates is rescheduled through core like any
    /// resize; a no-deadline pill has no dates to move, so the roadmap moves the
    /// day it's drawn on.
    /// </summary>
    /// <remarks>
    /// Returns once the bars are redrawn in their new places and leaves the saves
    /// to finish on their own, so the bars settle the moment they're dropped
    /// rather than staying lifted until the server answers. Each save puts its
    /// own bar back if it fails.
    /// </remarks>
    [JSInvokable]
    public Task OnMove(string entryId, int days) => InvokeAsync(() =>
    {
        if (!CanWrite || Find(entryId) is not { } entry)
        {
            return;
        }

        var moving = Dragged(entry);
        var shift = moving.Aggregate(days, (shift, e) => _window.ClampMove(Timeline.Span(e), shift));
        if (shift == 0)
        {
            return;
        }

        _ = moving.Count == 1 ? ReportAsync(ShiftAsync(entry, shift)) : ShiftTogetherAsync(moving, shift);
    });

    /// <summary>What a drag of this bar takes along: the whole selection when the bar is in it, else the bar alone.</summary>
    private List<RoadmapEntryDto> Dragged(RoadmapEntryDto entry) =>
        _selected.Count > 1 && _selected.Contains(entry.Id)
            ? _entries.Where(e => _selected.Contains(e.Id)).ToList()
            : [entry];

    /// <summary>
    /// Saves every bar's move at once, and says once how many didn't stick
    /// rather than once per bar.
    /// </summary>
    private async Task ShiftTogetherAsync(IReadOnlyList<RoadmapEntryDto> moving, int days)
    {
        var failures = (await Task.WhenAll(moving.Select(e => ShiftAsync(e, days)))).OfType<SaveFailure>().ToList();
        if (failures.Count > 0)
        {
            Snackbar.Add($"{failures.Count} of {moving.Count} tasks couldn't move: {failures[0].Message}",
                Severity.Warning);
        }
    }

    private Task<SaveFailure?> ShiftAsync(RoadmapEntryDto entry, int days)
    {
        if (Timeline.IsPill(entry))
        {
            return SaveAnchorAsync(entry, entry.AnchorDay.AddDays(days));
        }

        var moved = Timeline.Move(Timeline.Span(entry), days);
        return SaveScheduleAsync(entry, (moved.Start, moved.End));
    }

    /// <summary>A bar's edge dropped on column <paramref name="index"/>.</summary>
    [JSInvokable]
    public Task OnResize(string entryId, string edge, int index) => InvokeAsync(async () =>
    {
        if (CanWrite && Find(entryId) is { } entry)
        {
            var side = edge == "start" ? Edge.Start : Edge.End;
            await RescheduleAsync(entry, Timeline.Resize(entry, side, _window.DayAt(index)));
        }
    });

    // -- Rescheduling -------------------------------------------------------------

    /// <summary>Why a save didn't stick, for whoever reports it: once per bar, or once for a group.</summary>
    private sealed record SaveFailure(string Message, Severity Severity);

    private Task RescheduleAsync(RoadmapEntryDto entry, (DateOnly? Start, DateOnly Deadline) dates) =>
        ReportAsync(SaveScheduleAsync(entry, dates));

    private async Task ReportAsync(Task<SaveFailure?> save)
    {
        if (await save is { } failure)
        {
            Snackbar.Add(failure.Message, failure.Severity);
        }
    }

    /// <summary>
    /// Where a dragged or resized bar's dates go: to the task, on a project's
    /// roadmap; on the person's own, to their plan for it, and the task's dates
    /// are left to the board.
    /// </summary>
    private Task<SaveFailure?> SaveScheduleAsync(RoadmapEntryDto entry, (DateOnly? Start, DateOnly Deadline) dates) =>
        Personal
            ? SavePlanAsync(entry, new RoadmapScheduleDto(dates.Start ?? Timeline.Span(entry).Start, dates.Deadline))
            : SaveTaskScheduleAsync(entry, dates);

    /// <summary>
    /// Saves new dates through core's schedule endpoint. The bar moves at once,
    /// before the first await; a conflict redraws it from the server's copy, and
    /// any other failure puts it back where it was.
    /// </summary>
    private async Task<SaveFailure?> SaveTaskScheduleAsync(RoadmapEntryDto entry, (DateOnly? Start, DateOnly Deadline) dates)
    {
        var before = entry.Task;
        if (before.StartAt == dates.Start && before.DeadlineAt == dates.Deadline)
        {
            return null;
        }

        await using var saving = Saving();
        Replace(entry.Id, before with { StartAt = dates.Start, DeadlineAt = dates.Deadline });
        StateHasChanged();
        SaveFailure? failure = null;
        try
        {
            Replace(entry.Id, await Api.SetScheduleAsync(before.Id, dates.Start, dates.Deadline, before.Version));
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            await RefetchTaskAsync(entry.Id, before);
            failure = new SaveFailure("Someone else changed this task. Try again.", Severity.Warning);
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Replace(entry.Id, before);
            failure = new SaveFailure(e.Message, Severity.Error);
        }

        StateHasChanged();
        return failure;
    }

    /// <summary>
    /// Saves the person's plan for a bar on their own roadmap, redrawn at once;
    /// a failed save puts it back. The task's dates don't move, so a plan that
    /// runs past the deadline is drawn as such rather than refused: it's their
    /// roadmap, and the bar says where the two part.
    /// </summary>
    private async Task<SaveFailure?> SavePlanAsync(RoadmapEntryDto entry, RoadmapScheduleDto plan)
    {
        if (entry.Schedule == plan)
        {
            return null;
        }

        await using var saving = Saving();
        Plan(entry.Id, plan);
        StateHasChanged();
        try
        {
            await Api.SetMyScheduleAsync(entry.Id, plan.Start, plan.End);
            return null;
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Plan(entry.Id, entry.Schedule);
            StateHasChanged();
            return new SaveFailure($"Couldn't move {Serial(entry)}: {e.Message}", Severity.Error);
        }
    }

    /// <summary>Puts the bars back on their tasks' dates, and keeps them following those.</summary>
    private async Task FollowTaskDatesAsync(IReadOnlyList<RoadmapEntryDto> targets)
    {
        await using var saving = Saving();
        foreach (var entry in targets.Where(e => e.Schedule is not null))
        {
            Plan(entry.Id, null);
            StateHasChanged();
            try
            {
                await Api.ClearMyScheduleAsync(entry.Id);
            }
            catch (Exception e) when (e is SoloApiException or HttpRequestException)
            {
                Plan(entry.Id, entry.Schedule);
                Snackbar.Add($"Couldn't reset {Serial(entry)}: {e.Message}", Severity.Error);
            }
        }

        StateHasChanged();
    }

    /// <summary>Moves a pill at once, before the first await; a failed save puts it back.</summary>
    private async Task<SaveFailure?> SaveAnchorAsync(RoadmapEntryDto entry, DateOnly day)
    {
        await using var saving = Saving();
        var index = _entries.FindIndex(e => e.Id == entry.Id);
        _entries[index] = entry with { AnchorDay = day };
        StateHasChanged();
        try
        {
            await (Personal
                ? Api.SetMyAnchorAsync(entry.Id, day)
                : Api.SetAnchorAsync(_project!.Id, RoadmapId, entry.Id, day));
            return null;
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            if (_entries.FindIndex(x => x.Id == entry.Id) is var at and >= 0)
            {
                _entries[at] = _entries[at] with { AnchorDay = entry.AnchorDay };
            }

            StateHasChanged();
            return new SaveFailure($"Couldn't move {Serial(entry)}: {e.Message}", Severity.Error);
        }
    }

    private async Task RefetchTaskAsync(Guid entryId, TaskDto fallback)
    {
        try
        {
            Replace(entryId, await Api.TaskAsync(fallback.Id));
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Replace(entryId, fallback);
        }
    }

    /// <summary>
    /// Keyboard resizing: Shift+←/→ moves the deadline a day, Alt+Shift+←/→ the
    /// start. Enter opens the task.
    /// </summary>
    private async Task OnBarKeyDownAsync(RoadmapEntryDto entry, KeyboardEventArgs e)
    {
        if (e.Key is "Enter" or " ")
        {
            await OpenTaskAsync(entry);
            return;
        }

        if (!CanWrite || !e.ShiftKey || e.Key is not ("ArrowLeft" or "ArrowRight"))
        {
            return;
        }

        var step = e.Key == "ArrowLeft" ? -1 : 1;
        var span = Timeline.Span(entry);
        var edge = e.AltKey ? Edge.Start : Edge.End;
        var day = _window.Clamp((edge == Edge.Start ? span.Start : span.End).AddDays(step));
        await RescheduleAsync(entry, Timeline.Resize(entry, edge, day));
    }

    // -- Milestones -------------------------------------------------------------------

    /// <summary>Shift+←/→ moves a milestone a day, as it does a bar's deadline. Enter opens its dialog.</summary>
    private async Task OnMilestoneKeyDownAsync(RoadmapMilestoneDto milestone, KeyboardEventArgs e)
    {
        if (!CanWrite)
        {
            return;
        }

        if (e.Key is "Enter" or " ")
        {
            await EditMilestoneAsync(milestone);
        }
        else if (e.ShiftKey && e.Key is "ArrowLeft" or "ArrowRight")
        {
            var day = _window.Clamp(milestone.Day.AddDays(e.Key == "ArrowLeft" ? -1 : 1));
            await SaveMilestoneAsync(milestone, milestone with { Day = day });
        }
    }

    private async Task AddMilestoneAsync(DateOnly day)
    {
        if (!CanWrite || _project is null)
        {
            return;
        }

        var result = await AskAsync<RoadmapMilestoneDialog>("Add a milestone",
            new DialogParameters<RoadmapMilestoneDialog> { { d => d.InitialDay, day } });
        if (result is not { Canceled: false, Data: RoadmapMilestoneDialog.MilestoneEdit edit })
        {
            return;
        }

        await using var saving = Saving();
        try
        {
            var added = await Api.AddMilestoneAsync(_project.Id, RoadmapId,
                new CreateRoadmapMilestoneRequest { Name = edit.Name, Day = edit.Day, Color = edit.Color });
            PutMilestone(added);
            if (added.Day < _window.First || added.Day > _window.Last)
            {
                Snackbar.Add($"Added. {Dates.Day(added.Day)} is outside this roadmap's range, so its line doesn't show.",
                    Severity.Info);
            }
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add($"Couldn't add the milestone: {e.Message}", Severity.Error);
        }

        StateHasChanged();
    }

    private async Task EditMilestoneAsync(RoadmapMilestoneDto milestone)
    {
        var result = await AskAsync<RoadmapMilestoneDialog>("Edit milestone",
            new DialogParameters<RoadmapMilestoneDialog>
            {
                { d => d.InitialName, milestone.Name },
                { d => d.InitialDay, milestone.Day },
                { d => d.HexColor, milestone.Color },
                { d => d.SaveText, "Save" },
                { d => d.CanDelete, true },
            });
        if (result is not { Canceled: false, Data: RoadmapMilestoneDialog.MilestoneEdit edit })
        {
            return;
        }

        if (ReferenceEquals(edit, RoadmapMilestoneDialog.MilestoneEdit.Deleted))
        {
            await DeleteMilestoneAsync(milestone);
        }
        else
        {
            // Saved with the version the dialog opened on, so someone else's
            // change made meanwhile is a conflict rather than overwritten.
            await SaveMilestoneAsync(milestone, milestone with { Name = edit.Name, Day = edit.Day, Color = edit.Color });
        }
    }

    /// <summary>
    /// Saves a milestone's new name, day or colour. It's redrawn at once, before
    /// the first await; a conflict re-reads the roadmap, and any other failure
    /// puts it back.
    /// </summary>
    private async Task SaveMilestoneAsync(RoadmapMilestoneDto before, RoadmapMilestoneDto after)
    {
        if (before == after || _project is null)
        {
            return;
        }

        await using var saving = Saving();
        PutMilestone(after);
        StateHasChanged();
        try
        {
            PutMilestone(await Api.UpdateMilestoneAsync(_project.Id, RoadmapId, before.Id,
                new UpdateRoadmapMilestoneRequest
                {
                    Name = after.Name,
                    Day = after.Day,
                    Color = after.Color,
                    Version = before.Version,
                }));
        }
        catch (SoloApiException e) when (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            _stale = true;
            Snackbar.Add(e.StatusCode == HttpStatusCode.NotFound
                ? "Someone else deleted that milestone."
                : "Someone else changed that milestone first. Try again.", Severity.Warning);
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            PutMilestone(before);
            Snackbar.Add($"Couldn't save {before.Name}: {e.Message}", Severity.Error);
        }

        StateHasChanged();
    }

    private async Task DeleteMilestoneAsync(RoadmapMilestoneDto milestone)
    {
        if (_project is null)
        {
            return;
        }

        await using var saving = Saving();
        try
        {
            await Api.DeleteMilestoneAsync(_project.Id, RoadmapId, milestone.Id);
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Gone already, which is what was wanted.
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add($"Couldn't delete {milestone.Name}: {e.Message}", Severity.Error);
            return;
        }

        _milestones.RemoveAll(m => m.Id == milestone.Id);
        Snackbar.Add($"Deleted the milestone {milestone.Name}.", Severity.Info);
        StateHasChanged();
    }

    /// <summary>Adds or replaces a milestone, keeping the list in day order.</summary>
    private void PutMilestone(RoadmapMilestoneDto milestone)
    {
        _milestones.RemoveAll(m => m.Id == milestone.Id);
        _milestones.Add(milestone);
        _milestones.Sort((a, b) => a.Day.CompareTo(b.Day));
    }

    // -- Adding and removing ----------------------------------------------------------

    /// <param name="day">The day it's added on.</param>
    /// <param name="beside">An entry on the row it should go on, if it fits there.</param>
    private async Task PickAsync(DateOnly day, Guid? beside = null)
    {
        if (!CanWrite || (!Personal && _project is null))
        {
            return;
        }

        var options = new TaskPickerOptions
        {
            Title = $"Add a task on {Dates.Day(day)}",
            Exclude = _entries.Select(e => e.Task.Id).ToHashSet(),
            AllExcludedText = Personal
                ? "Every task assigned to you is already on your roadmap."
                : "Every task in this project is already on this roadmap.",
        };
        var project = _project?.Id;
        var picked = await WhileEditingAsync(() => project is { } projectId
            ? Picker.PickAsync(projectId, options)
            : Picker.PickAssignedAsync(options));

        if (picked is not null)
        {
            await AddAsync(picked, day, beside);
        }
    }

    /// <summary>
    /// Puts the task on the roadmap: beside <paramref name="beside"/> on its
    /// row when its bar fits there, else on a row of its own at the end. A task
    /// with no dates gets them from the chosen day (see
    /// <see cref="Timeline.ScheduleOnAdd"/>) — on a person's own roadmap, a
    /// week's plan of theirs instead, the task left undated; one that has dates
    /// keeps them — nobody's deadline moves without them seeing it — and the
    /// view goes to where its bar is.
    /// </summary>
    private async Task AddAsync(TaskDto picked, DateOnly day, Guid? beside)
    {
        // Whether it fits is judged on the dates it's about to have.
        var span = picked.DeadlineAt is not null ? Timeline.Span(picked, day)
            : Personal ? new DaySpan(day, RoadmapScheduleDto.OnAdd(day).End)
            : Timeline.ScheduleOnAdd(day, _today);
        var joinId = beside is { } id && FitsBeside(id, span) ? id : (Guid?)null;

        await using var saving = Saving();
        RoadmapEntryDto entry;
        try
        {
            entry = Personal
                ? await Api.AddMineAsync(picked.Id, day, joinId)
                : await Api.AddEntryAsync(_project!.Id, RoadmapId, picked.Id, day, joinId);
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add(e.Message, Severity.Error);
            return;
        }

        _entries.Add(entry);
        await LoadLabelsAsync();

        string? note = null;
        if (Personal)
        {
            note = entry.Schedule is { } plan
                ? $"It has no deadline, so it's planned for {Dates.Range(plan.Start, plan.End)} on your roadmap only."
                : $"It follows the task's dates ({Dates.Range(span.Start, span.End)}).";
        }
        else if (entry.Task.DeadlineAt is null)
        {
            if (await ScheduleOnAddAsync(entry.Task, span) is { } scheduled)
            {
                Replace(entry.Id, scheduled);
                if (span.End != span.Start && scheduled.DeadlineAt == span.End)
                {
                    note = $"{Dates.Day(day)} has passed, so it runs through today.";
                }
            }
        }
        else
        {
            note = $"It keeps its existing dates ({Dates.Range(span.Start, span.End)}).";
        }

        if (beside is not null && joinId is null)
        {
            note = $"{note} It overlaps that row's tasks, so it's on a row of its own.".TrimStart();
        }

        if (note is not null)
        {
            Snackbar.Add($"Added. {note}", Severity.Info);
        }

        StateHasChanged();
        await ScrollToAsync(entry.Id);
    }

    /// <summary>Whether a bar over <paramref name="span"/> fits on the row <paramref name="entryId"/> is on, if it's still on the roadmap.</summary>
    private bool FitsBeside(Guid entryId, DaySpan span)
    {
        var layout = Layout();
        var row = layout.RowOf(entryId);
        return row >= 0 && Timeline.Fits([_window.Place(span)], layout.Rows[row].Select(Place));
    }

    /// <summary>Gives a dateless task its first dates — retrying once over a stale version.</summary>
    private async Task<TaskDto?> ScheduleOnAddAsync(TaskDto task, DaySpan dates)
    {
        try
        {
            return await Api.SetScheduleAsync(task.Id, dates.Start, dates.End, task.Version);
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            try
            {
                var fresh = await Api.TaskAsync(task.Id);
                if (fresh.DeadlineAt is not null)
                {
                    // Someone dated it in the meantime; theirs stands.
                    return fresh;
                }

                return await Api.SetScheduleAsync(fresh.Id, dates.Start, dates.End, fresh.Version);
            }
            catch (Exception retry) when (retry is SoloApiException or HttpRequestException)
            {
                Snackbar.Add($"Added, but its date couldn't be set: {retry.Message}", Severity.Warning);
                return null;
            }
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            Snackbar.Add($"Added, but its date couldn't be set: {e.Message}", Severity.Warning);
            return null;
        }
    }

    /// <summary>
    /// Brings a bar into view both ways: a task added from a gap beside another
    /// bar can land at the end, which on a long roadmap is below the fold.
    /// </summary>
    private async Task ScrollToAsync(Guid entryId)
    {
        var line = Layout().LineOf(entryId);
        if (line < 0 || _timelineHandle is null)
        {
            return;
        }

        var entry = _entries.First(e => e.Id == entryId);
        await ScrollToDayAsync(_window.IndexOf(Timeline.Span(entry).Start) - 2);
        await _timelineHandle.InvokeVoidAsync("revealLine", line);
    }

    /// <summary>
    /// Takes the tasks off the roadmap, in one request unless there are more
    /// than one request takes. They go from the page once the server has them
    /// gone; if a request fails part way, the page re-reads to show what's left.
    /// </summary>
    private async Task RemoveAsync(IReadOnlyList<RoadmapEntryDto> targets)
    {
        if (targets.Count == 0)
        {
            return;
        }

        await using var saving = Saving();
        var ids = targets.Select(t => t.Id).ToHashSet();
        try
        {
            foreach (var chunk in ids.Chunk(RoadmapLimits.MaxEntriesAtOnce))
            {
                await (Personal
                    ? Api.RemoveMineAsync(chunk)
                    : Api.RemoveEntriesAsync(_project!.Id, RoadmapId, chunk));
            }
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            if (targets.Count > RoadmapLimits.MaxEntriesAtOnce)
            {
                _stale = true;
            }

            Snackbar.Add(e.Message, Severity.Error);
            return;
        }

        _entries.RemoveAll(e => ids.Contains(e.Id));
        _selected.ExceptWith(ids);
        var roadmap = Personal ? "your roadmap" : "the roadmap";
        Snackbar.Add(targets.Count == 1
            ? $"Removed {Serial(targets[0])} from {roadmap}."
            : $"Removed {targets.Count} tasks from {roadmap}.", Severity.Info);
    }


    // -- Selection and the menus ---------------------------------------------------------

    private const string AddItem = "add";
    private const string AddMilestoneItem = "add-milestone";
    private const string EditItem = "edit";
    private const string OpenItem = "open";
    private const string BoardItem = "board";
    private const string FollowItem = "follow";
    private const string RemoveItem = "remove";

    /// <remarks>
    /// A Shift-click's run goes the way the grid reads, line by line and left to
    /// right on each, from the bar last clicked to this one.
    /// </remarks>
    private void Select(RoadmapEntryDto entry, bool range)
    {
        var order = Layout().ReadingOrder.Select(e => e.Id).ToList();
        var to = order.IndexOf(entry.Id);
        if (range && _anchor is { } anchor && order.IndexOf(anchor) is var from and >= 0)
        {
            _selected.Clear();
            _selected.UnionWith(order
                .Skip(Math.Min(from, to))
                .Take(Math.Abs(to - from) + 1));
            return;
        }

        if (!_selected.Add(entry.Id))
        {
            _selected.Remove(entry.Id);
        }

        _anchor = entry.Id;
    }

    /// <summary>
    /// The menu for a bar, from a right-click, a long press or its ⋯ button.
    /// On a selected bar it acts on the whole selection; on any other it
    /// selects that bar alone first, so what the menu acts on is always what's
    /// highlighted.
    /// </summary>
    private async Task ShowBarMenuAsync(RoadmapEntryDto entry, double clientX, double clientY)
    {
        if (CanWrite && !_selected.Contains(entry.Id))
        {
            _selected.Clear();
            _selected.Add(entry.Id);
            _anchor = entry.Id;
            StateHasChanged();
        }

        var targets = CanWrite ? _entries.Where(e => _selected.Contains(e.Id)).ToList() : [entry];
        if (targets.Count == 0)
        {
            return;
        }

        var items = new List<ContextMenuItem>();
        if (targets.Count == 1)
        {
            items.Add(new ContextMenuItem(OpenItem, "Open task") { Icon = Icons.Material.Filled.OpenInNew });
        }

        if (Personal)
        {
            if (targets.Count == 1)
            {
                items.Add(new ContextMenuItem(BoardItem, $"Go to {targets[0].BoardName}")
                {
                    Icon = Icons.Material.Filled.ViewKanban,
                });
            }

            var planned = targets.Count(t => t.Schedule is not null);
            if (planned > 0)
            {
                items.Add(new ContextMenuItem(FollowItem, planned == 1 && targets.Count == 1
                    ? "Use the task's dates"
                    : $"Use the tasks' dates ({planned})")
                {
                    Icon = Icons.Material.Filled.Restore,
                    SeparatorBefore = true,
                });
            }
        }

        if (CanWrite)
        {
            var roadmap = Personal ? "your roadmap" : "roadmap";
            items.Add(new ContextMenuItem(RemoveItem, targets.Count == 1
                ? $"Remove from {roadmap}"
                : $"Remove {targets.Count} tasks from {roadmap}")
            {
                Icon = Icons.Material.Filled.RemoveCircleOutline,
                Danger = true,
                // Below the plan reset when there is one, which already starts a group.
                SeparatorBefore = !items.Any(i => i.Id == FollowItem),
            });
        }

        switch (await Menu.ShowAsync(clientX, clientY, items))
        {
            case OpenItem:
                await OpenTaskAsync(targets[0]);
                break;
            case BoardItem:
                Navigation.NavigateTo(BoardHref(targets[0]));
                break;
            case FollowItem:
                await FollowTaskDatesAsync(targets);
                break;
            case RemoveItem:
                await RemoveAsync(targets);
                StateHasChanged();
                break;
        }
    }

}
