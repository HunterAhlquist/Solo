---
title: Client half
lede: The client half is a Razor class library that the browser loads after sign-in. It holds your pages and the components that Solo draws in its own pages.
---

## The project

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <StaticWebAssetsEnabled>false</StaticWebAssetsEnabled>
  </PropertyGroup>

  <ItemGroup>
    <SupportedPlatform Include="browser" />
    <PackageReference Include="HunterAhlquist.Solo.Shared" Version="1.10.0" />
    <PackageReference Include="Microsoft.AspNetCore.Components.Web" Version="10.0.16" />
    <PackageReference Include="MudBlazor" Version="9.17.0" />
  </ItemGroup>
</Project>
```

Three rules apply to this project:

- **Reference `HunterAhlquist.Solo.Shared`, not `HunterAhlquist.Solo.Extensibility`.** The second package depends on ASP.NET Core and EF Core. They do not build for the browser.
- **Use the versions of the instance** for `Microsoft.AspNetCore.Components.Web` and `MudBlazor`. The instance supplies these libraries at run time. If you compile against a newer MudBlazor, your code can call members that the instance does not have.
- **Set `StaticWebAssetsEnabled` to `false`.** Static files go in the `content/` folder of the package.

## How Solo loads the client half

1. A person signs in.
2. The browser gets the list of extensions and compares each `soloClientVersion` with its own contract version.
3. The browser downloads each client assembly that it accepts.
4. Solo adds the `@page` routes of the assembly to its router.

This has three results:

- Your components get MudBlazor, dialogs, navigation and JS interop from Solo. You do not register them.
- A client half cannot register services. Its assembly loads after Solo builds its service container.
- Your pages do not exist before sign-in. A change to the sign-in page is the work of a [theme](../themes/index.md), not of an extension.

## Pages and navigation

A page is a Razor component with a route:

```html
@page "/roadmap/{ProjectAlias}"
@attribute [Authorize]
@inject ISoloClientApi Api

<PageTitle>Roadmap · Solo</PageTitle>
<MudText Typo="Typo.h1">Roadmap</MudText>

@code {
    [Parameter] public string ProjectAlias { get; set; } = "";
}
```

To put a link to the page in the sidebar, add a `nav` entry to the manifest. See [Navigation entries](manifest.md#navigation-entries).

An extension cannot read the name of the instance. A `<PageTitle>` that ends in "Solo" does not change on an instance with a different name.

## Call the API

Inject `ISoloClientApi`. It is the API client of Solo itself, so your requests use the same sign-in and the same address.

```csharp
var plans = await Api.GetAsync<List<PlanDto>>($"api/ext/plans/projects/{projectId}/plans");

await Api.SendAsync(HttpMethod.Put, $"api/tasks/{taskId}/schedule",
    new { startAt, deadlineAt, version });
```

| Method | Purpose |
|---|---|
| `GetAsync<T>(path)` | A `GET` request. Returns the response as `T`. |
| `SendAsync<T>(method, path, body)` | A request with a response body. Solo sends `body` as JSON. |
| `SendAsync(method, path, body)` | A request with no response body. |
| `StreamAsync(method, path, body)` | A request with a response that arrives in parts. See [Read an answer as it arrives](#read-an-answer-as-it-arrives). |
| `GetBytesAsync(path)` | A `GET` request for binary data. See [Binary data](#binary-data). |
| `SendBytesAsync<T>(method, path, content, contentType)` | A request with a binary body. Returns the JSON response as `T`. |
| `Resolve(path)` | A full address for a file that the browser gets. |
| `ResolveExternal(path)` | A full address that a person copies out of Solo. |

A response with an error status throws `SoloApiException`. The exception has the `StatusCode`, the `Title` and the `Detail` of the error.

Use the same client to change core data. A change then goes through authorization, hooks, the audit log and live updates.

### Resolve and ResolveExternal

The two methods give the same address in a browser. They give different addresses in the desktop app.

The desktop app serves the client from `http://localhost:41321` and sends API requests to the instance.

| Method | In the desktop app | Use it for |
|---|---|---|
| `Resolve` | `http://localhost:41321/…` | A stylesheet, a script or an image that the page loads. |
| `ResolveExternal` | The address of the instance | An address that a person pastes into a different program. |

If you show `Resolve` output to a person, the address works only on their own computer.

### Binary data

Contract 1.10 added `GetBytesAsync` and `SendBytesAsync`. They use the same sign-in as the other methods, and they throw the same `SoloApiException`.

- `GetBytesAsync` returns a `SoloBinary` with the `Content` and the `ContentType`.
- `SendBytesAsync<T>` sends a byte array with a media type.
- `SoloApiException.RetryAfter` has the delay from a `Retry-After` header. After status `429`, wait for that time before the next request.

An `<img>` request sends no credential, so it cannot load an image that only members can see. Get the image with `GetBytesAsync`. Then make an object URL in your script, and revoke it when the image goes away. Solo permits `blob:` images in the browser and in the desktop app.

Your endpoint must check access for each image request. Give the response of an uploaded file a content security policy of its own, so the file cannot run as a page of Solo.

These methods hold the full content in memory. For a large file, use [`solo.files`](#move-files).

## Read an answer as it arrives

Contract 1.19 added this. `StreamAsync` reads server-sent events and gives you each one when it arrives.

```csharp
await foreach (var item in Api.StreamAsync(HttpMethod.Post, "api/ext/plans/explain", new { planId }, stop.Token))
{
    if (item.Type == "text") answer += item.Data;
    if (item.Type == "done") complete = true;
    StateHasChanged();
}
```

- An error status throws `SoloApiException` before the first event.
- To stop, cancel the token or leave the loop. The server then cancels the request.
- Send a last event that says that the answer is complete. If it does not arrive, the connection stopped too early.

On the server, return `TypedResults.ServerSentEvents` from the action, and set the header `X-Accel-Buffering: no`. Without the header, some reverse proxies hold the events back.

```csharp
[HttpPost("explain"), Authorize]
public IResult Explain(ExplainRequest request, CancellationToken ct)
{
    Response.Headers["X-Accel-Buffering"] = "no";
    return TypedResults.ServerSentEvents(ExplainAsync(request, ct));
}
```

- **Do all checks before the first event.** Before it, the action can still answer with an error status. After it, the status is sent, and you must report a failure as an event of your own.
- **Give the cancellation token to the work.** When the page stops, Solo cancels the token of the action.
- **Send an event each 15 seconds** while you have no data to send. A proxy closes a connection that is silent for a long time.

A stream is for one page that waits for one answer. To tell open pages that data changed, use [live updates](hooks-and-events.md#live-updates).

## Show Markdown

Contract 1.19 added this. Inject `ISoloMarkdownRenderer` to show Markdown as Solo shows a description. It removes raw HTML and unsafe links, and makes links from serial numbers such as `||DMD-PXW26-2||`. It also shows the [labels that extensions give to links](#give-labels-to-links).

```razor
@Markdown.Render(plan.Summary)
@Markdown.Render(answer, new() { Images = false })
```

With `Images = false`, an image becomes a link. Use this for text that a program wrote. A page can load an image from each `https` address. A browser sends a request to the address of an image immediately, and the address can contain private text.

## Move files

Contract 1.18 added this. To send or read a stored file, call `solo.files` from the script of your extension. Do not send a large file through `ISoloClientApi`: it holds the full file in memory.

```js
const file = await solo.files.upload(blob, {
    projectId, extensionId: 'plans', name: blob.name,
    onStarted: id => { /* keep the ID to resume */ },
    onProgress: (sent, total) => { /* show progress */ },
});
```

| Function | Purpose |
|---|---|
| `upload(blob, options)` | Send a `File` or a `Blob`. Returns the stored file: `id`, `name`, `size`, `sha256` and more. |
| `cancel(uploadId)` | Delete an upload that you do not want to complete. |
| `open(fileId, { offset, signal })` | Read a file. Returns a `Response`. |
| `save(fileId, { name })` | Download a file to the computer of the person. |

- **Resume.** Give the ID from `onStarted` as the `resume` option, with the same file. The ID stays valid after the page loads again, so you can store it. Solo then sends only the missing parts. If the file changed, the function throws an error: start again without `resume`. On an `http` address, Solo sends the full file again. An upload stays available for seven days after the last part.
- **Stop.** Give an `AbortSignal` as the `signal` option.
- **Errors.** An error has the HTTP `status`. The value `0` means that the instance did not answer. The value `409` means that a different version of the file was sent to the same upload: start again without `resume`. The functions already try again after a lost connection.
- **Links.** A plain link to a stored file does not work, because a link sends no credential. `save` gets an address that works one time, and the browser downloads from it directly.

An upload alone does not connect the file to your data. Send the ID to your own endpoint and check it there. See [Store files](server.md#store-files).

## Static content

Files in the `content/` folder of the package are available at:

```
/api/extensions/<id>/content/<path>
```

- **Solo serves `content/` without sign-in.** A `<link>` or an `<img>` request sends no credential, so Solo cannot check it. Put no secret in `content/`.
- **Add the version to each address.** Use `?v=` and your package version, for example `roadmap.js?v=1.7.0`. A proxy or the desktop app can keep an old file. Without the version, a new page can then load an old script.

Solo sets a content type for these file types: `.css`, `.js`, `.json`, `.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.svg`, `.woff`, `.woff2`.

### Add a stylesheet

Put the `<link>` in the markup of the page:

```html
<link rel="stylesheet" href="@Api.Resolve("api/extensions/plans/content/plans.css?v=1.0.0")" />
```

> Do not put a stylesheet in `<HeadContent>`. Solo uses `<HeadContent>` for the stylesheet and fonts of the theme. Only one `<HeadContent>` shows at a time. Your page would replace the theme of the full app while it is open.
{: .warning}

`<PageTitle>` has no such problem.

## Contribute to core pages

Solo draws your components in its own pages. To contribute, put an attribute on a component. Solo gives the component its parameters.

All attributes are in the namespace `Solo.Shared.Extensibility`.

| Attribute | Where Solo draws it | Parameters | Since |
|---|---|---|---|
| `[TaskDetailExtension]` | In the task drawer, below the assignees. | `Task`, `CanWrite`, `OnChanged` | 1.2 |
| `[ProjectNavSection("Title")]` | In the sidebar, as a section of each project. | `Project`, `CanWrite` | 1.3 |
| `[ExtensionSettings]` | In the Admin settings, in the entry of your extension. | `ExtensionId` | 1.3 |
| `[ProjectHomeSection("Title")]` | On the first tab of the project home, below the boards. | `Project`, `CanWrite` | 1.4 |
| `[ProjectCardSection("Title")]` | On the card of each project on the Projects page. | `Project`, `CanWrite` | 1.4 |
| `[TaskCardExtension]` | On each task card, next to the deadline ring. | `Task`, `ProjectId`, `CanWrite` | 1.8 |
| `[BoardColumnExtension]` | In the board header, next to the title of each column. | `Board`, `Status`, `Tasks`, `CanWrite` | 1.8 |
| `[ProjectSettingsSection("Title")]` | On the **Settings** tab of a project. | `Project`, `CanWrite` | 1.8 |
| `[BoardSettingsSection("Title")]` | In the **Board settings** dialog. | `Board`, `CanWrite` | 1.8 |
| `[AppBarExtension]` | In the app bar, on each page. | None | 1.8 |
| `[DashboardSection("Title")]` | On the **Your Tasks** page, above the board. | None | 1.13 |

The parameter types are:

| Parameter | Type |
|---|---|
| `Task` | `TaskDto` |
| `Project` | `ProjectSummaryDto` |
| `Board` | `BoardDto` |
| `Tasks` | `IReadOnlyList<TaskDto>` |
| `Status` | `TaskState` |
| `ProjectId` | `Guid` |
| `ExtensionId` | `string` |
| `CanWrite` | `bool` |
| `OnChanged` | `EventCallback` |

An example of a sidebar section:

```html
@attribute [ProjectNavSection("Plans", Order = 0)]
@inject ISoloClientApi Api

@foreach (var plan in _plans)
{
    <MudNavLink Href="@($"plans/{Project.Alias}/{plan.Id}")">@plan.Title</MudNavLink>
}

@code {
    [Parameter] public ProjectSummaryDto Project { get; set; } = null!;
    [Parameter] public bool CanWrite { get; set; }

    private List<PlanDto> _plans = [];

    protected override async Task OnInitializedAsync() =>
        _plans = await Api.GetAsync<List<PlanDto>>($"api/ext/plans/projects/{Project.Id}/plans");
}
```

### Rules for all contributions

- **Solo draws the title.** For an attribute with a title, your component draws only the content below the title.
- **Order.** Each attribute except `[TaskDetailExtension]` and `[ExtensionSettings]` has an `Order` property. Solo sorts by `Order`, then by extension ID.
- **Errors stay local.** Solo draws each contribution in its own error boundary. If your component throws an exception, Solo shows a short error in its place.
- **Contributions appear late.** Extension assemblies load after sign-in. A section appears a moment after the page.
- **`CanWrite` only helps the layout.** It is the test that Solo uses for its own controls. For a project, that is the test for **Add board**. Use it to hide a control. Your endpoint must still check access.
- **No services.** To refresh a section after your own page changes data, use a static event in your assembly. Remove the handler in `Dispose`.

### Rules for specific contributions

**Sidebar section.** The sidebar shows **Boards** first, then one section for each contribution, then the project settings and the `nav` entries. Solo draws the content of a project only when a person expands the project. Load your data when the component first renders.

**Project home.** Solo adds the titles of the sections to the name of the tab, for example **Boards & Roadmaps**.

**Task drawer.** Call `OnChanged` after you save. Solo then loads the task again and gets its new version. [`LlmWork.razor`](https://github.com/HunterAhlquist/Solo/tree/main/extensions/AI/Solo.AI.Client) in the Solo AI extension is an example.

**Task card.** A board can show hundreds of cards, and Solo draws your component one time for each card.

- Load the data one time for the board, not one time for each card. Keep it in a static cache in your assembly.
- Show a small item: a badge, a chip or a number. Show nothing when you have no data.
- A click on a card opens the task drawer. Add `@onclick:stopPropagation` to a control in your component.
- To keep the cache current, use a [live topic](hooks-and-events.md#live-updates).
- Solo also draws your component on the cards of the **Your Tasks** page.

**Board column.** `Tasks` holds all tasks in the column, in all lanes. This includes the finished cards that the board does not show. It is the set that Solo counts, so a count needs no request. Solo draws your component after its own count. The board header is hidden on a phone, so a column contribution is not visible there. The **Your Tasks** page has no board columns for a contribution.

**Project card.** Solo draws this section one time for each project on the Projects page. Keep its request small.

**Settings sections.** Your section saves through your own endpoint, with its own control or at each change. Protect that endpoint with `SoloPolicies.ProjectOwner` or `SoloPolicies.ProjectWrite`, on a route with the project ID or the board ID. Solo shows the **Settings** tab only to owners, but that does not protect an endpoint. The **Save** button of the **Board settings** dialog saves only the fields of Solo.

For a value of one board, use a [field on the board](server.md#fields-on-core-records). A write to the field changes the version of the board. The dialog gets the new version, so the **Save** button gives no conflict.

**Admin settings panel.** Solo shows the panel only for an extension with the state **loaded**. Protect the endpoints of the panel with `SoloPolicies.SuperAdmin`.

**App bar.** Solo draws your component before the connection indicator and the account menu. Show one icon button, with a badge if necessary. The app bar is narrow on a phone, and all extensions share it. Use it for a state that changes while the person is on a different page, such as a count of unread items or a timer. To keep a count current, use a [user topic](hooks-and-events.md#user-topics). To open a page, a `nav` entry is still the correct method.

**Your Tasks section.** Solo draws each section below a header with your title. A person can collapse a section, and Solo remembers that for each person. Solo does not render a collapsed section, so load the data in the component. The component gets no parameters: read the tasks of the person from [`api/users/me/tasks`](server.md#the-tasks-of-one-person).

## The kit

A contribution is ordinary Razor, and only a browser can draw it. For a small contribution, use **the kit**: components that say what each part is and let the client draw it. Contract 1.17 added it. Solo draws a kit component with the same component that it uses for the same job, so it matches Solo without a stylesheet. A client that is not a browser can draw it with its own controls.

Add `@using Solo.Shared.Kit` to the component.

```razor
@attribute [ProjectCardSection("Sprints")]
@using Solo.Shared.Kit

<SoloStack Spacing="SoloSpacing.None">
    @foreach (var sprint in _sprints)
    {
        <SoloRow @key="sprint.Id" Icon="Flag" Title="@sprint.Name" Href="@($"sprints/{Project.Alias}/{sprint.Id}")">
            <SoloBadge Text="@($"{sprint.Remaining} left")" Tone="SoloTone.Warning" />
        </SoloRow>
    }
</SoloStack>
```

| Component | Purpose | Parameters |
|---|---|---|
| `SoloStack` | Puts its children in a line. | `Direction`, `Spacing`, `Align`, `ChildContent` |
| `SoloText` | Shows text. | `Text`, `Variant`, `Tone` |
| `SoloIcon` | Shows an icon. | `Name`, `Tone`, `Label` |
| `SoloBadge` | Shows one or two words in a pill. | `Text`, `Icon`, `Tone` |
| `SoloButton` | Does an action or opens a page. | `Text`, `Icon`, `Variant`, `Destructive`, `Disabled`, `OnClick`, `Href` |
| `SoloRow` | Shows one line of a list: an icon, a title, and its children at the far end. | `Title`, `Subtitle`, `Icon`, `Disabled`, `OnClick`, `Href`, `ChildContent` |
| `SoloProgress` | Shows progress from 0 to 1. | `Value`, `Tone`, `Label` |
| `SoloToggle` | Sets a value to on or off. | `Label`, `Value`, `ValueChanged`, `Disabled` |
| `SoloTextField` | Lets the person write one line or several lines of text. | `Label`, `Value`, `ValueChanged`, `Placeholder`, `Multiline`, `Disabled` |
| `SoloPicker` | Lets the person pick one of a small number of options. | `Label`, `Value`, `ValueChanged`, `Options`, `Placeholder`, `Disabled` |

The values of the parameters are:

| Parameter | Values |
|---|---|
| `Tone` | `Default`, `Muted`, `Primary`, `Success`, `Warning`, `Danger` |
| `Direction` of `SoloStack` | `Vertical`, `Horizontal` |
| `Spacing` of `SoloStack` | `None`, `Small`, `Medium`, `Large` |
| `Align` of `SoloStack` | `Start`, `Center`, `End`, `Stretch` |
| `Variant` of `SoloText` | `Body`, `Caption`, `Label`, `Heading` |
| `Variant` of `SoloButton` | `Primary`, `Secondary`, `Plain` |

The attribute, the parameters from Solo, `ISoloClientApi`, live topics, dialogs and `ISoloTaskPicker` work with kit components as they do with ordinary Razor. A package that uses the kit needs `1.17` in `soloClientVersion`.

- **Text is text.** Solo shows each string as you wrote it. A string cannot contain markup.
- **You cannot style a kit component.** It has no `Class` and no `Style`. If you need your own appearance, use ordinary Razor.
- **Use `Href` to open a page and `OnClick` to do an action.** `Href` is an address in the app, relative to the instance, such as `projects/DMD/boards/main` or a route of your extension. If you set both, Solo calls `OnClick` and then opens the page.
- **Prefer `Href` to navigation in a handler.** A client that has its own screen for the address can then open that screen.
- **`SoloTextField` calls `ValueChanged` when the person stops writing for a moment and when the person leaves the field.** After the person leaves the field, it shows the `Value` that you supply. Your handler can change the text, or keep the old value to refuse the new text. The value is always text. The kit has no field for a number or a date. To report a wrong value, show a `SoloText` next to the field.
- **`Options` on `SoloPicker` is a list of `SoloOption(Value, Label)`.** The person sees `Label`. `ValueChanged` gets `Value`. If `Value` on the picker is not the value of an option, the picker shows `Placeholder`. Use a picker for a small number of options that fit in a menu.
- **`ValueChanged` works with `@bind-Value`** on `SoloToggle`, `SoloTextField` and `SoloPicker`.
- **An icon is a name.** Use the names that a `nav` entry in the manifest accepts, such as `Flag`, `Calendar`, `Chat`, `People`, `Dashboard`, `Book`, `Star`, `Bolt` and `Robot`. The full list is `SoloIcons` in `Solo.Client`. For a name that a client does not know, the client shows a default icon.
- **Give `SoloIcon` a `Label`** when no text next to the icon gives its meaning.
- **Put only kit components in `SoloStack` and `SoloRow`.** A client that draws the kit with its own controls does not show other content. Build a contribution fully from the kit, or fully from ordinary Razor.
- **You cannot add a kit component.** The components are sealed. Each one must work in each client, so a new one is a change to the contract.
- **In your tests**, a kit component draws plain HTML with a `data-solo-kit` attribute. A button is a real `<button data-solo-kit="button">`, and a toggle is a real checkbox. Other values are `"row"` and `"toggle"`. A click or a change calls your handler, so a bUnit test can use the component.

### Pages and `[WebPage]`

You can also build a page of your extension from the kit. A client that draws the kit with its own controls then draws the whole page as one of its own screens. You do not mark such a page.

If a page needs more than the kit has, add `[WebPage]`:

```razor
@page "/burndown/{ProjectAlias}"
@attribute [WebPage]
@using Solo.Shared.Kit
```

A client that is not a browser shows a `[WebPage]` page from the web client. In a browser, the attribute changes nothing.

- **A page is drawn by one or the other.** A client does not mix its own controls and web content on one page. If part of the page is not the kit, add `[WebPage]`.
- **A page without the attribute that is not all kit still works.** The client shows it from the web client when the page first renders content that is not a kit component. The person sees the page change. Add `[WebPage]` to prevent that.
- **Add `[WebPage]` to a page that reads its query string.** A page with a `[SupplyParameterFromQuery]` parameter is treated as a `[WebPage]` page. Solo cannot see that a page reads `NavigationManager.Uri`, so add the attribute yourself. Only a page in the web client has the address of the browser.
- **Route parameters always work.** A page gets its route parameters from each client.
- **A page drawn from the kit has no layout and no `PageTitle`.** The client uses the label of the `nav` entry, or the name of your extension, as the title.
- **While the page loads, render kit components or nothing.** The kit has no spinner. A `MudProgressCircular` is not a kit component, so the client then shows the page from the web client.
- **Dialogs and messages work.** A handler on a kit page can use `ISoloTaskPicker`, `IDialogService` and `ISnackbar`.
- **A page from before contract 1.17** has no kit components, so the client shows it from the web client.

### The app for iPhone, iPad and Mac

The app for iPhone, iPad and Mac draws the kit with its own controls. Your code still runs in the web client, which the app keeps in a page of its own. The app signs that page in with a hosted session, from `POST api/auth/sessions/hosted`. A hosted session continues for one hour, and the app renews it. It is the same person, with two limits:

- **It cannot administer the instance.** An endpoint with `SoloPolicies.SuperAdmin` answers `403`, also for a super admin. The access to projects does not change.
- **It cannot give a grant for background work.** `GrantAsync` throws `InvalidOperationException`. Ask for the grant on a page in a browser.

For an `[ExtensionSettings]` panel, this has two results:

- A panel that you build from the kit shows in the app. If it saves through a `SuperAdmin` endpoint, the app refuses the save and tells the person to make the change on the web.
- A panel of ordinary Razor does not show in the app.

## Services from Solo

Inject these services into a page or a component. They are in `Solo.Shared.Extensibility`.

| Service | Purpose | Since |
|---|---|---|
| `ISoloClientApi` | Call the API. | 1.1 |
| `ISoloTaskDrawer` | Open the task drawer on your page. | 1.3 |
| `ISoloLiveTopics` | Get [live updates](hooks-and-events.md#live-updates). | 1.4 |
| `ISoloTaskPicker` | Let a person select a task. | 1.5 |
| `ISoloContextMenu` | Show a menu at the pointer. | 1.6 |
| `ISoloLiveTopics.SendAsync` | [Send a message to your server half](hooks-and-events.md#messages-from-a-page). | 1.10 |
| `ISoloWorkspace` | Use the full page. | 1.11 |
| `ISoloMarkdownRenderer` | [Show Markdown](#show-markdown). | 1.19 |

### Open the task drawer

`ISoloTaskDrawer.OpenAsync(taskId)` opens the same drawer that a board uses, on your page.

```html
@inject ISoloTaskDrawer Drawer
@implements IDisposable

@code {
    protected override void OnInitialized() => Drawer.Changed += OnDrawerChanged;

    private Task OpenAsync(Guid taskId) => Drawer.OpenAsync(taskId);

    private void OnDrawerChanged(TaskDrawerChange change) => InvokeAsync(() =>
    {
        // change.Kind is Saved, Moved or Deleted.
        // change.Task is the current TaskDto, or null after a deletion.
        StateHasChanged();
    });

    public void Dispose() => Drawer.Changed -= OnDrawerChanged;
}
```

- `Changed` reports each change to the open task. This includes changes that a different person makes.
- After `Moved`, `change.Task` has the new board, and Solo opens the page of that board.
- `Closed` reports that the drawer closed. The drawer also closes when the person goes to a different page.
- The drawer applies the access of the person. A member with the Read only role cannot change the task.
- If a board page shows a different board when you call `OpenAsync`, Solo opens the board page of the task.
- You cannot render the drawer component of Solo yourself. It depends on the state of a board page.

### Let a person select a task

`ISoloTaskPicker.PickAsync` shows the task picker of Solo. The picker searches by name, serial number or epic.

```csharp
var task = await Picker.PickAsync(Project.Id, new TaskPickerOptions
{
    Title = "Link a task",
    Exclude = _linked.Select(l => l.TaskId).ToHashSet(),
    AllExcludedText = "Every task in this project is already linked.",
});

if (task is null)
{
    return;
}
```

- The method returns a `TaskDto`, or `null` when the person cancels. The picker also closes and returns `null` when your `CancellationToken` cancels, and when the person goes to a different page.
- `Exclude` holds the IDs of tasks that the picker must not show. Use it for the tasks that your feature already has. The picker cannot know your data.
- The picker shows only tasks that the person can see. Your endpoint must still check the task that it gets.
- The picker groups the tasks by board, then by epic, in the order of the board.
- The picker hides finished tasks and the tasks of closed boards until the person shows them. To show them from the start, set `IncludeFinished` and `IncludeClosedBoards` to `true`. Contract 1.11 added these two options. Use them for a picker that refers to old work.
- If your page reports `Editing` presence while one of its dialogs is open, do the same while the picker is open.

Contract 1.14 added `PickAssignedAsync`. It shows the tasks of the signed-in person from all projects, not the tasks of one project:

```csharp
var task = await Picker.PickAssignedAsync(new TaskPickerOptions
{
    Title = "Add one of your tasks",
    Exclude = alreadyShown,
});
```

- The picker shows the tasks that [`api/users/me/tasks`](server.md#the-tasks-of-one-person) returns.
- The picker groups them by project and board, then by epic.
- The picker never shows the tasks of closed boards. It ignores `IncludeClosedBoards`.
- The other options work as they do for `PickAsync`.

### Show a menu

`ISoloContextMenu.ShowAsync` shows a menu at a position on the page. The desktop app shows a native menu.

```csharp
private async Task OnRowMenuAsync(MouseEventArgs e, Milestone milestone)
{
    var choice = await Menu.ShowAsync(e.ClientX, e.ClientY,
    [
        new ContextMenuItem("open", "Open milestone") { Icon = Icons.Material.Filled.OpenInNew },
        new ContextMenuItem("delete", "Delete milestone") { Danger = true, SeparatorBefore = true },
    ]);

    if (choice == "delete")
    {
        await DeleteAsync(milestone);
    }
}
```

- The method returns the `Id` of the selected item. It returns `null` when the person closes the menu, when a different menu opens, when the person goes to a different page, or when your `CancellationToken` cancels.
- Add `@oncontextmenu:preventDefault="true"` to the element, or call `preventDefault()` in your script. Without it, the browser also shows its own menu.
- Give the position of the pointer in the viewport: `ClientX` and `ClientY`.
- `Icon` is an icon of MudBlazor. It is not a kit icon name.
- A native menu shows only the label. `Icon` and `Danger` have no effect there. Make the label of a destructive command clear.
- Do not show a command that the person cannot use. The menu does not check access. Your endpoint does.
- A touchscreen has no right-click. Give the same menu a button, or open it after a long press.

### Add commands to the task menu

Solo shows a menu for a task when a person right-clicks a card. The **More actions** button in the task drawer shows the same menu. Contract 1.8 lets an extension add commands to it.

Write a class, not a component:

```csharp
[TaskMenuContributor(Order = 0)]
public sealed class SprintMenu(ISoloClientApi api) : ISoloTaskMenuContributor
{
    public ValueTask<IReadOnlyList<ContextMenuItem>> ItemsAsync(TaskMenuContext context, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<ContextMenuItem>>(context.CanWrite
            ? [new ContextMenuItem("add", "Add to sprint")]
            : []);

    public Task OnChosenAsync(string itemId, TaskMenuContext context) =>
        api.SendAsync(HttpMethod.Post, $"api/ext/sprints/tasks/{context.Task.Id}", null);
}
```

- Solo creates the class for each menu. The constructor can take the services of Solo, such as `ISoloClientApi`, `ISoloTaskPicker` and `IDialogService`. If the class is disposable, Solo disposes it after the menu closes.
- Solo waits for `ItemsAsync` before it shows the menu. Answer from data that you have. If the method takes longer than 1 second or throws an exception, Solo omits your commands from that menu. The other commands still show.
- The item IDs are your own. Two extensions can use the same ID, and `OnChosenAsync` gets the ID that you gave.
- The commands of Solo are first. The commands of each extension follow as one group.
- Do not show a command that the person cannot use. The menu does not check access.
- A board shows this menu on a right-click only when an extension contributes a command. With no such extension, the browser shows its own menu.

### Use the full page

Contract 1.11 added `ISoloWorkspace`. A page uses it to get more room, for example for a document editor.

```csharp
@inject ISoloWorkspace Workspace
@implements IDisposable

@code {
    private IDisposable? _workspace;

    protected override void OnInitialized() =>
        _workspace = Workspace.Enter(new WorkspaceOptions(
            FullWidth: true, FillHeight: true, CollapseNavigation: true));

    public void Dispose() => _workspace?.Dispose();
}
```

| Option | Result |
|---|---|
| `FullWidth` | Solo removes the maximum width of the page content. |
| `FillHeight` | The page fills the available height. Solo removes the footer and the padding of the page. Your page must scroll its own content. |
| `CollapseNavigation` | Solo collapses the sidebar. The person can open it again with the menu button. |

- Keep the object that `Enter` returns, and dispose it when the page goes away. Solo then restores the layout.
- If a page calls `Enter` while a different workspace is active, the end of the second one restores the options of the first.

### Add buttons to the Markdown editor

Contract 1.10 added this. A class with `[MarkdownEditorAction]` adds buttons to the Markdown editor of Solo. A button inserts Markdown at the cursor.

```csharp
[MarkdownEditorAction(Order = 0)]
public sealed class InsertPlanLink(ISoloTaskPicker picker) : ISoloMarkdownEditorAction
{
    public ValueTask<IReadOnlyList<MarkdownEditorButton>> ButtonsAsync(
        MarkdownEditorContext context, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<MarkdownEditorButton>>(
            [new MarkdownEditorButton("plan", "Link a plan") { Icon = Icons.Material.Filled.Flag }]);

    public async Task<string?> OnChosenAsync(
        string buttonId, MarkdownEditorContext context, CancellationToken ct)
    {
        // Show a dialog here, then return the Markdown to insert.
        return "[Plan](/plans/DMD/1)";
    }
}
```

- `MarkdownEditorContext` has the `ProjectId`, the `Surface`, the `EntityId` and the `SelectedText`. `Surface` is `TaskDescription`, `EpicDescription` or `Comment`.
- `OnChosenAsync` returns plain Markdown. Solo puts it at the cursor, or in the place of the selection. `null` inserts nothing.
- `ButtonsAsync` has 1 second.
- `Icon` is an icon of MudBlazor, such as `Icons.Material.Filled.Flag`.
- The editor refuses text that makes the content longer than its limit.
- The button IDs are your own. Two extensions can use the same ID.
- Solo creates the class with the services of Solo, and disposes it with the editor.

### Give labels to links

Contract 1.10 added this. A class with `[MarkdownLinkProvider]` replaces the text of links to your pages, for example with the current title of a document.

```csharp
[MarkdownLinkProvider]
public sealed class PlanLinks(ISoloClientApi api) : ISoloMarkdownLinkProvider
{
    public bool Claims(string url) => url.StartsWith("/plans/", StringComparison.Ordinal);

    public async ValueTask<IReadOnlyDictionary<string, string>> LabelsAsync(
        IReadOnlyList<string> urls, CancellationToken ct) =>
        await api.SendAsync<Dictionary<string, string>>(HttpMethod.Post, "api/ext/plans/labels", urls, ct);
}
```

- **`Claims` must be fast.** It is not asynchronous. Solo calls it for each link.
- **`LabelsAsync` gets all the links that you claim, in one call.** It has 1 second. Return plain text for each address.
- **Solo shows the text first.** It draws the Markdown immediately, with the label that the author wrote, and then replaces the labels.
- **Keep a cache.** Solo calls the provider each time it draws the Markdown.
- **Some links keep their text.** This applies to an image, to an unsafe address, and to an address that you do not return. It also applies when the provider fails.
- **Without your extension, a link still works.** It shows the label that the author wrote.
