namespace Solo.Shared.Extensibility;

/// <summary>
/// The version of this contract. Extensions declare the range they support in
/// their manifest and the host refuses to load a package outside it.
/// </summary>
/// <remarks>
/// <para>Two ranges exist because they move independently. <c>soloApiVersion</c> is
/// checked on the server against this constant; <c>soloClientVersion</c> is
/// checked in the browser against the running client build, which in the
/// Electron shell is bundled with the app and can be older than the instance.
/// On the hosted web build the two are always the same number.</para>
///
/// <para><b>Adding a member to the contract is a minor bump, and it is not
/// optional.</b> A package compiled against the new member declares a floor
/// that excludes hosts without it, and the range check then refuses the package
/// with a sentence naming the reason. Leave the number alone and the check
/// passes on a host that cannot satisfy the package — which is worse than
/// having no check, because the failure surfaces as a broken page instead of
/// "update the app".</para>
///
/// <para>1.1.0 added <see cref="ISoloClientApi"/>: the client-side seam an
/// extension's pages use to call the API.</para>
/// <para>1.2.0 adds task-detail UI contributions, assignee identity reads,
/// versioned extension fields and transactional audit contributions.</para>
/// <para>1.3.0 adds task start dates (<c>TaskDto.StartAt</c>) with the
/// <c>task.setSchedule</c> operation, project sidebar sections, the host task
/// drawer (<see cref="ISoloTaskDrawer"/>), Admin settings panels and
/// <c>ISoloQuery.CallerAsync</c>.</para>
/// <para>1.4.0 adds sections on a project's home page and surfaces on its card
/// on All projects (<see cref="ProjectHomeSectionAttribute"/>,
/// <see cref="ProjectCardSectionAttribute"/>), and live topics with presence:
/// <c>ISoloLiveUpdates</c> to publish on the server, <see cref="ISoloLiveTopics"/>
/// to subscribe in the browser.</para>
/// <para>1.5.0 adds the host task picker (<see cref="ISoloTaskPicker"/>). It is
/// client-only, so a package needs 1.5 only in <c>soloClientVersion</c>.</para>
/// <para>1.6.0 adds the host context menu (<see cref="ISoloContextMenu"/>),
/// native in the desktop app. It is client-only too.</para>
/// <para>1.7.0 adds <c>ISoloCredentialIssuer</c>, through which signing a user
/// out everywhere revokes the credentials an extension issued them as well as
/// core's sessions. It is server-only, so a package needs 1.7 only in
/// <c>soloApiVersion</c>.</para>
/// <para>1.8.0 fills the gaps the first round of extension ideas ran into. On
/// the server: background work as a user who granted it (<c>ISoloBackground</c>),
/// member and comment reads on <c>ISoloQuery</c>, per-user live topics, and
/// three more hookable operations (<c>task.setBoard</c>, <c>task.setAssignees</c>,
/// <c>epic.setAssignees</c>). In the browser: contributions to task cards
/// (<see cref="TaskCardExtensionAttribute"/>), board column headers
/// (<see cref="BoardColumnExtensionAttribute"/>), project and board settings
/// (<see cref="ProjectSettingsSectionAttribute"/>,
/// <see cref="BoardSettingsSectionAttribute"/>), the app bar
/// (<see cref="AppBarExtensionAttribute"/>) and core's task menu
/// (<see cref="ISoloTaskMenuContributor"/>), plus
/// <see cref="ISoloLiveTopics.SubscribeUserAsync"/>. Both halves changed, so a
/// package using any of it needs 1.8 in whichever range covers the half that
/// uses it.</para>
/// <para>1.9.0 adds no seam. It carries the instance's branding on the shared
/// DTOs — <c>DisplayName</c> and <c>Tagline</c> on <c>AuthConfigDto</c> and the
/// instance settings DTOs, with <c>InstanceBranding</c> for their limits and
/// defaults — which core's own client and API use. They are members of a
/// published assembly all the same, so the number moves with them: a package
/// reading one needs 1.9 in the range covering the half that does.</para>
/// <para>1.10.0 adds client-sent live topic messages and refreshed sender roles,
/// markdown editor actions and link labels, and authenticated binary API calls.
/// Both server and client contracts changed.</para>
/// <para>1.11.0 adds scoped client workspace layout requests and initial task
/// picker filters for reference pickers that include completed work.</para>
/// <para>1.12.0 adds <c>updates</c> to <c>extension.json</c>: the URL of the
/// release manifest a package publishes its own updates through, so an
/// extension from outside this repository can be updated by the same admin
/// action as a first-party one. Manifest metadata rather than a seam, so
/// nothing compiles against it — but it is a member of a published assembly,
/// and a package that declares it needs a host that reads it, which is what the
/// range check is for. Server-side only, so a package that sets it needs 1.12
/// in <c>soloApiVersion</c> alone.</para>
/// <para>1.13.0 adds the Your Tasks dashboard's seams: the signed-in user's work
/// across projects as <c>AssignedTasksDto</c>, read on the server through
/// <c>ISoloQuery.AssignedTasksAsync</c> and in the browser from
/// <c>GET api/users/me/tasks</c>; collapsible sections above the personal board
/// (<see cref="DashboardSectionAttribute"/>); and the core user topic
/// <c>BoardHubConstants.AssignedTasksTopic</c> that nudges both. Both halves
/// changed, so a package using any of it needs 1.13 in whichever range covers
/// the half that uses it.</para>
/// <para>1.14.0 adds <see cref="ISoloTaskPicker.PickAssignedAsync"/>: the host
/// task picker over the signed-in person's assigned tasks from every project,
/// for a page that collects someone's own work. It is client-only, so a package
/// needs 1.14 only in <c>soloClientVersion</c>.</para>
/// <para>1.15.0 adds <c>Epics</c> and <c>EpicGroups</c> to
/// <c>AssignedTasksDto</c>: the epics the caller's tasks sit under and the
/// groups those epics belong to, so a page can say where a card lives on its
/// board. Both halves read the record, so a package using them needs 1.15 in
/// whichever range covers the half that does. The admin batch-update DTOs
/// (<c>UpdateExtensionsRequest</c>, <c>ExtensionBulkUpdateResultDto</c>,
/// <c>ExtensionUpdateFailureDto</c>) are core's own but members of the shared
/// assembly too; they arrived while the number sat at 1.14, unpublished, so
/// 1.15 is the first package that carries them.</para>
/// <para>1.16.0 adds core's notifications: <c>NotificationDto</c>,
/// <c>NotificationInboxDto</c>, the preference DTOs and <c>NotificationLimits</c>,
/// the <c>NotificationKind</c> enum, and the core user topic
/// <c>BoardHubConstants.NotificationsTopic</c>; and email: the email settings
/// DTOs and <c>EmailLimits</c>, the <c>DigestFrequency</c> and
/// <c>SmtpSecurity</c> enums, and <c>AuthConfigDto.EmailEnabled</c>. Core's own client and API use
/// them; no seam for extensions to raise notifications yet. They are members
/// of the shared assembly, so a package reading one needs 1.16 in the range
/// covering the half that does.</para>
/// <para>1.17.0 adds the kit, <c>Solo.Shared.Kit</c>: components an extension
/// builds a contribution from that say what each piece is — a row, a badge, a
/// button, a switch — and leave the drawing to the client, registered through
/// <c>ISoloKitRenderer</c>. Solo's web client draws them with MudBlazor; they
/// are there so that a client which is not a browser can draw the same
/// contribution with controls of its own. With them the shared assembly takes
/// its first dependency, on <c>Microsoft.AspNetCore.Components</c>. It is
/// client-only, so a package using the kit needs 1.17 in
/// <c>soloClientVersion</c> alone. Two additions to core's own DTOs arrive with
/// it: <c>UpcomingReminderDto</c>, the deadline reminders the iPhone, iPad and
/// Mac app schedules ahead, with <c>NotificationDto.Key</c> to match one to the
/// entry raised for it, and <c>ThemeDto.Background</c>.</para>
/// <para>1.18.0 adds file storage: <c>ISoloFiles</c>, for the files an extension
/// keeps outside the database, and <c>ISoloFileReferences</c>, how core learns
/// which of them are still used, registered with <c>AddFileReferences</c>. The
/// browser moves the bytes itself, through <c>solo.files</c> in core's client,
/// so a package that stores files needs 1.18 in both ranges. The DTOs of
/// <c>api/files</c> and <c>FileLimits</c> are core's own, and shared with its
/// clients.</para>
/// <para>1.19.0 adds two client seams: <c>ISoloClientApi.StreamAsync</c>, for an
/// endpoint that answers with server-sent events, and
/// <c>ISoloMarkdownRenderer</c>, core's own Markdown. A package using either
/// needs 1.19 in <c>soloClientVersion</c>. On the server it adds a behaviour and
/// no type: a package may carry a library named like the framework's that the
/// host doesn't have. One that does needs 1.19 in <c>soloApiVersion</c>, since
/// an older host fails to load it.</para>
/// </remarks>
public static class ContractVersion
{
    public const string Current = "1.19.0";

    /// <summary>
    /// <see cref="Current"/> as the loader compares it. Derived rather than
    /// written out a second time: a bump that changed only the string left the
    /// loader refusing a package that asked for exactly this version.
    /// </summary>
    public static readonly Version Parsed = Version.Parse(Current);
}
