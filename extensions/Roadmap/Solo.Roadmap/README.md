# Solo.Roadmap

Roadmaps, packaged as a Solo extension. A roadmap is a named timeline inside a
project that gathers tasks from any of its boards into rows, drawn as bars from
start date to deadline over a day grid. A row holds as many tasks as fit on it
without overlapping. People rearrange the rows without touching board order,
drag a bar's edges to reschedule the task, and see
missed deadlines flash red and listed under the grid. Everyone with the roadmap
open sees each other's changes as they happen, and who else is there.

Everything the feature needs is in this project and its client half
([Solo.Roadmap.Client](../Solo.Roadmap.Client)): the schema and migrations, the
endpoints, the sidebar section, the project home and project card sections, the
timeline page, the task-view chips and the Admin settings panel. Nothing about
roadmaps exists in `Solo.Api`, `Solo.Data` or `Solo.Client`. Delete the package
and the instance loses roadmaps and nothing else:
- the sidebar keeps its Boards section;
- project homes go back to a plain Boards tab, and project cards to their boards;
- task drawers lose their Roadmaps chips;
- Admin settings lists the extension as *data present, package missing* until
  someone purges `ext_roadmap`.

## What it adds

- **A Roadmaps section in each project's sidebar**, under its own header,
  listing the project's roadmaps with **Add roadmap** for project owners
  and super admins.
- **A Roadmaps section on each project's home**, under the boards in the
  "Boards & Roadmaps" tab. Each roadmap is a card that opens it; writers get
  **Rename** on each card, and project owners and super admins a tile to
  start a new one.
- **A Roadmaps surface on each project's card on All projects**, below its
  boards, with a link per roadmap.
- **The timeline page** at `projects/{alias}/roadmaps/{id}`:
  - The day grid is virtualized and bounded, with sprint stripes and today's
    column highlighted. It always shows at least nine rows, and two empty ones
    below the last task.
  - It opens scrolled to the oldest start among the tasks running through today.
  - Writers add a task by right-clicking any day no bar covers (or pressing
    and holding one on a touchscreen) and choosing **Add a task on …**, or with
    **Add task** in the header, which adds it on today. Either way they pick it
    in the host's task picker, which searches by name, serial or
    epic and groups by board and then epic. Tasks already on the roadmap aren't
    offered. Finished tasks and tasks on closed boards are hidden until
    switched on. Added from a row, the task goes on that row if its bar fits
    there; otherwise, and from **Add task**, it gets a row of its own at the
    end. The view scrolls to it.
  - Dragging a bar up or down changes its row; dragging it sideways moves its
    start and deadline together. The way the pointer first goes decides which,
    so a move between rows never shifts dates by accident.
  - Over the middle of a row the bar fits on, beside the bars already there,
    the row lights up and the bar joins it on drop. Anywhere else, a line
    between rows shows where it'll land on a row of its own. That includes the
    edges of its own row, which takes it off a row it shared.
  - A row's bars share a line as long as they don't overlap. When dates change
    so that two do, by a bar dragged or stretched into its neighbour or by an
    edit on the board, the row takes a second line, directly below, for the
    later one. The bars go back to one line once they no longer overlap. A new
    row can't be dropped between a row's own lines.
  - Dragging either edge of a bar (or Shift/Alt+Shift + arrows) moves its start
    or deadline.
  - Hovering a bar whose label is cut off scrolls the label past like a ticker,
    except under reduced motion.
  - A line with bars scrolled out of view shows a hint pinned to that edge,
    naming the nearest one, as long as the bars still in view leave room for
    it; it's cut short to fit beside them. Finished tasks whose last day was
    before today don't get one.
  - Clicking a bar opens the same task drawer the board uses.
  - Writers select several bars at once: drag a box around them from an empty
    part of the grid, Cmd-click (Ctrl-click off a Mac) to add or drop one, or
    Shift-click to select every bar from the last one clicked, line by line and
    left to right. Holding Cmd,
    Ctrl or Shift while dragging a box adds to the selection instead of
    replacing it. Clicking the grid or a bar, or pressing Escape, clears it.
  - Dragging a selected bar takes the rest of the selection with it. Sideways,
    every bar moves by the same number of days, and they all stop when the
    first one reaches the edge of the window. Up or down, they all join the row
    they're dropped on, if every one fits there, or land together on rows of
    their own in the order they had, bars that shared a row still sharing one.
    Either way it's one request. Dragging a bar that isn't selected moves that
    bar alone.
  - **Delete** (**Cmd-Delete** on a Mac) takes the selection off the roadmap,
    as the menu's Remove does. Like Escape, it applies only while focus is on
    the grid and nothing is open over the page.
  - Right-clicking a bar (or a long press, or its **⋯** button) opens its menu:
    **Open task**, and for writers **Remove from roadmap**. On a selected bar
    the menu acts on the whole selection, as **Remove N tasks from roadmap**,
    in one request. On any other bar it selects that bar alone first. Removing
    takes tasks off this roadmap only; the tasks themselves stay on their
    boards.
  - The menus are the host's (`ISoloContextMenu`), so the desktop app shows
    native ones.
  - **Milestones** are named deadlines on the roadmap itself, independent of
    any task. Writers add one with **Add milestone** in the header (on today),
    or by right-clicking a day and choosing **Add a milestone on …**, and give
    it a name, a day and a colour (red unless they pick another). Each shows
    as a 4px dotted line at the end of its day, the height of the grid, with a
    flag carrying its name in the month band.
    - Clicking the flag (or the line, or Enter on the focused flag) opens its
      dialog to rename, recolour, re-date or delete it. Right-clicking it, or a
      long press, offers **Edit milestone** and **Delete milestone**.
    - Dragging the flag or the line moves it a day at a time; Shift+←/→ on the
      focused flag does the same.
    - A milestone flashes like a missed bar while it's due: from the start of
      the sprint its day falls in, through the day itself. A day in the first
      three days of a sprint counts as due from the sprint before, so it
      doesn't arrive without warning.
    - Scrolled out of view, a milestone shows as a chip pinned to that side of
      the month band. Clicking the chip brings its line to the middle of the view.
  - Changes anyone else makes to the roadmap or its tasks redraw it in place,
    without moving the view.
  - Whoever else has the roadmap open shows in the header. An outlined,
    pulsing avatar means they're dragging a bar or have a roadmap dialog open.
- **Your Roadmap, on the dashboard**: a section above the Your Tasks board,
  collapsible, drawn by core from the `[DashboardSection]` seam. It's the
  timeline page in its personal mode, holding the tasks the signed-in person
  chose to put on it, from any project they're in, on rows of their own.
  - Nothing is added for them. **Add task** above the grid, or right-clicking
    a day, opens the host picker over their own assigned tasks from every
    project (contract 1.14), and the bar menu removes one. Only a task assigned
    to them can go on, and one handed on or deleted leaves on its own. There is
    no header and no milestones, which belong to a project.
  - A task with no deadline would be a one-day pill too narrow to name it, so
    it goes on with a week's plan from the day it was added on. The task itself
    stays undated.
  - Bars carry their full serial (`PROJ-BOARD-n`), and their tooltip and the
    missed-deadlines table name the project and board. The bar menu has **Go
    to *board***.
  - Rows move as on any roadmap, but a bar dragged or resized here is the
    person's **plan** for the task: the days are kept in this package, per
    person, and the task's own start and deadline are never written. Everyone
    else's view of the task is unchanged.
  - A bar planned to end after its task's deadline is hatched from the
    deadline on, with a warning icon at that point whose tooltip says by how
    many days. Both are positioned inside the bar rather than laid out in it,
    so the label, avatars and menu button don't move when the warning comes or
    goes. **Use the task's dates** in the bar menu puts a planned bar back on
    the task's own dates, and keeps it following them.
  - The sprint stripes are the instance's, as on every roadmap.
  - Changes to any of their tasks, made anywhere, redraw it; a task reassigned
    in the drawer leaves it at once.
- **A Roadmaps line in every task drawer** with a chip per roadmap the task is
  on. It shows nothing when the task is on none.
- **Timeline settings in Admin settings**:

| Setting | Default | Allowed |
|---|---|---|
| Days before today | 365 | 1–3650 |
| Days after today | 730 | 1–3650 |
| Sprints start on | Monday | any day of the week |
| Sprint length (weeks) | 2 | 1–52 |

The last two are **Sprint Indication**: the grid's stripes alternate one sprint
light, one dark. Where they fall is worked out from the two settings alone,
counted from a fixed reference (the first chosen weekday of year 1), so the
pattern is the same on every instance and runs unchanged back into the past.
For sprints longer than a week, that rule decides which weeks start one; it
doesn't follow when the settings were saved. Changes apply the next time a
roadmap page loads.

## Layout

```
extension.json      manifest: id "roadmap", schema "ext_roadmap", both
                    assemblies, no nav entries (the sidebar section is the
                    entry point)
Contracts/          DTOs, limits and the rank arithmetic, linked into the
                    client project too
Controllers/        roadmaps and entries, the person's own roadmap, a task's
                    roadmaps, the settings
Data/               RoadmapDbContext, the settings row, and the handler that
                    drops a deleted task's entries and tells open roadmaps
                    when one of their tasks changes
Migrations/         in schema ext_roadmap
content/            roadmap.js (scroll, drag, resize, select) and roadmap.css, served
                    at /api/extensions/roadmap/content/
```

## Endpoints

All under `/api/ext/roadmap`. Every route that names a project goes through
core's project policies. A roadmap id is honoured only under its own project's
route; any other project answers 404. Creating or deleting a roadmap is reserved
for the project's owners and super admins, as a board's lifecycle is;
everything on a roadmap stays with the project's writers.

| Method | Route | Access | |
|---|---|---|---|
| GET | `projects/{projectId}/roadmaps` | read | The project's roadmaps. |
| POST | `projects/{projectId}/roadmaps` | owner | `{ title }`. |
| PUT | `projects/{projectId}/roadmaps/{id}` | write | Rename: `{ title, version }`. 409 on a stale version. |
| DELETE | `projects/{projectId}/roadmaps/{id}` | owner | The roadmap and its entries; the tasks are untouched. |
| GET | `projects/{projectId}/roadmaps/{id}` | read | The timeline: entries in roadmap order, each with its `TaskDto` and board, its milestones by day, plus the settings. Entries with the same `rank` share a row. |
| POST | `projects/{projectId}/roadmaps/{id}/entries` | write | `{ taskId, anchorDay, joinId? }`. On `joinId`'s row, or a row of its own at the end when that's absent or no longer on the roadmap. 400 for a task outside the project, 409 if it's already on. |
| PUT | `projects/{projectId}/roadmaps/{id}/entries/{entryId}/rank` | write | `{ precedingId, followingId }`, each naming a row by any entry on it, for a row of its own between them; or `{ joinId }` for that entry's row. 400 for both at once. Roadmap order only. |
| PUT | `projects/{projectId}/roadmaps/{id}/entries/{entryId}/anchor` | write | `{ anchorDay }`: moves a no-deadline pill. A task with dates moves through core's schedule endpoint instead. |
| DELETE | `projects/{projectId}/roadmaps/{id}/entries/{entryId}` | write | Takes the task off this roadmap; the task is untouched. |
| PUT | `projects/{projectId}/roadmaps/{id}/entries/rank` | write | `{ entryIds, precedingId, followingId }`, 1 to 500: moves them together between the neighbors, keeping their order and which of them shared a row. Or `{ entryIds, joinId }`, onto that entry's row. Ids not on this roadmap are skipped; 400 if a neighbor or `joinId` is one of the entries moving, or for both at once. |
| POST | `projects/{projectId}/roadmaps/{id}/entries/remove` | write | `{ entryIds }`, 1 to 500: takes them all off in one change. Ids not on this roadmap are skipped. |
| POST | `projects/{projectId}/roadmaps/{id}/milestones` | write | `{ name, day, color? }`. The colour is `#rrggbb` and defaults to `#e53935`. 400 without a name or day. |
| PUT | `projects/{projectId}/roadmaps/{id}/milestones/{milestoneId}` | write | `{ name, day, color, version }`. 409 on a stale version. |
| DELETE | `projects/{projectId}/roadmaps/{id}/milestones/{milestoneId}` | write | Deletes the milestone. |
| GET | `me` | signed in | The caller's own roadmap: the tasks they added, each with its row and, when they've planned it, its `schedule`. A row whose task is no longer theirs, or gone, is dropped. Title "Your Roadmap", no milestones. |
| POST | `me/entries` | signed in | `{ taskId, anchorDay, joinId? }`: puts one of the caller's assigned tasks on, beside `joinId` or on a row of its own at the end. A task with no deadline gets a seven-day `schedule` from `anchorDay`. 400 for a task not assigned to them or on a closed board, 409 if it's already on. |
| POST | `me/entries/remove` | signed in | `{ entryIds }`: takes rows off. Only the caller's own rows go; the tasks are untouched. |
| PUT | `me/entries/{entryId}/rank` | signed in | As the roadmap's, on the caller's own rows. 404 for anyone else's. |
| PUT | `me/entries/rank` | signed in | As the roadmap's, on the caller's own rows. |
| PUT | `me/entries/{entryId}/anchor` | signed in | `{ anchorDay }`: moves a no-deadline pill. |
| PUT | `me/entries/{entryId}/schedule` | signed in | `{ start, end }`: the caller's plan for the task, drawn instead of its dates. The task is untouched. 400 with the end before the start. |
| DELETE | `me/entries/{entryId}/schedule` | signed in | Back on the task's dates. |
| GET | `tasks/{taskId}/roadmaps` | read | The roadmaps a task is on. |
| GET | `settings` | signed in | The bounds, the sprint start day and the sprint length. |
| PUT | `settings` | super admin | `{ pastDays, futureDays, sprintStartDay, sprintLengthWeeks, version }`, the day as a name (`"Monday"`). 400 out of range, 409 stale. |

## Decisions worth knowing before changing anything

**A task's dates live on the task, not on the roadmap.** An entry stores only
which roadmap, which task, its rank and an `anchorDay`. The anchor is where a
task with no deadline is drawn: a one-day pill on the day it was added. Bars
read `StartAt` and `DeadlineAt` from core. Resizing saves through core's
`PUT api/tasks/{id}/schedule` from the client, as the person dragging.

This keeps a roadmap and the board from ever disagreeing about a date. It also
means a reschedule gets core's concurrency check, the `task.setSchedule` hook,
the audit trail and the live broadcast to board cards, all without this package
re-implementing any of it. The server half reads core through `ISoloQuery` and
never writes to it.

**Adding a task never moves someone's deadline behind their back.**
- A task with no deadline is scheduled for the day it was added on, and becomes
  a one-day bar. Added on a day already past, it runs from that day through
  today instead, so it doesn't arrive already missed.
- A task that already has dates keeps them, and the page says so.

**A row is the entries sharing a rank.** There is no row table. Moving a bar
onto a row gives it that row's rank, and ranking between rows gives each moved
row a fresh rank, so two rows never share one by accident. `RoadmapRanking` is
in `Contracts/` because the page runs it too: its own changes aren't echoed
back to it, so it applies each move exactly as the server will and keeps the
same ranks without reading them back.

Whether bars overlap is the page's call, not the server's. Dates live on the
tasks and change under a row from anywhere in Solo, so the server couldn't keep
a row clear of overlaps even if it checked. Instead the page judges a drop
against the bars as drawn, and draws a row whose bars overlap on as many lines
as it needs (`Timeline.Layout`). Each row is packed left to right, so every page
draws the same row the same way.

**An entry outlives a board move but not a deletion.** Moving a task between
boards raises a delete event on the board it left. So the delete handler drops
entries only once `ISoloQuery` can no longer find the task. Event delivery is
best-effort, so the timeline read also prunes any entry whose task has gone.

**Live changes are nudges, and wait for the person editing.** Every write
publishes on the roadmap's topic (`roadmap:{id}`) or the project's list topic
(`roadmap:list`). Task edits made anywhere in Solo reach open roadmaps through
the task event handler. A page that hears one refetches the timeline. While
that person is mid-drag, or has a save of their own on its way, the refetch
waits, because the server's copy doesn't have their change yet and would snap
the bar back. Messages heard meanwhile fold into one read once both settle.
`RoadmapTopics` in `Contracts/` lists the topics and kinds.

**The stylesheet is added by the extension's own module**, as a `<link>`
appended when the page first loads it. `HeadContent` shows one owner's markup at
a time, and a second use would push out the theme's stylesheet.

**Selection lives in .NET, and a box in progress lives in the browser.** The
page holds which entries are selected and draws them, so a bar scrolled out of
view and redrawn comes back still selected. While a box is being dragged,
`roadmap.js` marks the rows it touches itself, working from each row's columns
rather than its bar, so bars outside the drawn range are caught too. It hands
the result to .NET when the box is let go. The page marks selected rows
(`data-selected`) so a drag can preview the whole group. On the drop, .NET
decides again from its own copy which rows go along.

**A milestone belongs to the roadmap, not to a task.** It's a row of this
package's own (`Milestones`, cascading with its roadmap), so moving one never
touches a task's dates, and the same date on two roadmaps is two milestones.
When it's due is worked out in the browser from the sprint settings
(`RoadmapSprints.MilestoneDueFrom`), not stored.

**A person's roadmap stores where, never what.** `PersonalEntries` holds one
row per person and task — rank, anchor day and, once they've dragged or
resized the bar, their own start and end. A row exists because they added
it, and only for a task core's `ISoloQuery.AssignedTasksAsync` (contract 1.13)
says is theirs. Every read asks again and drops the rows whose task is no
longer theirs, so the roadmap can't outlive an assignment. 1.9 added a row for
every assigned task on each read instead; people found a page of unreadable
one-day pills they hadn't asked for, which is why it's their choice now.

The plan deliberately doesn't write back to the task. A project's roadmap
reschedules through core because the roadmap and the board must agree about a
deadline; a personal plan is one person's intention, and pushing it onto the
task would move a deadline the whole team sees. So the page draws the plan,
keeps the deadline, and marks the gap between them.

**Both content URLs carry the package version** (`roadmap.js?v=1.7.0`). The
page and its script change together, and a cache between the app and the
server, such as a proxy that adds its own headers or the desktop app's disk
cache, could otherwise pair a new page with an old script.

## Its dependency on core

Contract **1.13** on the server since 1.9, for `ISoloQuery.AssignedTasksAsync`:
the person's assigned tasks across projects. Contract **1.14** in the browser
since 1.10, for `ISoloTaskPicker.PickAssignedAsync`, the host picker over
those tasks; with it, the 1.13 `[DashboardSection]` seam the roadmap renders
under, core's `GET api/users/me/tasks` for the people on their projects, and
the `solo:assigned-tasks` user topic that says when one of their tasks changed.

Before 1.9: contract **1.4** on the server and **1.6** in the browser. From 1.3, two
things on the server:
- the task's optional `StartAt`, which turns a deadline into a range;
- the hookable `task.setSchedule` endpoint that sets a task's start and
  deadline together.

The client half also uses the 1.3 seams:
- `[ProjectNavSection]` for the sidebar;
- `ISoloTaskDrawer` to open the board's drawer over the timeline;
- `[ExtensionSettings]` for the Admin panel.

From 1.4:
- `[ProjectHomeSection]` and `[ProjectCardSection]` for the project home and
  the All projects cards;
- `ISoloLiveUpdates` on the server and `ISoloLiveTopics` on the client, for live
  changes and presence.

From 1.5, `ISoloTaskPicker` for choosing the task to add. From 1.6,
`ISoloContextMenu` for the bar and day menus. Both are client-only, hence
`>=1.4 <2.0` for `soloApiVersion` and `>=1.6 <2.0` for `soloClientVersion`.
See [writing-extensions.md](../../docs/writing-extensions.md#contract-16).

## Building the package

```bash
build/pack-extension.sh Roadmap
```

Produces `artifacts/solo-roadmap-<version>.zip`, containing `extension.json`,
`server/Solo.Roadmap.dll`, `client/Solo.Roadmap.Client.dll` and `content/`.
The version is the manifest's, and is written only there:
`extensions/Directory.Build.props` stamps it on both assemblies.

CI builds this package on every pull request. For a `v*` tag, it attaches
the package to the GitHub release only when the Roadmaps sources, shared
contracts, or packaging script changed since the previous server release.

## Migrations

Scaffolded here, applied by the host at startup (gated on `Database__AutoMigrate`
like core's):

```bash
dotnet ef migrations add <Name> --project extensions/Roadmap/Solo.Roadmap --startup-project extensions/Roadmap/Solo.Roadmap
```

A failed migration disables this extension only. Its endpoints then answer 503
naming the reason, and Admin settings shows it.

## Upgrading from 1.9

1.10 adds the `PersonalRoadmapByChoice` migration, which deletes the rows 1.9
put on people's own roadmaps that they never dragged or resized: those are the
ones it added for them. A row someone planned is kept. The browser half needs a
client on contract 1.14 for the picker; until then the client skips the
package and shows no roadmaps, while the server keeps them.

## Upgrading from 1.8

1.9 adds the `PersonalRoadmap` migration, the `PersonalEntries` table in
`ext_roadmap`, which the host applies at startup. Both halves need a host on
contract 1.13, for the dashboard the person's roadmap renders on; on the
desktop app, update the app as well as the server. Until a client is on 1.13,
it skips the package and shows no roadmaps, while the server keeps them.
Entries now carry `projectAlias` and `projectName`, and a `schedule` that is
null everywhere but on a person's own roadmap.

## Upgrading from 1.6

1.7 adds no migration and needs nothing new from the host. Existing roadmaps
look the same as before: every entry already has a rank of its own, so every
task starts on its own row. Rows of more than one task use the new `joinId`
fields, so update the server package and the page together. A 1.6 page reading
a roadmap with shared rows still draws each task on its own row, in roadmap
order.

## Upgrading from 1.5

1.6 adds the `Milestones` migration, a new table in `ext_roadmap`, which the
host applies at startup. It needs nothing new from the host. The timeline read
now includes `milestones`, so update the server package and the page together.

## Upgrading from 1.4

1.5 adds no migration and needs nothing new from the host. Moving several rows
up or down uses a new endpoint, so update the server package and the page
together, as with any release.

## Upgrading from 1.3

1.4 adds no migration. Its client half needs contract 1.6, for the host's
context menu. On the desktop app, update the app as well as the server. Until
a client is on 1.6, it skips the package and shows no roadmaps, while the
server keeps them.

## Upgrading from 1.2

1.3 adds no migration. Its client half needs contract 1.5, for the host's task
picker, and its server half no longer has the `candidates` endpoint the old
picker read. On the desktop app, update the app as well as the server. Until a
client is on 1.5, it skips the package and shows no roadmaps, while the server
keeps them.

## Upgrading from 1.1

1.2 adds no migration, but it needs a host on contract 1.4. On the desktop app,
that means updating the app as well as the server. Until a client is on 1.4,
it skips the package and shows no roadmaps, while the server keeps them.

## Upgrading from 1.0

1.1's `SprintIndication` migration replaces 1.0's stripe settings, a start date
and an interval in days, with a weekday and a length in weeks:
- The weekday is the old start date's, except a start on 1 January, the old
  default, which becomes Monday.
- The interval becomes whole weeks, rounded, from 1 to 52.
