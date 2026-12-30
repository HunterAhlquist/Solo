using Solo.Roadmap.Client;
using Solo.Roadmap.Contracts;
using Solo.Shared;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;
using Solo.Shared.Hubs;

namespace Solo.Roadmap.Tests;

public sealed class RoadmapTimelineViewTests
{
    private static readonly RoadmapSettingsDto DefaultSettings = new(30, 90, DayOfWeek.Monday, 2, 0);

    private static RoadmapEntryDto MakeEntry(
        Guid? id = null,
        decimal rank = 100,
        DateOnly? start = null,
        DateOnly? deadline = null,
        TaskState status = TaskState.InProgress,
        RoadmapScheduleDto? schedule = null,
        string projectAlias = "GAME",
        string boardAlias = "CORE",
        int number = 42,
        string name = "Build renderer")
    {
        var task = new TaskDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            null,
            number,
            name,
            null,
            null,
            status,
            new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            deadline,
            rank,
            1,
            [],
            [],
            start);
        return new RoadmapEntryDto(
            id ?? Guid.NewGuid(),
            rank,
            start ?? new DateOnly(2026, 5, 1),
            boardAlias,
            "Core",
            task,
            ProjectAlias: projectAlias,
            ProjectName: "Game",
            Schedule: schedule);
    }

    [Fact]
    public void DescribePresence_falls_back_from_display_name_to_email_to_someone()
    {
        var named = new ProjectMemberDto(Guid.NewGuid(), Guid.NewGuid(), "a@example.com", "Alex", null, ProjectRole.ReadWrite, false, false);
        var emailed = new ProjectMemberDto(Guid.NewGuid(), Guid.NewGuid(), "b@example.com", null, null, ProjectRole.Read, false, false);
        var bare = new ProjectMemberDto(Guid.NewGuid(), Guid.NewGuid(), "", null, null, ProjectRole.Read, false, false);

        Assert.Equal("Alex is editing this roadmap", RoadmapTimelineView.DescribePresence(named, PresenceMode.Editing));
        Assert.Equal("b@example.com is viewing this roadmap", RoadmapTimelineView.DescribePresence(emailed, PresenceMode.Viewing));
        Assert.Equal("Someone is viewing this roadmap", RoadmapTimelineView.DescribePresence(bare, PresenceMode.Viewing));
    }

    [Fact]
    public void Overrun_and_BarTitle_report_planned_days_past_deadline()
    {
        var deadline = new DateOnly(2026, 5, 10);
        var oneDay = MakeEntry(
            start: new DateOnly(2026, 5, 1),
            deadline: deadline,
            schedule: new RoadmapScheduleDto(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 11)));
        var threeDays = MakeEntry(
            start: new DateOnly(2026, 5, 1),
            deadline: deadline,
            schedule: new RoadmapScheduleDto(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 13)));
        var onTime = MakeEntry(start: new DateOnly(2026, 5, 1), deadline: deadline);

        Assert.Null(RoadmapTimelineView.Overrun(onTime));
        Assert.Contains("a day past its deadline", RoadmapTimelineView.Overrun(oneDay));
        Assert.Contains("3 days past its deadline", RoadmapTimelineView.Overrun(threeDays));

        var title = RoadmapTimelineView.BarTitle(oneDay, Timeline.Span(oneDay), "FALLBACK", personal: true);
        Assert.Contains("GAME-CORE-42", title);
        Assert.Contains("Game · Core", title);
        Assert.Contains("a day past its deadline", title);
    }

    [Fact]
    public void BarClass_reflects_selection_status_missed_and_overrun()
    {
        var today = new DateOnly(2026, 5, 15);
        var entry = MakeEntry(
            start: new DateOnly(2026, 5, 1),
            deadline: new DateOnly(2026, 5, 10),
            schedule: new RoadmapScheduleDto(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 12)));

        var classes = RoadmapTimelineView.BarClass(entry, selected: true, today);
        Assert.Contains("roadmap-bar--selected", classes);
        Assert.Contains("roadmap-bar--missed", classes);
        Assert.Contains("roadmap-bar--overrun", classes);
        Assert.DoesNotContain("roadmap-bar--finished", classes);
    }

    [Fact]
    public void RowIds_groups_shared_ranks_in_sorted_order()
    {
        var a = MakeEntry(id: Guid.Parse("00000000-0000-0000-0000-000000000002"), rank: 10);
        var b = MakeEntry(id: Guid.Parse("00000000-0000-0000-0000-000000000001"), rank: 10);
        var c = MakeEntry(id: Guid.Parse("00000000-0000-0000-0000-000000000003"), rank: 20);

        var rows = RoadmapTimelineView.RowIds([c, a, b]).ToList();
        Assert.Equal(
            [$"{b.Id},{a.Id}", $"{c.Id}"],
            rows);
    }

    [Fact]
    public void Missed_orders_most_overdue_first()
    {
        var today = new DateOnly(2026, 5, 20);
        var older = MakeEntry(deadline: new DateOnly(2026, 5, 10), name: "Older");
        var newer = MakeEntry(deadline: new DateOnly(2026, 5, 18), name: "Newer");
        var done = MakeEntry(deadline: new DateOnly(2026, 5, 1), status: TaskState.Finished, name: "Done");

        var missed = RoadmapTimelineView.Missed([newer, done, older], today);
        Assert.Equal(["Older", "Newer"], missed.Select(m => m.Task.Name));
    }

    [Fact]
    public void MilestoneClass_and_DayClass_apply_expected_modifiers()
    {
        var today = new DateOnly(2026, 5, 16); // Saturday
        var dueMilestone = new RoadmapMilestoneDto(Guid.NewGuid(), "Alpha", new DateOnly(2026, 5, 17), "#ff0000", 1);

        var milestoneClass = RoadmapTimelineView.MilestoneClass(dueMilestone, "roadmap-milestone", canWrite: true, today, DefaultSettings);
        Assert.Contains("roadmap-milestone--movable", milestoneClass);
        Assert.Contains("roadmap-milestone--due", milestoneClass);

        var dayClass = RoadmapTimelineView.DayClass(today, today);
        Assert.Contains("roadmap-day--weekend", dayClass);
        Assert.Contains("roadmap-day--today", dayClass);
    }

    [Fact]
    public void Months_splits_rendered_range_at_month_boundaries()
    {
        var window = new TimelineWindow(new DateOnly(2026, 4, 28), new DateOnly(2026, 5, 5));
        var segments = RoadmapTimelineView.Months(window, (0, window.Days - 1)).ToList();

        Assert.Equal(2, segments.Count);
        Assert.Equal(3, segments[0].Length);
        Assert.False(segments[0].StartsMonth);
        Assert.Equal(5, segments[1].Length);
        Assert.True(segments[1].StartsMonth);
    }
}
