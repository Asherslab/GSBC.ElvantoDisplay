namespace GSBC.ElvantoDisplay.Contracts;

// The web UI's JSON. Each record is what one endpoint takes or returns; the server and the WASM app share these, so a
// renamed field is a build error rather than a silently empty page.

/// <summary>An answer that failed, in words to show the person.</summary>
public sealed record Problem(string Message);

// --- Accounts ---------------------------------------------------------------------------------------------------------

/// <summary>Who this browser is signed in as. <c>Permissions</c> are names from <see cref="Contracts.Permissions"/>.</summary>
/// <c>Admin</c>: holds the built-in Admin role, so may view as another role. <c>ViewingAs</c>: the role being viewed as, whose
/// permissions are then the only ones in <c>Permissions</c> (the server enforces them too).
public sealed record Me(bool SignedIn, Guid? Id, string? Name, IReadOnlyList<string> Permissions, bool Admin = false, string? ViewingAs = null)
{
    public static readonly Me SignedOut = new(false, null, null, []);
    public bool Can(string permission) => Permissions.Contains(permission);
}

public sealed record CredentialRequest(string CredentialJson);
public sealed record TokenRequest(string Token);
public sealed record InvitationRequest(string Token, string? Name);
public sealed record AcceptRequest(string Token, string? Name, string CredentialJson);

/// <summary>An invitation as the person opening it sees it: the name chosen for them, if any, and whether it is the first admin's setup link.</summary>
public sealed record InvitationView(string? ForName, bool Setup, string? RoleName);

public sealed record InviteRequest(string? ForName, Guid RoleId);
public sealed record InvitationCreated(string Token, DateTimeOffset ExpiresAt);

public sealed record PasskeyView(string Id, string? Name, DateTimeOffset CreatedAt, bool Synced);
public sealed record PersonView(Guid Id, string Name, DateTimeOffset JoinedAt, bool IsYou, IReadOnlyList<Guid> RoleIds, IReadOnlyList<PasskeyView> Passkeys);
public sealed record RoleView(Guid Id, string Name, IReadOnlyList<string> Permissions, bool BuiltIn);
public sealed record PeopleView(IReadOnlyList<PersonView> People, IReadOnlyList<RoleView> Roles, IReadOnlyList<PendingInvitation> Invitations);
public sealed record PendingInvitation(Guid Id, string? ForName, string RoleName, DateTimeOffset ExpiresAt);

public sealed record PersonRequest(Guid PersonId);
public sealed record PersonRolesRequest(Guid PersonId, IReadOnlyList<Guid> RoleIds);
public sealed record RemovePasskeyRequest(Guid PersonId, string PasskeyId);
public sealed record InvitationIdRequest(Guid InvitationId);
/// <summary>Make a role (no id) or change one: its name and the permissions it grants. Admin can't be changed.</summary>
public sealed record RoleRequest(Guid? Id, string? Name, IReadOnlyList<string> Permissions);
public sealed record RoleIdRequest(Guid RoleId);

// --- Screens (the fleet) and their enrolment ----------------------------------------------------------------------------

public enum StationKind { Checklist, Overview }

public sealed record StationView(Guid Id, string Name, StationKind Kind, int Order, string Colour);

/// <summary>
/// A screen as the fleet page lists it. <c>StationId</c> null: schedule only. <c>State</c>: its last report, if any.
/// <c>Channel</c>: set from the fleet page (null: the screen's own). <c>LastCommand</c>: the latest thing asked of it.
/// <c>Target</c>: the firmware it should run (its channel's release, or the hold), if the server has one for it.
/// </summary>
public sealed record DeviceView(
    Guid Id, string Name, string Mac, Guid? StationId, string? Firmware,
    DateTimeOffset ApprovedAt, string? ApprovedBy, DateTimeOffset? LastSeenAt, bool Revoked, ScreenStateView? State = null,
    string? Channel = null, CommandView? LastCommand = null, string? Target = null);

/// <summary>What can be asked of a screen from the fleet page.</summary>
public static class ScreenCommands
{
    /// <summary>Show its name full-screen for half a minute, to find it at the desk.</summary>
    public const string Identify = "identify";

    public const string Restart = "restart";

    /// <summary>Arg: stable, beta or off. Also becomes the screen's channel on the server.</summary>
    public const string Channel = "channel";

    /// <summary>Install its update now, even during a service.</summary>
    public const string Update = "update";

    /// <summary>
    /// Move to another WiFi network (<see cref="WifiRequest"/>, never through <see cref="CommandRequest"/>): saved only once
    /// joined and the server answers through it, else back to the old one. The fleet page sees the network's name only.
    /// </summary>
    public const string Wifi = "wifi";

    public static readonly string[] All = [Identify, Restart, Channel, Update];

    public static readonly string[] Channels = ["stable", "beta", "off"];
}

public sealed record CommandRequest(IReadOnlyList<Guid> DeviceIds, string Kind, string? Arg);

/// <summary>One screen at a time: a network that doesn't work is found out on one screen, not the whole desk.</summary>
public sealed record WifiRequest(Guid DeviceId, string Ssid, string? Password);

/// <summary>Status: waiting (not sent yet), sent, done, failed, expired.</summary>
public sealed record CommandView(Guid Id, string Kind, string? Arg, DateTimeOffset CreatedAt, string? CreatedBy, string Status, string? Result, DateTimeOffset? DoneAt);

/// <summary>
/// What a screen last said about itself (it reports when its event stream connects and every few minutes after).
/// Path: lan | tunnel, as the server saw the request arrive. Reset: why it last restarted (power-on, software, panic,
/// watchdog, brownout, external, other). Sd: ok | failing | none (running from internal flash). Memory in bytes:
/// Heap is free internal RAM now, HeapLowest the least since boot, HeapLargest the biggest block (a TLS handshake needs
/// about 40 KB).
/// </summary>
public sealed record ScreenStateView(
    DateTimeOffset At, string? Channel, string Path, int? Rssi, string? Ssid, long UptimeSec, string? Reset,
    string? Sd, double? SdGb, int? Heap, int? HeapLowest, int? HeapLargest, int? Psram,
    string? Bssid = null, int? WifiChannel = null, int? FetchFails = null, string? FetchErr = null);

/// <summary>A screen waiting to be approved, found by the code it shows. <c>Known</c>: a screen already in the fleet (same MAC).</summary>
public sealed record PendingDeviceView(string UserCode, string Mac, string? Firmware, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, DeviceView? Known);

public sealed record ApproveDeviceRequest(string UserCode, string Name, Guid? StationId);
public sealed record UserCodeRequest(string UserCode);
public sealed record UpdateDeviceRequest(Guid DeviceId, string Name, Guid? StationId);
public sealed record DeviceIdRequest(Guid DeviceId);
public sealed record FleetView(IReadOnlyList<DeviceView> Devices, IReadOnlyList<StationView> Stations);

/// <summary>
/// The firmware the server hands out. Stable, Beta: the newest of each on GitHub. Hold: the version every screen is kept on,
/// if any. Releases: GitHub's list, Ready once the server holds the image. ServiceLive: no update goes out unless asked for.
/// </summary>
public sealed record FirmwareView(string? Stable, string? Beta, string? Hold, IReadOnlyList<ReleaseView> Releases,
    DateTimeOffset? CheckedAt, string? Problem, bool ServiceLive);

public sealed record ReleaseView(string Version, bool Prerelease, DateTimeOffset PublishedAt, bool Ready);

/// <summary>Version null: release the hold.</summary>
public sealed record HoldRequest(string? Version);

// --- Live ---------------------------------------------------------------------------------------------------------------

/// <summary>
/// The service on show and how far through it the desk is (the same progress the screens show), for the Live page. Error:
/// why there is no service (Elvanto unreachable, nothing planned), with the last good copy still in Service when there is one.
/// </summary>
public sealed record LiveView(LiveService? Service, string? Error, DateTimeOffset? Fetched, int ScreensOnline, int Screens,
    IReadOnlyList<OfflineScreen> Offline, IReadOnlyList<StationView> Stations);

/// <summary>An approved screen that isn't connected: never seen (LastSeenAt null) or gone quiet.</summary>
public sealed record OfflineScreen(string Name, DateTimeOffset? LastSeenAt);

public sealed record LiveService(string Id, string Name, DateTimeOffset Start, string? DoneThrough, IReadOnlyList<LiveItem> Items);

/// <summary>A run sheet item. When: before | during | after. Song: the verses or arrangement line under a song.</summary>
public sealed record LiveItem(string Id, bool Heading, string When, string Title, string Song, string Notes, int DurationSec, DateTimeOffset Start);

// --- Connecting an app (an MCP client such as Claude) to act as you: the /connect page ------------------------------------

/// <summary>The app's sign-in request, as the server sealed it into the /connect page's address.</summary>
public sealed record ConnectRequest(string Request);

/// <summary>What the /connect page asks you about: the app's own name for itself, and where it sends you back to.</summary>
public sealed record ConnectView(string ClientName, string ReturnsTo, bool OnThisComputer);

/// <summary>Where the browser goes next: back to the app, with its code (or the refusal).</summary>
public sealed record ConnectAnswer(string Redirect);

/// <summary>An app connected as you.</summary>
public sealed record ConnectionView(Guid Id, string ClientName, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

public sealed record ConnectionIdRequest(Guid Id);

// --- Checklists (docs/desk.md, "Checklists") --------------------------------------------------------------------------

/// <summary>A task's phase: before the service (setup) or after it (pack-down).</summary>
public static class TaskPhases
{
    public const string Before = "before";
    public const string After = "after";
    public static readonly string[] All = [Before, After];
}

/// <summary>
/// One task, in a template or resolved for a service. <c>DueMinutes</c>: due this many minutes after the start (negative:
/// before it, -30 is "by T-30"); <c>Due</c> the time itself, for a service. <c>Extra</c>: added for one service only.
/// <c>Skipped</c>: a template task turned off for this service (only in the services page's view). <c>State</c>: open, done or
/// checked (done and checked by the Director); <c>ReopenedBy</c>: the Director sent it back.
/// </summary>
public sealed record TaskView(
    Guid Id, Guid StationId, string Phase, int Order, string Title, string? Hint, string? Guide, int? DueMinutes, bool NeedsCheck,
    bool Extra = false, bool Skipped = false, string State = "open", DateTimeOffset? Due = null,
    DateTimeOffset? DoneAt = null, string? DoneBy = null, DateTimeOffset? CheckedAt = null, string? CheckedBy = null, string? ReopenedBy = null,
    Guid? GuidePageId = null, IReadOnlyList<TaskView>? Subtasks = null, Guid? ParentId = null);

public static class TaskStates
{
    public const string Open = "open";
    public const string Done = "done";
    public const string Checked = "checked";
}

/// <summary>A station's tasks for a service. <c>Who</c>: who Elvanto has rostered on the position named like the station ("" if nobody).</summary>
public sealed record StationChecklist(Guid StationId, string Name, string Colour, StationKind Kind, IReadOnlyList<TaskView> Tasks, string Who = "");

/// <summary>A service's checklists: its type's template with that service's changes, and the ticks so far.</summary>
public sealed record ChecklistView(
    string ServiceId, string ServiceName, DateTimeOffset Start, string? TypeId, string? TypeName,
    IReadOnlyList<StationChecklist> Stations, IReadOnlyList<TaskView> ToCheck);

public sealed record ServiceTypeView(string Id, string Name, IReadOnlyList<TaskView> Tasks);

public sealed record TemplatesView(IReadOnlyList<ServiceTypeView> Types, IReadOnlyList<StationView> Stations);

public sealed record UpcomingServiceView(string Id, string Name, DateTimeOffset Start, string? TypeId, string? TypeName, int Extras, int Skipped);

/// <summary>
/// A new task (no Id) or a change to one. A template's task names its ServiceTypeId; one service's extra its ServiceId.
/// A new sub-task names its ParentId instead: it takes the parent's template or service, station and phase.
/// </summary>
public sealed record TaskRequest(
    Guid? Id, string? ServiceTypeId, string? ServiceId, Guid StationId, string Phase, string Title, string? Hint, string? Guide,
    int? DueMinutes, bool NeedsCheck, Guid? GuidePageId = null, Guid? ParentId = null);

public sealed record TaskIdRequest(Guid Id);

/// <summary>A template's task, with its sub-tasks, copied to the end of other service types' templates.</summary>
public sealed record CopyTaskRequest(Guid Id, IReadOnlyList<string> ServiceTypeIds);

/// <summary>Tasks in their new order (one station's, one phase's).</summary>
public sealed record ReorderRequest(IReadOnlyList<Guid> Ids);

public sealed record SkipRequest(string ServiceId, Guid TaskId, bool Skip);

public sealed record TickRequest(string ServiceId, Guid TaskId, bool Done);

/// <summary>The Director's answer to a done task that needs checking: checked, or reopened (sent back to the station).</summary>
public sealed record CheckRequest(string ServiceId, Guid TaskId, bool Reopen);

// --- Wiki ----------------------------------------------------------------------------------------------------------------

/// <summary>A wiki page in the list. DeskLink: it may be opened from the desk (a screen's QR code, no sign-in).</summary>
public sealed record WikiPageSummary(Guid Id, string Slug, string Title, bool DeskLink, DateTimeOffset UpdatedAt, string UpdatedBy, string Section = "");

/// <summary>A wiki page: its Markdown, and that rendered as (safe) HTML.</summary>
public sealed record WikiPageView(Guid Id, string Slug, string Title, string Body, string Html, bool DeskLink, DateTimeOffset UpdatedAt, string UpdatedBy, string Section = "");

/// <summary>
/// A new page (no Id) or a change to one. BaseUpdatedAt: the UpdatedAt the editor started from; if the page has changed
/// since, the save is refused (409) rather than overwriting someone else's edit.
/// </summary>
public sealed record WikiPageRequest(Guid? Id, string Slug, string Title, string Body, bool DeskLink, DateTimeOffset? BaseUpdatedAt = null, string? Section = null);

public sealed record WikiRevisionView(Guid Id, string Title, DateTimeOffset At, string By, string? Body = null);

public sealed record WikiPreviewRequest(string Body, string? Slug = null);

/// <summary>An uploaded picture: its address, and the Markdown that shows it.</summary>
public sealed record WikiFileView(Guid Id, string Url, string Markdown);

public sealed record WikiPreviewView(string Html);

// --- Roster (docs/desk.md, "Roster planner") ----------------------------------------------------------------------------

/// <summary>Where a name on the roster stands against Elvanto, which can't be written to: the plan is entered there by hand.</summary>
public static class RosterStates
{
    /// <summary>Rostered in Elvanto (planned here or not).</summary>
    public const string Elvanto = "elvanto";

    /// <summary>Planned here; Elvanto has the service, but not this person on it yet.</summary>
    public const string ToEnter = "to-enter";

    /// <summary>Planned here; Elvanto has no such service yet.</summary>
    public const string Planned = "planned";
}

/// <summary>A column of the month: a position name ("Mixer", "Mixer - Trainee"), in its station's glass if it has one.</summary>
public sealed record RosterColumn(string Name, string? Colour, bool Core);

/// <summary>Someone on a cell. <c>Warn</c>: why they shouldn't be ("Away: Camping", "On hold"), as the plan stands now.</summary>
/// <remarks><c>Warn</c>: they can't be on it (away, a hard rule), so it isn't to enter. <c>Flag</c>: worth a look, but it stands
/// ("Not marked advanced on Mixer", on a service marked advanced).</remarks>
public sealed record RosterName(string PersonId, string Name, string State, bool Auto = false, string? Warn = null, string? Flag = null);

/// <summary>
/// One position of one service. <c>PositionId</c> null: the service has no such position. <c>Core</c>: filled at most
/// services, so auto-fill fills it. <c>Planned</c>: who was planned, when Elvanto has someone else. <c>Nobody</c>: left
/// empty on purpose.
/// </summary>
public sealed record RosterCell(string Column, string? PositionId, bool Core, IReadOnlyList<RosterName> People, string? Planned = null, bool Nobody = false);

/// <summary>
/// A service in the month. <c>Key</c>: the plan's slot. <c>ServiceId</c>: Elvanto's, once it has the service.
/// <c>Expected</c>: not in Elvanto yet, expected from its type's weekly pattern; <c>Skipped</c>: marked as no service.
/// </summary>
/// <remarks><c>Advanced</c>: marked as needing advanced operators (a high-stress service): no one in training, and advanced
/// people where auto-fill can.</remarks>
public sealed record RosterRow(string Key, DateOnly Date, DateTimeOffset Start, string Name, string Team, string? ServiceId,
    bool Past, bool Expected, bool Skipped, IReadOnlyList<RosterCell> Cells, bool Advanced = false);

public sealed record RosterAwayView(Guid Id, string PersonId, string Name, DateOnly From, DateOnly To, string? Note);

/// <summary>
/// Someone on the team: their services and days on the desk this month, the nearest before and after, their positions in
/// Elvanto, and the planner's limits (<c>MaxPerMonth</c>: days).
/// </summary>
/// <remarks><see cref="Positions"/> are the ones they do, by name; <see cref="PositionsSet"/> is false while those are
/// still Elvanto's, before a planner has set them.</remarks>
public sealed record RosterPersonView(string PersonId, string Name, int ThisMonth, int Days, DateOnly? Last, DateOnly? Next,
    IReadOnlyList<string> Positions, int? MaxPerMonth, bool OnHold, IReadOnlyList<RosterAwayView> Away,
    IReadOnlyList<RosterRuleView>? Rules = null, bool PositionsSet = false, IReadOnlyList<string>? Advanced = null);

/// <summary>The positions someone does, by name (<see cref="RosterMonthView.Roles"/>); null goes back to Elvanto's.</summary>
public sealed record RosterPositionsRequest(string PersonId, IReadOnlyList<string>? Positions);

/// <summary>
/// The kinds of a planner's rule about someone. Arg, by kind: a position's name ("Mixer"), a team's ("Sunday PM"),
/// another person's Elvanto id, a week of the month ("1" to "5": the first to fifth Sunday, or whatever day the
/// service is), or a number. Hard rules are never broken; the rest are weighed.
/// </summary>
public static class RosterRuleKinds
{
    public const string AvoidPosition = "avoid-position";
    public const string PreferPosition = "prefer-position";
    public const string AvoidTeam = "avoid-team";
    public const string PreferTeam = "prefer-team";
    /// <summary>Not on the same day as another person.</summary>
    public const string NotWith = "not-with";
    /// <summary>On the same days as another person where it can be (a family, a lift).</summary>
    public const string With = "with";
    public const string AvoidWeek = "avoid-week";
    /// <summary>About this many days (or services) a month.</summary>
    public const string PerMonth = "per-month";
    /// <summary>At least this many weeks between turns.</summary>
    public const string Gap = "gap";
    /// <summary>On this position at every service they're free for ("Director whenever I can").</summary>
    public const string RegularPosition = "regular-position";
    /// <summary>On the desk every time they're free: no spreading their turns out.</summary>
    public const string EveryTime = "every-time";

    public static readonly string[] All = [AvoidPosition, PreferPosition, AvoidTeam, PreferTeam, NotWith, With, AvoidWeek, PerMonth, Gap, RegularPosition, EveryTime];

    /// <summary>Kinds that are only ever weighed, never hard.</summary>
    public static readonly string[] SoftOnly = [PreferPosition, PreferTeam, With, PerMonth];
}

/// <summary>A rule, with what it says in words ("Never Mixer", "Would rather not do Sunday PM").</summary>
public sealed record RosterRuleView(Guid Id, string PersonId, string Name, string Kind, string Arg, string? ArgName, bool Hard,
    string Text, string? Note, string Source);

public sealed record RosterRuleRequest(string PersonId, string Kind, string Arg, bool Hard, string? Note = null);

public sealed record RosterRuleIdRequest(Guid Id);

/// <summary>
/// Why a planner replaced an auto-fill pick (the old person with the new): each becomes a rule, an away day, or a lesson
/// for the planner's weights. <c>Other</c>: the other person, for NotWith and With.
/// </summary>
public static class RosterWhy
{
    /// <summary>The old person is away that day: recorded as away.</summary>
    public const string Away = "away";
    /// <summary>The old person doesn't do this position: a hard rule.</summary>
    public const string NotPosition = "not-position";
    /// <summary>The old person would rather not do this team's services: a weighed rule.</summary>
    public const string NotTeam = "not-team";
    /// <summary>The old person and Other shouldn't be on the same day: a weighed rule.</summary>
    public const string NotWith = "not-with";
    /// <summary>The new person likes this position: a weighed rule.</summary>
    public const string Prefers = "prefers";
    /// <summary>The new person serves with Other (a family): a weighed rule.</summary>
    public const string With = "with";
    /// <summary>Turns should be spread out more: a lesson for the weights.</summary>
    public const string Spread = "spread";
    /// <summary>The new person is just a better fit: a lesson for the weights.</summary>
    public const string Fit = "fit";
    /// <summary>Just this once: nothing to learn.</summary>
    public const string Once = "once";

    public static readonly string[] All = [Away, NotPosition, NotTeam, NotWith, Prefers, With, Spread, Fit, Once];
}

/// <summary>One thing the planner weighs, its starting weight and the weight it has learned from lessons.</summary>
public sealed record RosterWeightView(string Name, string Label, double Default, double Learned);

public sealed record RosterLessonView(Guid Id, DateOnly Date, string Position, string From, string To, string Why, string By, DateTimeOffset At);

/// <summary>How the planner weighs people now: its weights, and the lessons they were learned from (newest first).</summary>
public sealed record RosterLearningView(IReadOnlyList<RosterWeightView> Weights, IReadOnlyList<RosterLessonView> Lessons, int Rules);

public sealed record RosterLessonIdRequest(Guid Id);

/// <summary>
/// A planned person to enter on a position in Elvanto. <c>Position</c>: "Sunday AM Mixer", to read; <c>Department</c>,
/// <c>Team</c> and <c>PositionName</c>: Elvanto's own names, to find it there. <c>Warn</c>: why not to enter it after all
/// (they're away that day, or on hold).
/// </summary>
public sealed record RosterEntryLine(string Position, string Person, string Department = "", string Team = "", string PositionName = "",
    string PersonId = "", string? Warn = null, bool NotInElvanto = false);

/// <summary>A service Elvanto has, with the planned people still to be entered on it there.</summary>
public sealed record RosterEnterGroup(string ServiceId, string Name, DateTimeOffset Start, IReadOnlyList<RosterEntryLine> Lines, bool NoPositions = false);

// --- Services added to the roster (docs/desk.md, "Added services"): Elvanto's, which the desk isn't rostered on there.

/// <summary>What's added: a service type (every service of it Elvanto has) or one service.</summary>
public static class RosterAddKinds
{
    public const string Type = "type";
    public const string Service = "service";
}

/// <summary>A type or service added to the roster, on <c>Team</c>'s positions. <c>Next</c>: its next service Elvanto has.</summary>
public sealed record RosterAddedView(string Kind, string ElvantoId, string Name, string Team, DateTimeOffset? Next, string By);

/// <summary>A service type Elvanto has that isn't on the roster: its usual day and time, and services coming.</summary>
public sealed record RosterTypeChoice(string TypeId, string Name, string? Usual, int Coming, DateTimeOffset? Next);

public sealed record RosterServiceChoice(string ServiceId, string Name, DateTimeOffset Start, string? Type);

public sealed record RosterServicesView(string Department, IReadOnlyList<string> Teams, IReadOnlyList<RosterAddedView> Added,
    IReadOnlyList<RosterTypeChoice> Types, IReadOnlyList<RosterServiceChoice> Services);

/// <summary>Adds (on <c>Team</c>, which must be one of the desk's) or takes off a type or one service.</summary>
public sealed record RosterAddRequest(string Kind, string ElvantoId, string? Team, bool Add);

/// <summary>A planned position where Elvanto already has someone else: Elvanto's stands; changing it is a person's call.</summary>
public sealed record RosterConflict(string ServiceId, string Name, DateTimeOffset Start, string Position, string InElvanto, string Planned);

/// <summary>A coming service planned here that Elvanto doesn't have yet: its lines can be entered once it does.</summary>
public sealed record RosterAwaiting(DateOnly Date, DateTimeOffset Start, string Name, string Team, int Planned);

/// <summary>
/// Everything to hand to whoever enters the plan in Elvanto (a person, or Claude in Chrome): the lines to enter, the
/// positions where Elvanto differs, the planned services Elvanto lacks, and all of it as a brief in plain text.
/// </summary>
public sealed record RosterHandoff(string Text, IReadOnlyList<RosterEnterGroup> ToEnter, IReadOnlyList<RosterConflict> Conflicts,
    IReadOnlyList<RosterAwaiting> Awaiting, DateTimeOffset Fetched);

/// <summary>
/// The roster for a month ("2027-01"). <c>Problem</c>: Elvanto couldn't be read (the rest is empty) or has no desk
/// department. <c>Gaps</c>: core positions of coming services with nobody. <c>ElvantoUntil</c>: its last desk service.
/// <c>ToEnter</c>: every coming service's, not just this month's. <c>SameDayCrews</c>: the team mostly does every service of
/// a day, so the planner counts days, not services (Rosters/RosterPlan.cs).
/// </summary>
public sealed record RosterMonthView(string Month, string Department, DateTimeOffset? Fetched, string? Problem,
    IReadOnlyList<RosterColumn> Columns, IReadOnlyList<RosterRow> Rows, IReadOnlyList<RosterPersonView> People,
    IReadOnlyList<RosterEnterGroup> ToEnter, int Gaps, DateOnly? ElvantoUntil, string? EarliestMonth = null, bool SameDayCrews = false,
    IReadOnlyList<string>? Teams = null, IReadOnlyList<string>? PositionNames = null, IReadOnlyList<string>? Roles = null);

/// <summary>Who could fill a cell, best first. <c>Blocked</c>: why they can't (away, on hold, already on this service).</summary>
public sealed record RosterCandidate(string PersonId, string Name, string? Blocked, IReadOnlyList<string> Notes, bool InTeam);

/// <summary>PersonId null: clear the cell (auto-fill may fill it); "": nobody, on purpose.</summary>
/// <summary>PersonId: null clears, "" is nobody on purpose. Why (RosterWhy) and Other: when it replaces an auto-fill pick.</summary>
public sealed record RosterPickRequest(string Key, string PositionId, string? PersonId, string? Why = null, string? Other = null);

/// <summary>What a pick's reason became, in words ("Rule: Ann would rather not do Sunday PM"), if anything.</summary>
public sealed record RosterPickResult(string? Learned);

/// <summary>Months: how many months from Month to fill (1 to 6).</summary>
public sealed record RosterFillRequest(string Month, bool Redo, int Months = 1);

public sealed record RosterFillResult(int Filled, int Left);

public sealed record RosterSkipRequest(string Key, bool Skip);

/// <summary>Marks a service (its slot key) as needing advanced operators, or not.</summary>
public sealed record RosterAdvancedRequest(string Key, bool Advanced);

/// <summary>Marks someone as an advanced operator on a position ("Mixer"), or not.</summary>
public sealed record RosterPersonAdvancedRequest(string PersonId, string Position, bool Advanced);

public sealed record RosterAwayRequest(string PersonId, DateOnly From, DateOnly To, string? Note);

public sealed record RosterAwayIdRequest(Guid Id);

public sealed record RosterPersonRequest(string PersonId, int? MaxPerMonth, bool OnHold);

// --- Training ---------------------------------------------------------------------------------------------------------------

/// <summary>
/// How far someone is in training on a station: they watch beside a trained person, then run it while one oversees (both
/// in Elvanto's "- Trainee" position), then go on alone with a director on. Trained: the position is theirs, and the
/// training record goes.
/// </summary>
public static class RosterStages
{
    public const string Watching = "watching";
    public const string Running = "running";
    public const string Solo = "solo";
    /// <summary>As a request only: training's done, and the position is added to theirs.</summary>
    public const string Trained = "trained";
    /// <summary>As a request only: training stops, without the position.</summary>
    public const string Stop = "stop";

    public static readonly string[] Training = [Watching, Running, Solo];

    public static string Label(string stage) => stage switch
    {
        Watching => "Watching", Running => "Running it, overseen", Solo => "On their own, director on",
        Trained => "Trained", _ => stage,
    };
}

/// <summary>How a training turn went, from the mentor, the director or a planner.</summary>
public static class RosterVerdicts
{
    public const string MoreTime = "more-time";
    public const string GettingThere = "getting-there";
    public const string Ready = "ready";

    public static readonly string[] All = [MoreTime, GettingThere, Ready];

    public static string Label(string verdict) => verdict switch
    {
        MoreTime => "Needs more time", GettingThere => "Getting there", Ready => "Ready for the next step", _ => verdict,
    };
}

/// <summary>Who gave a check-in.</summary>
public static class RosterCheckInRoles
{
    public const string Mentor = "mentor";
    public const string Director = "director";
    public const string Planner = "planner";

    public static readonly string[] All = [Mentor, Director, Planner];
}

/// <summary>A turn a trainee had, or has coming: a "- Trainee" seat beside someone trained, or the position itself.</summary>
public sealed record RosterTrainingTurn(DateOnly Date, string Service, string Position, string? Mentor, bool Solo, bool Planned, bool Upcoming);

public sealed record RosterCheckInView(Guid Id, DateOnly Date, string Verdict, string? Note, string By, string Role, string Source,
    DateTimeOffset At);

/// <summary>
/// Someone in training on a station: their stage, pace (turns a month auto-fill aims for), turns so far and coming, the
/// check-ins, and anything to look at ("No turn in 6 weeks", "3 'ready' since they started running").
/// </summary>
public sealed record RosterTraineeView(Guid Id, string PersonId, string Name, string Position, string Stage, int PerMonth,
    DateOnly Started, DateOnly StageSince, string? Note, IReadOnlyList<RosterTrainingTurn> Turns, IReadOnlyList<RosterCheckInView> CheckIns,
    IReadOnlyList<string> Flags, bool ReadyToMove);

/// <summary>Someone Elvanto has had in a "- Trainee" position lately, who isn't in training here or trained on it.</summary>
public sealed record RosterTrainingSuggestion(string PersonId, string Name, string Position, int Turns, DateOnly Last);

/// <summary>Training, for the Training page: who's in it, who might be, and the stations ("Mixer") and the department.</summary>
/// <remarks><see cref="NoSeat"/>: a station's teams with no "- Trainee" position in Elvanto, where a trainee can't be put.</remarks>
public sealed record RosterTrainingOverview(IReadOnlyList<RosterTraineeView> Trainees, IReadOnlyList<RosterTrainingSuggestion> Suggestions,
    IReadOnlyList<string> Positions, IReadOnlyList<RosterPersonRef> People, IReadOnlyDictionary<string, IReadOnlyList<string>> NoSeat);

public sealed record RosterPersonRef(string PersonId, string Name);

public sealed record RosterCheckInIdRequest(Guid Id);

/// <summary>Starts, moves on or ends someone's training on a station (Stage: one of <see cref="RosterStages"/>).</summary>
public sealed record RosterTrainingRequest(string PersonId, string Position, string Stage, int? PerMonth = null, string? Note = null);

/// <summary>How a trainee went: on a service (Date, default the latest they were on), from a role.</summary>
public sealed record RosterCheckInRequest(string PersonId, string Position, string Verdict, string Role, string? Note = null, DateOnly? Date = null);

// --- Songs -----------------------------------------------------------------------------------------------------------------

/// <summary>
/// The song library: the songs matching a search (all of them for none), name matches first. <see cref="Libraries"/> are the
/// libraries the library holds songs from, for the filter; <see cref="CopiedAt"/> when ProPresenter was last read in full.
/// </summary>
public sealed record SongListView(IReadOnlyList<SongSummary> Songs, IReadOnlyList<string> Libraries, int Total, DateTimeOffset? CopiedAt);

/// <summary>A song in the list. <see cref="Preview"/>: the line its search matched, or its first line.</summary>
public sealed record SongSummary(Guid Id, string Name, string Library, string? Preview);

/// <summary>
/// One song's words. <see cref="Groups"/> each verse or chorus once, in ProPresenter's order; <see cref="Arrangements"/> the named
/// orders it is sung in; <see cref="DefaultArrangement"/> the one ProPresenter plays (null: none chosen there).
/// </summary>
public sealed record SongView(Guid Id, string Name, string Library, IReadOnlyList<SongGroupView> Groups,
    IReadOnlyList<SongArrangementView> Arrangements, string? DefaultArrangement, DateTimeOffset UpdatedAt, bool Removed);

/// <summary>A verse, chorus or bridge: ProPresenter's group, its colour there (#RRGGBB or null) and each slide's words.</summary>
public sealed record SongGroupView(string Uuid, string Name, string? Colour, IReadOnlyList<string> Slides);

/// <summary>An order to sing the groups in: a chorus sung three times is in <see cref="Groups"/> three times.</summary>
public sealed record SongArrangementView(string Uuid, string Name, IReadOnlyList<string> Groups);

/// <summary>
/// Where ProPresenter is, which of its libraries are copied, and how the last copy went. <see cref="Version"/> is null when
/// ProPresenter didn't answer just now; <see cref="Libraries"/> are then only the chosen ones, and otherwise ProPresenter's own as it lists them, plus any chosen one it no longer lists.
/// </summary>
public sealed record SongSettingsView(string Host, int Port, string? Version, IReadOnlyList<SongLibraryView> Libraries,
    IReadOnlyList<string> Chosen, SongCopyStatus Status);

/// <summary>
/// A ProPresenter library, and how many of its songs the song library holds now. <see cref="Missing"/>: chosen, but ProPresenter
/// no longer lists it. Known by its name: ProPresenter 21 gives its libraries new uuids every time it starts.
/// </summary>
public sealed record SongLibraryView(string Name, int Songs, bool Missing = false);

/// <summary>
/// The copy: running (with <see cref="Done"/> of <see cref="Total"/> presentations read), or how the last one went. A failed
/// copy changes nothing, and <see cref="Problem"/> says why. <see cref="Waiting"/>: it wasn't saved because it would remove
/// most of a chosen library's songs, and copying with <see cref="SongCopyRequest.Force"/> saves it.
/// </summary>
public sealed record SongCopyStatus(bool Running, int Done, int Total, DateTimeOffset? LastAt, DateTimeOffset? LastTriedAt, string? Problem,
    int Songs, int Added, int Changed, int Removed, bool Waiting = false);

/// <summary>Saves where ProPresenter is and which libraries (by name) are copied; a change starts a copy.</summary>
public sealed record SongSettingsRequest(string Host, int Port, IReadOnlyList<string> Libraries);

/// <summary>Copy the songs again now. <see cref="Force"/>: save the copy even if it removes most of a library's songs.</summary>
public sealed record SongCopyRequest(bool Force = false);

// --- Spectrum --------------------------------------------------------------------------------------------------------------

/// <summary>
/// The RF Explorer (docs/spectrum.md). <see cref="SetUp"/>: the server knows where its bridge is (RF_EXPLORER). <see cref="Connected"/>:
/// it is sending sweeps now; otherwise <see cref="Problem"/> says why not. <see cref="Range"/>: what it sweeps, once it has said.
/// </summary>
public sealed record SpectrumStatus(bool SetUp, bool Connected, string? Problem, string? Model, string? Firmware, SpectrumRange? Range);

/// <summary>
/// What the RF Explorer sweeps: <see cref="Points"/> readings from <see cref="StartHz"/>, <see cref="StepHz"/> apart, and the
/// limits of the range it can be given (<see cref="MinKHz"/> to <see cref="MaxKHz"/>, at most <see cref="MaxSpanKHz"/> wide).
/// <see cref="RbwKHz"/>: its resolution bandwidth. <see cref="TopDbm"/> and <see cref="BottomDbm"/>: the amplitude scale on its own screen.
/// </summary>
public sealed record SpectrumRange(long StartHz, long StepHz, int Points, long MinKHz, long MaxKHz, long MaxSpanKHz, int RbwKHz,
    int TopDbm, int BottomDbm)
{
    public long StopHz => StartHz + StepHz * Math.Max(0, Points - 1);
}

/// <summary>Sweep from <see cref="StartKHz"/> to <see cref="StopKHz"/>.</summary>
public sealed record SpectrumTuneRequest(long StartKHz, long StopKHz);

/// <summary>A wireless mic's channel, marked on the spectrum by its name at its frequency.</summary>
public sealed record MicChannelView(Guid Id, string Name, long FrequencyKHz);

/// <summary>Adds a mic's channel, or changes one.</summary>
public sealed record MicChannelRequest(string Name, long FrequencyKHz);
