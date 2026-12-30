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
    // -- Everyone else on the roadmap ---------------------------------------------------

    /// <remarks>
    /// A person's own roadmap listens on two user topics: this package's, for
    /// rows moved from another of their tabs, and core's, for any change to a
    /// task assigned to them — including being assigned one, or handing one
    /// on. Nobody else can be on it, so there's no presence to report.
    /// </remarks>
    private async Task StartLiveAsync()
    {
        if (Personal)
        {
            _live = await Live.SubscribeUserAsync(RoadmapTopics.Personal, OnLiveAsync);
            _liveAssigned = await Live.SubscribeUserAsync(BoardHubConstants.AssignedTasksTopic, OnLiveAsync);
            return;
        }

        _live = await Live.SubscribeAsync(_project!.Id, RoadmapTopics.Roadmap(RoadmapId), OnLiveAsync, OnPresenceAsync);
        await ReportPresenceAsync();
    }

    /// <remarks>Leaving the topic takes this person's avatar off everyone else's page with it.</remarks>
    private async Task StopLiveAsync()
    {
        var live = _live;
        var assigned = _liveAssigned;
        _live = null;
        _liveAssigned = null;
        _present = [];
        _reported = PresenceMode.None;
        if (live is not null)
        {
            await live.DisposeAsync();
        }

        if (assigned is not null)
        {
            await assigned.DisposeAsync();
        }
    }

    /// <summary>Tells the others here whether this person is looking, or in the middle of changing something.</summary>
    private async Task ReportPresenceAsync()
    {
        if (_live is null || _project is null)
        {
            return;
        }

        var mode = _gesturing || _inDialog ? PresenceMode.Editing : PresenceMode.Viewing;
        if (mode != _reported)
        {
            _reported = mode;
            await Live.SetPresenceAsync(_project.Id, RoadmapTopics.Roadmap(RoadmapId), mode);
        }
    }

    private Task OnPresenceAsync(IReadOnlyList<TopicPresenceEntry> present) => InvokeAsync(() =>
    {
        _present = present
            .OrderByDescending(p => p.Mode)
            .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        StateHasChanged();
    });

    /// <summary>Someone else changed the roadmap, or a task on it.</summary>
    private Task OnLiveAsync(TopicMessage message) => InvokeAsync(async () =>
    {
        if (!Personal && message.Kind == RoadmapTopics.Deleted)
        {
            await GoneAsync();
            return;
        }

        _stale = true;
        await CatchUpAsync();
    });

    /// <summary>
    /// Takes the server's copy once nothing of this person's is in flight.
    /// Mid-gesture the rows are the browser's to move; with a save on its way the
    /// server's copy doesn't have it yet, and would snap the row back until it
    /// lands. Whatever's heard meanwhile folds into one read once both settle.
    /// </summary>
    private async Task CatchUpAsync()
    {
        if (!_stale || _catchingUp || _gesturing || _saving > 0 || !Loaded || _error is not null)
        {
            return;
        }

        _stale = false;
        _catchingUp = true;
        var edits = _edits;
        try
        {
            var timeline = await ReadTimelineAsync();
            if (edits != _edits || _gesturing || _saving > 0)
            {
                // This person changed something while the read was on its way.
                _stale = true;
            }
            else
            {
                Apply(timeline);
                StateHasChanged();
                if (await LoadLabelsAsync())
                {
                    StateHasChanged();
                }
            }
        }
        catch (SoloApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            await GoneAsync();
            return;
        }
        catch (Exception e) when (e is SoloApiException or HttpRequestException)
        {
            // Behind until the next change or a reload: a warning for every missed
            // nudge would be noise about something the page can't fix.
        }
        finally
        {
            _catchingUp = false;
        }

        await CatchUpAsync();
    }

    /// <summary>Deleted by someone else while it was open.</summary>
    private async Task GoneAsync()
    {
        await StopLiveAsync();
        await DetachTimelineAsync();
        _selected.Clear();
        _error = "Someone deleted this roadmap while you had it open. Its tasks are still on their boards.";
        StateHasChanged();
    }

    /// <summary>
    /// Marks one of this person's saves as in flight, so a live change waits for
    /// it (see <see cref="CatchUpAsync"/>). Taken before the first await, so no
    /// read can start between the redraw and the save.
    /// </summary>
    private SaveInFlight Saving()
    {
        _saving++;
        _edits++;
        return new SaveInFlight(this);
    }

    private sealed class SaveInFlight(RoadmapPage page) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            page._saving--;
            await page.CatchUpAsync();
        }
    }

    private ProjectMemberDto PresentMember(TopicPresenceEntry person) =>
        _members.GetValueOrDefault(person.UserId)
        ?? new ProjectMemberDto(person.UserId, person.UserId, "", person.DisplayName, null, ProjectRole.Read, false, false);

    private string DescribePresence(TopicPresenceEntry person)
    {
        var member = PresentMember(person);
        var name = member.DisplayName ?? (member.Email is { Length: > 0 } email ? email : "Someone");
        return $"{name} is {(person.Mode == PresenceMode.Editing ? "editing" : "viewing")} this roadmap";
    }


    public async ValueTask DisposeAsync()
    {
        Drawer.Changed -= OnDrawerChanged;
        await StopLiveAsync();
        await DetachTimelineAsync();
        _self?.Dispose();
    }
}
