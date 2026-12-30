using System.Globalization;
using Solo.Roadmap.Contracts;
using Solo.Shared;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;
using Solo.Shared.Hubs;

namespace Solo.Roadmap.Client;

public static class RoadmapTimelineView
{
    public sealed record MonthSegment(int First, int Length, bool StartsMonth, string Label);

    public static string DescribePresence(ProjectMemberDto member, PresenceMode mode)
    {
        var name = member.DisplayName ?? (member.Email is { Length: > 0 } email ? email : "Someone");
        return $"{name} is {(mode == PresenceMode.Editing ? "editing" : "viewing")} this roadmap";
    }

    public static IEnumerable<string> RowIds(IEnumerable<RoadmapEntryDto> entries) =>
        entries.GroupBy(e => e.Rank)
            .OrderBy(r => r.Key)
            .Select(r => string.Join(',', r.Select(e => e.Id).Order()));

    public static string Serial(RoadmapEntryDto entry, string fallbackProjectAlias) =>
        Aliases.Serial(
            entry.ProjectAlias is { Length: > 0 } alias ? alias : fallbackProjectAlias,
            entry.BoardAlias,
            entry.Task.Number);

    public static string BoardHref(RoadmapEntryDto entry, string fallbackProjectAlias) =>
        $"projects/{(entry.ProjectAlias is { Length: > 0 } alias ? alias : fallbackProjectAlias)}/boards/{entry.BoardAlias}";

    public static string Where(RoadmapEntryDto entry) => $"{entry.ProjectName} · {entry.BoardName}";

    public static List<RoadmapEntryDto> Missed(IEnumerable<RoadmapEntryDto> entries, DateOnly today) => entries
        .Where(e => Timeline.IsMissed(e.Task, today))
        .OrderByDescending(e => Timeline.DaysOverdue(e.Task, today))
        .ToList();

    public static string BodyStyle(
        TimelineLayout layout,
        TimelineWindow window,
        RoadmapSettingsDto settings,
        int dayWidth,
        int rowHeight)
    {
        var sprintDays = settings.SprintLengthWeeks * 7;
        var period = 2 * sprintDays * dayWidth;
        var offset = window.StripeOffset(RoadmapSprints.Anchor(settings.SprintStartDay), sprintDays, dayWidth);
        return FormattableString.Invariant(
            $"height:{Timeline.Rows(layout.Lines.Count) * rowHeight}px;--roadmap-stripe-period:{period}px;--roadmap-stripe-offset:{offset}px");
    }

    public static string BarClass(RoadmapEntryDto entry, bool selected, DateOnly today) =>
        "roadmap-bar" +
        (selected ? " roadmap-bar--selected" : "") +
        (Timeline.IsPill(entry) ? " roadmap-bar--pill" : "") +
        (entry.Task.Status == TaskState.Finished ? " roadmap-bar--finished" : "") +
        (Timeline.IsMissed(entry.Task, today) ? " roadmap-bar--missed" : "") +
        (Timeline.DaysPastDeadline(entry) > 0 ? " roadmap-bar--overrun" : "");

    public static string BarStyle(
        RoadmapEntryDto entry,
        BarPlacement place,
        TimelineWindow window,
        IReadOnlyDictionary<Guid, LabelDto> labels,
        int dayWidth)
    {
        var style = $"--bar-left:{place.StartIndex * dayWidth}px;--bar-width:{place.Length * dayWidth}px";
        if (entry.Task.LabelId is { } labelId && labels.TryGetValue(labelId, out var label))
        {
            style += $";--bar-label:{label.Color}";
        }

        if (Timeline.DaysPastDeadline(entry) > 0)
        {
            var from = Math.Clamp(window.IndexOf(entry.Task.DeadlineAt!.Value) + 1, place.StartIndex, place.EndIndex + 1);
            style += $";--bar-overrun:{(from - place.StartIndex) * dayWidth}px";
        }

        return style;
    }

    public static string BarTitle(
        RoadmapEntryDto entry,
        DaySpan span,
        string fallbackProjectAlias,
        bool personal)
    {
        var when = Timeline.IsPill(entry)
            ? $"no deadline yet, added {Dates.Day(span.Start)}"
            : Dates.Range(span.Start, span.End);
        var title = $"{Serial(entry, fallbackProjectAlias)} {entry.Task.Name} ({when})";
        if (personal)
        {
            title += $" · {Where(entry)}";
        }

        if (Overrun(entry) is { } overrun)
        {
            title += $" — {overrun}";
        }

        return title;
    }

    public static string? Overrun(RoadmapEntryDto entry) => Timeline.DaysPastDeadline(entry) switch
    {
        0 => null,
        1 => $"planned a day past its deadline, {Dates.Day(entry.Task.DeadlineAt!.Value)}",
        var days => $"planned {days} days past its deadline, {Dates.Day(entry.Task.DeadlineAt!.Value)}",
    };

    public static string MilestoneClass(
        RoadmapMilestoneDto milestone,
        string element,
        bool canWrite,
        DateOnly today,
        RoadmapSettingsDto settings) =>
        element +
        (canWrite ? " roadmap-milestone--movable" : "") +
        (Timeline.IsMilestoneDue(milestone.Day, today, settings) ? " roadmap-milestone--due" : "");

    public static string MilestoneStyle(RoadmapMilestoneDto milestone, TimelineWindow window, int dayWidth) =>
        FormattableString.Invariant(
            $"--milestone-x:{(window.IndexOf(milestone.Day) + 1) * dayWidth}px;--milestone:{milestone.Color};--milestone-ink:{MilestoneColors.Ink(milestone.Color)}");

    public static string MilestoneTitle(RoadmapMilestoneDto milestone) =>
        $"{milestone.Name} (milestone, due {Dates.Day(milestone.Day)})";

    public static string DayClass(DateOnly day, DateOnly today) =>
        "roadmap-day" +
        (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? " roadmap-day--weekend" : "") +
        (day == today ? " roadmap-day--today" : "");

    public static string Weekday(DateOnly day) =>
        CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day.DayOfWeek)[..1];

    public static IEnumerable<MonthSegment> Months(TimelineWindow window, (int First, int Last) rendered)
    {
        var index = rendered.First;
        while (index <= rendered.Last)
        {
            var day = window.DayAt(index);
            var monthEnd = window.IndexOf(new DateOnly(day.Year, day.Month, 1).AddMonths(1)) - 1;
            var last = Math.Min(monthEnd, rendered.Last);
            yield return new MonthSegment(
                index,
                last - index + 1,
                day.Day == 1,
                day.ToString("MMM yyyy", CultureInfo.CurrentCulture));
            index = last + 1;
        }
    }
}
