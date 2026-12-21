using GSBC.ElvantoDisplay.Contracts;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace GSBC.ElvantoDisplay.Server.Data;

/// <summary>Someone who can sign in to the web UI: a name and their passkeys. No password and no email.</summary>
public sealed class Person : IdentityUser<Guid>
{
    /// <summary>Shown in the web UI and on their passkey prompts.</summary>
    public string DisplayName { get; set; } = "";

    public DateTimeOffset JoinedAt { get; set; }

    public List<PersonRole> Roles { get; set; } = [];
}

/// <summary>A named set of permissions (<see cref="Permissions"/>). Admin is built in: made at start, and always holds every one.</summary>
public sealed class Role
{
    /// <summary>The built-in Admin role's id: seeded, never deleted, never edited.</summary>
    public static readonly Guid AdminId = new("6d2b7f0e-0b9c-4a52-9f53-3d7a3e1c0a01");

    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public List<string> Permissions { get; set; } = [];
}

public sealed class PersonRole
{
    public Guid PersonId { get; set; }

    public Guid RoleId { get; set; }

    public Role Role { get; set; } = null!;
}

/// <summary>
/// A one-time link to register a passkey: the first admin's (printed in the server log) or an invitation from someone with
/// <see cref="Permissions.People"/>. Only the token's hash is stored, so the database alone cannot be used to sign up.
/// </summary>
public sealed class Invitation
{
    public Guid Id { get; set; }

    /// <summary>SHA-256 of the link's token, as lower-case hex.</summary>
    public string TokenHash { get; set; } = "";

    /// <summary>The name the inviter gave; null lets the person write their own.</summary>
    public string? ForName { get; set; }

    /// <summary>The role the new person gets.</summary>
    public Guid RoleId { get; set; }

    /// <summary>Who sent it; null for a setup link from the log.</summary>
    public Guid? InvitedBy { get; set; }

    /// <summary>The person id the passkey is being made for: fixed when the browser asks for creation options.</summary>
    public Guid PersonId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>Where a screen sits at the desk. Stations are data: another ministry can become one without a release.</summary>
public sealed class Station
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public StationKind Kind { get; set; }

    public int Order { get; set; }

    /// <summary>Its glass colour, "#rrggbb": owned at full strength wherever the station appears, in the web UI and on the screens.</summary>
    public string Colour { get; set; } = "#a9a59b";
}

/// <summary>
/// An approved screen. It holds a token (only its hash is stored here) that it sends as <c>Authorization: Bearer</c>. The
/// token never expires: it must never run out during a service. Revoking clears it; approving the same screen again (same
/// MAC) reuses this record with a new token.
/// </summary>
public sealed class Device
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>The screen's WiFi MAC, upper-case with colons: how a re-enrolling screen is recognised.</summary>
    public string Mac { get; set; } = "";

    /// <summary>Null: schedule only (run sheet, roster, printing).</summary>
    public Guid? StationId { get; set; }

    public string? Firmware { get; set; }

    /// <summary>SHA-256 of its token, lower-case hex; null once revoked, or while an approval waits to be collected.</summary>
    public string? TokenHash { get; set; }

    public DateTimeOffset ApprovedAt { get; set; }

    public Guid? ApprovedBy { get; set; }

    public DateTimeOffset? LastSeenAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>Its last report about itself (<c>POST /device/state</c>); null until it sends one. Stored as JSON.</summary>
    public ScreenState? State { get; set; }

    /// <summary>Which releases it installs (stable, beta, off), as set from the fleet page; null: whatever the screen has set itself.</summary>
    public string? Channel { get; set; }

    /// <summary>
    /// The service (Elvanto id) its Director choice is for, made on the screen: <see cref="Directing"/> says whether it shows
    /// the Director's overview for that service instead of its own station. Another service goes by the roster again
    /// (Checklists/ScreenChecklists.cs, <c>RoleAsync</c>).
    /// </summary>
    public string? DirectorService { get; set; }

    public bool Directing { get; set; }
}

/// <summary>
/// Something asked of a screen from the fleet page (identify, restart, set its channel, update now), sent down its event
/// stream and acknowledged by it (<c>POST /device/ack</c>). Unacknowledged ones are sent again (a reconnect, or a minute
/// on) until they expire: a restart asked for while a screen is off must not happen hours later.
/// </summary>
public sealed class DeviceCommand
{
    public Guid Id { get; set; }

    public Guid DeviceId { get; set; }

    /// <summary>One of <see cref="Contracts.ScreenCommands"/>.</summary>
    public string Kind { get; set; } = "";

    public string? Arg { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public Guid? CreatedBy { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When it last went down the screen's event stream.</summary>
    public DateTimeOffset? SentAt { get; set; }

    /// <summary>When the screen acknowledged it, with <see cref="Ok"/> and its words in <see cref="Result"/>.</summary>
    public DateTimeOffset? DoneAt { get; set; }

    public bool? Ok { get; set; }

    public string? Result { get; set; }
}

/// <summary>A screen's report about itself, as <see cref="Contracts.ScreenStateView"/> describes it.</summary>
public sealed class ScreenState
{
    public DateTimeOffset At { get; set; }
    public string? Channel { get; set; }
    public string Path { get; set; } = "";
    public int? Rssi { get; set; }
    public string? Ssid { get; set; }
    /// <summary>The access point it joined ("aa:bb:cc:dd:ee:ff"): a network can have several.</summary>
    public string? Bssid { get; set; }
    public int? WifiChannel { get; set; }
    /// <summary>Run sheet fetches that failed since it started, and the last one's reason.</summary>
    public int? FetchFails { get; set; }
    public string? FetchErr { get; set; }
    public long UptimeSec { get; set; }
    public string? Reset { get; set; }
    public string? Sd { get; set; }
    public double? SdGb { get; set; }
    public int? Heap { get; set; }
    public int? HeapLowest { get; set; }
    public int? HeapLargest { get; set; }
    public int? Psram { get; set; }
}

/// <summary>
/// A firmware release the server can hand to screens (Firmware/FirmwareReleases.cs): read from GitHub, checked against
/// GitHub's digest, served at <c>/firmware/&lt;sha256&gt;.bin</c>. Only the ones some screen may want are kept: the latest
/// stable, the newest beta and the version the fleet is held on.
/// </summary>
public sealed class FirmwareImage
{
    /// <summary>"1.2.3" or "1.3.0-beta.41", without the tag's v.</summary>
    public string Version { get; set; } = "";

    public bool Prerelease { get; set; }

    public DateTimeOffset PublishedAt { get; set; }

    /// <summary>SHA-256 of <see cref="Bytes"/>, lower-case hex: the file's name, and what the screen checks before installing.</summary>
    public string Sha256 { get; set; } = "";

    public byte[] Bytes { get; set; } = [];

    public DateTimeOffset FetchedAt { get; set; }
}

/// <summary>The fleet's settings: one row.</summary>
public sealed class FleetSettings
{
    public const int Only = 1;

    public int Id { get; set; } = Only;

    /// <summary>Every screen (bar those with updates off) installs this version and nothing else; null: each follows its channel.</summary>
    public string? HoldVersion { get; set; }
}

/// <summary>
/// A wireless mic's channel, named and marked on the RF Explorer's spectrum (docs/spectrum.md), so the page can show each
/// mic's level at its own frequency.
/// </summary>
public sealed class MicChannel
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public long FrequencyKHz { get; set; }
}

/// <summary>
/// Where the church's ProPresenter is and which of its libraries the song library copies (Songs/SongCopy.cs): one row. No
/// library is copied until someone chooses it; scripture and sermon notes are libraries too.
/// </summary>
public sealed class SongSettings
{
    public const int Only = 1;

    public int Id { get; set; } = Only;

    public string Host { get; set; } = "192.168.3.221";

    public int Port { get; set; } = 49486;

    /// <summary>ProPresenter's libraries, by name: ProPresenter 21 gives its libraries new uuids every time it starts.</summary>
    public List<string> Libraries { get; set; } = [];

    /// <summary>When ProPresenter was last read in full and the copy saved.</summary>
    public DateTimeOffset? CopiedAt { get; set; }

    /// <summary>When a copy was last tried, and why it failed (null: it didn't).</summary>
    public DateTimeOffset? TriedAt { get; set; }

    public string? Problem { get; set; }
}

/// <summary>
/// A song copied from a ProPresenter presentation. Read only here: ProPresenter is where songs are written. One that leaves
/// ProPresenter, or whose library stops being copied, is marked removed rather than deleted, and comes back as the same row.
/// </summary>
public sealed class Song
{
    public Guid Id { get; set; }

    /// <summary>The presentation's uuid in ProPresenter (kept in its .pro file, so it lasts): unique within its library.</summary>
    public string Uuid { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>The library it is in, by name ("Congregational"): how a library is known, as its uuid doesn't last.</summary>
    public string Library { get; set; } = "";

    /// <summary>The library's uuid when last copied. ProPresenter 21 makes up new ones every time it starts: never match on it.</summary>
    public string LibraryUuid { get; set; } = "";

    /// <summary>Its groups and arrangements, as JSON (Songs/SongCopy.cs, <c>SongContent</c>).</summary>
    public string Content { get; set; } = "";

    /// <summary>SHA-256 of name, library and content: a copy that finds it the same leaves the row alone.</summary>
    public string Hash { get; set; } = "";

    /// <summary>When the current words were first copied (ProPresenter's API doesn't say when they were edited).</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>
/// An app that signs people in to the MCP endpoint (Mcp/OAuth.cs): registered by the app itself (OAuth dynamic client
/// registration), public (no secret: PKCE protects each sign-in), and only ever sent back to an address it registered.
/// </summary>
public sealed class OAuthClient
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public List<string> RedirectUris { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A person's yes to an app: first an authorization code (single use, minutes), then an access token (an hour) and a
/// refresh token (renewed at each use, lapses after <see cref="Accounts.Tokens.Session"/> unused). Only hashes are stored.
/// Removing the person or the grant ends the app's access at once.
/// </summary>
public sealed class OAuthGrant
{
    public Guid Id { get; set; }

    public string ClientId { get; set; } = "";

    public Guid PersonId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public string? CodeHash { get; set; }

    public string? CodeChallenge { get; set; }

    public string RedirectUri { get; set; } = "";

    public DateTimeOffset? CodeExpiresAt { get; set; }

    public string? AccessHash { get; set; }

    public DateTimeOffset? AccessExpiresAt { get; set; }

    public string? RefreshHash { get; set; }

    public DateTimeOffset? RefreshExpiresAt { get; set; }
}

/// <summary>An Elvanto service type as last seen on a service ("Sunday Mornings"): what checklist templates are for.</summary>
public sealed class KnownServiceType
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>
/// A checklist task: in a service type's template (<see cref="ServiceTypeId"/>), or an extra for one service
/// (<see cref="ServiceId"/>, Elvanto's id). Exactly one of the two is set. Title and hint are ASCII: the screens' fonts.
/// </summary>
public sealed class ChecklistTask
{
    public Guid Id { get; set; }

    public string? ServiceTypeId { get; set; }

    public string? ServiceId { get; set; }

    public Guid StationId { get; set; }

    /// <summary><see cref="Contracts.TaskPhases"/>: before or after.</summary>
    public string Phase { get; set; } = Contracts.TaskPhases.Before;

    public int Order { get; set; }

    public string Title { get; set; } = "";

    public string? Hint { get; set; }

    /// <summary>A page to open on a phone (the screen shows it as a QR code): an https address. Or, instead, <see cref="GuidePageId"/>.</summary>
    public string? Guide { get; set; }

    /// <summary>A wiki page as the guide: the screen gets a signed link to it (Wiki/WikiLinks.cs), if it may be opened from the desk.</summary>
    public Guid? GuidePageId { get; set; }

    /// <summary>Minutes after the start it is due by (negative: before it); null: no due time.</summary>
    public int? DueMinutes { get; set; }

    public bool NeedsCheck { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// A sub-task's task ("Check the sermon graphic" under "Set up sermon slides"): one level only. A sub-task is in its
    /// parent's template or service, at its station and phase; the parent is done when every sub-task is. Removed with it.
    /// </summary>
    public Guid? ParentId { get; set; }
}

/// <summary>A wiki page: Markdown, by its address (<c>/wiki/{Slug}</c>).</summary>
public sealed class WikiPage
{
    public Guid Id { get; set; }

    /// <summary>Lower-case letters, digits and hyphens: the page's address.</summary>
    public string Slug { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>The section the wiki's list files it under ("Mixer", "Livestream"); "" for none.</summary>
    public string Section { get; set; } = "";

    /// <summary>Markdown. No raw HTML: it is shown as text.</summary>
    public string Body { get; set; } = "";

    /// <summary>May be opened from the desk: a screen's QR code (a signed link, no sign-in) opens it. Off by default.</summary>
    public bool DeskLink { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// A picture uploaded for the wiki (PNG, JPEG, GIF or WebP; never SVG, which can carry script). Served at
/// /wiki-files/{Id}/{Name} to readers, and to a page opened from the desk only if that page shows it.
/// </summary>
public sealed class WikiFile
{
    /// <summary>Random (not time-ordered), as it appears in pages' Markdown.</summary>
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string ContentType { get; set; } = "";

    public byte[] Bytes { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public string CreatedBy { get; set; } = "";
}

/// <summary>An address a page used to have: links and bookmarks to it still reach the page after it's renamed.</summary>
public sealed class WikiOldSlug
{
    public string Slug { get; set; } = "";

    public Guid PageId { get; set; }
}

/// <summary>A page as it was saved: one for every save, so an edit can be undone.</summary>
public sealed class WikiRevision
{
    public Guid Id { get; set; }

    public Guid PageId { get; set; }

    public string Title { get; set; } = "";

    public string Body { get; set; } = "";

    public DateTimeOffset At { get; set; }

    public string By { get; set; } = "";
}

/// <summary>A server secret by name, made at first use: the key that signs the desk's wiki links ("wiki-links").</summary>
public sealed class SigningKey
{
    public string Name { get; set; } = "";

    public byte[] Key { get; set; } = [];
}

/// <summary>A template task turned off for one service.</summary>
public sealed class ChecklistSkip
{
    public string ServiceId { get; set; } = "";

    public Guid TaskId { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>
/// A task's state for one service: done (by a station, the Director or a person), checked by the Director, or reopened by
/// them (not done, with who sent it back). The title is a copy, so the history reads right after the template changes.
/// </summary>
public sealed class TaskTick
{
    public string ServiceId { get; set; } = "";

    public Guid TaskId { get; set; }

    public string Title { get; set; } = "";

    public Guid StationId { get; set; }

    public DateTimeOffset? DoneAt { get; set; }

    public string? DoneBy { get; set; }

    public DateTimeOffset? CheckedAt { get; set; }

    public string? CheckedBy { get; set; }

    public DateTimeOffset? ReopenedAt { get; set; }

    public string? ReopenedBy { get; set; }
}

/// <summary>
/// The roster planner's choice for one position of one service (docs/desk.md, "Roster planner"), to be entered in Elvanto
/// by hand. <see cref="Slot"/>: the service type's id and the service's local date ("&lt;type id&gt;|2027-01-03"), or, for a
/// service of no weekly type, "svc:&lt;Elvanto service id&gt;|date". Names are copies, so the plan reads right offline.
/// </summary>
public sealed class RosterPick
{
    public string Slot { get; set; } = "";

    /// <summary>Elvanto's position id.</summary>
    public string PositionId { get; set; } = "";

    public DateOnly Date { get; set; }

    /// <summary>Elvanto's person id; "" for nobody on purpose (auto-fill leaves it empty).</summary>
    public string PersonId { get; set; } = "";

    public string PersonName { get; set; } = "";

    /// <summary>Chosen by auto-fill: redoing the fill may change it. One chosen by a person never is.</summary>
    public bool Auto { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string UpdatedBy { get; set; } = "";
}

/// <summary>A week the planner expects a service of a weekly type, but there is none (a holiday): nothing to roster.</summary>
public sealed class RosterSkip
{
    public string Slot { get; set; } = "";

    public DateOnly Date { get; set; }
}

/// <summary>Someone away from one date to another (both included): never rostered then. Elvanto's API doesn't share its own.</summary>
public sealed class RosterAway
{
    public Guid Id { get; set; }

    /// <summary>Elvanto's person id.</summary>
    public string PersonId { get; set; } = "";

    public string PersonName { get; set; } = "";

    public DateOnly From { get; set; }

    public DateOnly To { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string CreatedBy { get; set; } = "";
}

/// <summary>How the planner treats someone: at most so many services a month, or none for now.</summary>
/// <summary>
/// A planner's rule about someone for the roster planner (docs/desk.md, "Roster planner"): what they can't or would rather
/// not do, who they serve with or not, how often. <see cref="Kind"/> is one of <c>RosterRuleKinds</c>; <see cref="Arg"/>
/// is a position or team name, another person's Elvanto id, a week of the month or a number, by kind. Hard: never broken
/// (auto-fill doesn't, and a name that breaks it is flagged); else weighed against everything else.
/// </summary>
public sealed class RosterRule
{
    public Guid Id { get; set; }

    public string PersonId { get; set; } = "";

    public string PersonName { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Arg { get; set; } = "";

    /// <summary>For a rule about another person: their name, as it was.</summary>
    public string? ArgName { get; set; }

    public bool Hard { get; set; }

    public string? Note { get; set; }

    /// <summary>Where it came from: "planner" (set by hand), "swap" (a reason given when changing an auto-fill pick), "mcp".</summary>
    public string Source { get; set; } = "planner";

    public DateTimeOffset CreatedAt { get; set; }

    public string CreatedBy { get; set; } = "";
}

/// <summary>
/// A planner replacing an auto-fill pick, and why: what the planner learns from. <see cref="Suggested"/> and
/// <see cref="Chosen"/> are what the planner weighed for each (feature name to value, as JSON), at the time.
/// </summary>
/// <summary>
/// Someone training on a station (docs/desk.md, "Training"): one per person and station, gone once they're trained (the
/// position is then theirs, in <see cref="RosterPerson.Positions"/>) or stop.
/// </summary>
public sealed class RosterTraining
{
    public Guid Id { get; set; }

    public string PersonId { get; set; } = "";

    public string PersonName { get; set; } = "";

    /// <summary>The station's position, by name, without "- Trainee": "Mixer".</summary>
    public string Position { get; set; } = "";

    /// <summary>One of RosterStages.Training.</summary>
    public string Stage { get; set; } = "";

    /// <summary>About how many turns a month auto-fill gives them; null: two.</summary>
    public int? PerMonth { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    /// <summary>When they reached this stage.</summary>
    public DateTimeOffset StageAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string UpdatedBy { get; set; } = "";
}

/// <summary>How a trainee went on a service: from the mentor's or the director's screen, the web or Claude.</summary>
public sealed class RosterCheckIn
{
    public Guid Id { get; set; }

    public string PersonId { get; set; } = "";

    public string PersonName { get; set; } = "";

    /// <summary>The station's position, by name: "Mixer".</summary>
    public string Position { get; set; } = "";

    /// <summary>Elvanto's service id, when it was for one.</summary>
    public string? ServiceId { get; set; }

    public DateOnly Date { get; set; }

    /// <summary>Their stage then.</summary>
    public string Stage { get; set; } = "";

    /// <summary>One of RosterVerdicts.All.</summary>
    public string Verdict { get; set; } = "";

    public string? Note { get; set; }

    /// <summary>Who: the person signed in, or the screen's station and who was rostered on it.</summary>
    public string By { get; set; } = "";

    /// <summary>One of RosterCheckInRoles.All.</summary>
    public string Role { get; set; } = "";

    /// <summary>screen, web or mcp.</summary>
    public string Source { get; set; } = "";

    /// <summary>The screen's station, for one from a screen: its own check-in shows on it.</summary>
    public string? Station { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed class RosterLesson
{
    public Guid Id { get; set; }

    public string Slot { get; set; } = "";

    public string PositionId { get; set; } = "";

    public DateOnly Date { get; set; }

    public string FromId { get; set; } = "";

    public string FromName { get; set; } = "";

    public string ToId { get; set; } = "";

    public string ToName { get; set; } = "";

    /// <summary>One of <c>RosterWhy</c>.</summary>
    public string Why { get; set; } = "";

    public string Suggested { get; set; } = "{}";

    public string Chosen { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }

    public string CreatedBy { get; set; } = "";
}

public sealed class RosterPerson
{
    /// <summary>Elvanto's person id.</summary>
    public string PersonId { get; set; } = "";

    public string PersonName { get; set; } = "";

    public int? MaxPerMonth { get; set; }

    /// <summary>Not rostered at all for now (a break, a new baby), without leaving the team in Elvanto.</summary>
    public bool OnHold { get; set; }

    /// <summary>
    /// The positions they do, by name and whatever the team ("Mixer", "Mixer - Trainee"): the planners', not Elvanto's.
    /// Null until a planner sets them, and until then the names of their positions in Elvanto.
    /// </summary>
    public List<string>? Positions { get; set; }

    /// <summary>The positions they're an advanced operator on, by name: put on services marked advanced. Never shown to the team.</summary>
    public List<string>? Advanced { get; set; }
}

/// <summary>
/// One of Elvanto's service types, or one service, that the desk is rostered on though Elvanto's services don't have the
/// desk's positions (Wednesday nights, when they start): rostered on <see cref="Team"/>'s positions.
/// </summary>
public sealed class RosterAdded
{
    /// <summary>"type:{Elvanto type id}" or "service:{Elvanto service id}".</summary>
    public string Id { get; set; } = "";

    public string Kind { get; set; } = "";

    public string ElvantoId { get; set; } = "";

    public string Name { get; set; } = "";

    public string Team { get; set; } = "";

    public DateTimeOffset AddedAt { get; set; }

    public string AddedBy { get; set; } = "";
}

/// <summary>A service marked as needing advanced operators (a high-stress event): by its slot, as skips are.</summary>
public sealed class RosterAdvanced
{
    public string Slot { get; set; } = "";

    public DateOnly Date { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string UpdatedBy { get; set; } = "";
}

public enum DeviceCodeStatus { Pending, Approved, Denied, Collected }

/// <summary>
/// A screen asking to be approved (the device flow, RFC 8628's shape): it shows <see cref="UserCode"/> as a QR code, a
/// signed-in person approves it, and the screen collects its token with the device code (stored as a hash).
/// </summary>
public sealed class DeviceCode
{
    public Guid Id { get; set; }

    public string DeviceCodeHash { get; set; } = "";

    /// <summary>Eight letters with no dash (shown as XXXX-XXXX).</summary>
    public string UserCode { get; set; } = "";

    public string Mac { get; set; } = "";

    public string? Firmware { get; set; }

    public DeviceCodeStatus Status { get; set; }

    /// <summary>The device it was approved as.</summary>
    public Guid? DeviceId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When the screen last asked for its token: polling faster than the interval is told to slow down.</summary>
    public DateTimeOffset? LastPolledAt { get; set; }
}

/// <summary>
/// The web UI's database: people and their passkeys (ASP.NET Core Identity, schema version 3), roles, invitations,
/// stations, screens and their enrolment codes, and the keys that sign the session cookie (so a restart or a new pod keeps
/// everyone signed in).
/// </summary>
public sealed class DeskDbContext(DbContextOptions<DeskDbContext> options)
    : IdentityUserContext<Person, Guid>(options), IDataProtectionKeyContext
{
    public DbSet<Role> DeskRoles => Set<Role>();
    public DbSet<PersonRole> PersonRoles => Set<PersonRole>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<Station> Stations => Set<Station>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceCode> DeviceCodes => Set<DeviceCode>();
    public DbSet<DeviceCommand> DeviceCommands => Set<DeviceCommand>();
    public DbSet<FirmwareImage> FirmwareImages => Set<FirmwareImage>();
    public DbSet<FleetSettings> FleetSettings => Set<FleetSettings>();
    public DbSet<SongSettings> SongSettings => Set<SongSettings>();
    public DbSet<Song> Songs => Set<Song>();
    public DbSet<MicChannel> MicChannels => Set<MicChannel>();
    public DbSet<OAuthClient> OAuthClients => Set<OAuthClient>();
    public DbSet<OAuthGrant> OAuthGrants => Set<OAuthGrant>();
    public DbSet<KnownServiceType> ServiceTypes => Set<KnownServiceType>();
    public DbSet<ChecklistTask> ChecklistTasks => Set<ChecklistTask>();
    public DbSet<ChecklistSkip> ChecklistSkips => Set<ChecklistSkip>();
    public DbSet<TaskTick> TaskTicks => Set<TaskTick>();
    public DbSet<WikiPage> WikiPages => Set<WikiPage>();
    public DbSet<WikiRevision> WikiRevisions => Set<WikiRevision>();
    public DbSet<WikiFile> WikiFiles => Set<WikiFile>();
    public DbSet<WikiOldSlug> WikiOldSlugs => Set<WikiOldSlug>();
    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();
    public DbSet<RosterPick> RosterPicks => Set<RosterPick>();
    public DbSet<RosterSkip> RosterSkips => Set<RosterSkip>();
    public DbSet<RosterAway> RosterAways => Set<RosterAway>();
    public DbSet<RosterPerson> RosterPeople => Set<RosterPerson>();
    public DbSet<RosterRule> RosterRules => Set<RosterRule>();
    public DbSet<RosterLesson> RosterLessons => Set<RosterLesson>();
    public DbSet<RosterTraining> RosterTrainings => Set<RosterTraining>();
    public DbSet<RosterAdvanced> RosterAdvanced => Set<RosterAdvanced>();
    public DbSet<RosterAdded> RosterAdded => Set<RosterAdded>();
    public DbSet<RosterCheckIn> RosterCheckIns => Set<RosterCheckIn>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        // Identity's schema version 3 (the passkeys table) comes from its options: AddDesk sets it in the host,
        // DeskDbContextFactory for dotnet ef.
        base.OnModelCreating(builder);

        builder.Entity<Role>(e =>
        {
            e.ToTable("Roles");
            e.HasIndex(r => r.Name).IsUnique();
            // Admin is not seeded here but made at start (Accounts.StartAsync), so it always holds every permission in code.
        });
        builder.Entity<PersonRole>(e =>
        {
            e.ToTable("PersonRoles");
            e.HasKey(pr => new { pr.PersonId, pr.RoleId });
            e.HasOne<Person>().WithMany(p => p.Roles).HasForeignKey(pr => pr.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(pr => pr.Role).WithMany().HasForeignKey(pr => pr.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Invitation>(e =>
        {
            e.ToTable("Invitations");
            e.HasIndex(i => i.TokenHash).IsUnique();
        });
        builder.Entity<Station>(e =>
        {
            e.ToTable("Stations");
            e.Property(s => s.Kind).HasConversion<string>();
            e.HasData(
                new Station { Id = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000001"), Name = "Presenter PC", Colour = "#2f5fd0", Kind = StationKind.Checklist, Order = 1 },
                new Station { Id = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000002"), Name = "Mixer", Colour = "#1f9e6e", Kind = StationKind.Checklist, Order = 2 },
                new Station { Id = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000003"), Name = "Livestream", Colour = "#8b5cf6", Kind = StationKind.Checklist, Order = 3 },
                new Station { Id = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000004"), Name = "Director", Colour = "#d9d4c7", Kind = StationKind.Overview, Order = 4 });
        });
        builder.Entity<Device>(e =>
        {
            e.ToTable("Devices");
            e.HasIndex(d => d.Mac).IsUnique();
            e.HasIndex(d => d.TokenHash).IsUnique();
            e.HasOne<Station>().WithMany().HasForeignKey(d => d.StationId).OnDelete(DeleteBehavior.SetNull);
            e.OwnsOne(d => d.State, s => s.ToJson());
        });
        builder.Entity<DeviceCommand>(e =>
        {
            e.ToTable("DeviceCommands");
            e.HasOne<Device>().WithMany().HasForeignKey(c => c.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(c => new { c.DeviceId, c.CreatedAt });
        });
        builder.Entity<FirmwareImage>(e =>
        {
            e.ToTable("FirmwareImages");
            e.HasKey(f => f.Version);
            e.HasIndex(f => f.Sha256).IsUnique();
        });
        builder.Entity<FleetSettings>(e =>
        {
            e.ToTable("FleetSettings");
            e.Property(f => f.Id).ValueGeneratedNever();
            e.HasData(new FleetSettings());
        });
        builder.Entity<SongSettings>(e =>
        {
            e.ToTable("SongSettings");
            e.Property(f => f.Id).ValueGeneratedNever();
            // Not seeded (a seeded list reads to EF as a model change on every build): made on first save, read as the defaults till then.
        });
        builder.Entity<Song>(e =>
        {
            e.ToTable("Songs");
            e.HasIndex(x => new { x.Library, x.Uuid }).IsUnique();   // a .pro copied in Finder keeps its uuid
        });
        builder.Entity<MicChannel>(e =>
        {
            e.ToTable("MicChannels");
            e.Property(x => x.Name).HasMaxLength(60);
        });
        builder.Entity<OAuthClient>(e => e.ToTable("OAuthClients"));
        builder.Entity<KnownServiceType>(e => e.ToTable("ServiceTypes"));
        builder.Entity<ChecklistTask>(e =>
        {
            e.ToTable("ChecklistTasks");
            e.HasOne<Station>().WithMany().HasForeignKey(t => t.StationId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(t => t.ServiceTypeId);
            e.HasIndex(t => t.ServiceId);
            e.HasOne<WikiPage>().WithMany().HasForeignKey(t => t.GuidePageId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<ChecklistTask>().WithMany().HasForeignKey(t => t.ParentId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<WikiPage>(e =>
        {
            e.ToTable("WikiPages");
            e.HasIndex(p => p.Slug).IsUnique();
        });
        builder.Entity<WikiFile>(e => e.ToTable("WikiFiles"));
        builder.Entity<WikiOldSlug>(e =>
        {
            e.ToTable("WikiOldSlugs");
            e.HasKey(o => o.Slug);
            e.HasOne<WikiPage>().WithMany().HasForeignKey(o => o.PageId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<WikiRevision>(e =>
        {
            e.ToTable("WikiRevisions");
            e.HasOne<WikiPage>().WithMany().HasForeignKey(r => r.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => new { r.PageId, r.At });
        });
        builder.Entity<SigningKey>(e =>
        {
            e.ToTable("SigningKeys");
            e.HasKey(k => k.Name);
        });
        builder.Entity<ChecklistSkip>(e =>
        {
            e.ToTable("ChecklistSkips");
            e.HasKey(k => new { k.ServiceId, k.TaskId });
            e.HasOne<ChecklistTask>().WithMany().HasForeignKey(k => k.TaskId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TaskTick>(e =>
        {
            e.ToTable("TaskTicks");
            e.HasKey(t => new { t.ServiceId, t.TaskId });
        });
        builder.Entity<OAuthGrant>(e =>
        {
            e.ToTable("OAuthGrants");
            e.HasOne<OAuthClient>().WithMany().HasForeignKey(g => g.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Person>().WithMany().HasForeignKey(g => g.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(g => g.CodeHash).IsUnique();
            e.HasIndex(g => g.AccessHash).IsUnique();
            e.HasIndex(g => g.RefreshHash).IsUnique();
        });
        builder.Entity<RosterPick>(e =>
        {
            e.ToTable("RosterPicks");
            e.HasKey(p => new { p.Slot, p.PositionId });
            e.HasIndex(p => p.Date);
        });
        builder.Entity<RosterSkip>(e =>
        {
            e.ToTable("RosterSkips");
            e.HasKey(k => k.Slot);
        });
        builder.Entity<RosterAway>(e =>
        {
            e.ToTable("RosterAways");
            e.HasIndex(a => a.PersonId);
        });
        builder.Entity<RosterPerson>(e =>
        {
            e.ToTable("RosterPeople");
            e.HasKey(p => p.PersonId);
        });
        builder.Entity<RosterRule>(e =>
        {
            e.ToTable("RosterRules");
            e.HasIndex(r => r.PersonId);
        });
        builder.Entity<RosterLesson>(e =>
        {
            e.ToTable("RosterLessons");
            e.HasIndex(l => l.CreatedAt);
        });
        builder.Entity<RosterAdded>(e =>
        {
            e.ToTable("RosterAdded");
            e.HasKey(a => a.Id);
        });
        builder.Entity<RosterAdvanced>(e =>
        {
            e.ToTable("RosterAdvanced");
            e.HasKey(a => a.Slot);
        });
        builder.Entity<RosterTraining>(e =>
        {
            e.ToTable("RosterTrainings");
            e.HasIndex(t => new { t.PersonId, t.Position }).IsUnique();
        });
        builder.Entity<RosterCheckIn>(e =>
        {
            e.ToTable("RosterCheckIns");
            e.HasIndex(c => new { c.PersonId, c.Position });
            e.HasIndex(c => c.ServiceId);
        });
        builder.Entity<DeviceCode>(e =>
        {
            e.ToTable("DeviceCodes");
            e.Property(c => c.Status).HasConversion<string>();
            e.HasIndex(c => c.DeviceCodeHash).IsUnique();
            e.HasIndex(c => c.UserCode);
        });
    }

    public static void Configure(DbContextOptionsBuilder options, IConfiguration configuration) =>
        options.UseNpgsql(configuration.GetConnectionString("desk")
            ?? throw new InvalidOperationException("ConnectionStrings__desk is not set: the server needs its Postgres database."));
}

/// <summary>For <c>dotnet ef</c>: reads <c>ConnectionStrings__desk</c> from the environment (any value will do for adding a migration).</summary>
public sealed class DeskDbContextFactory : IDesignTimeDbContextFactory<DeskDbContext>
{
    public DeskDbContext CreateDbContext(string[] args)
    {
        DbContextOptionsBuilder<DeskDbContext> options = new();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:desk"] = "Host=localhost;Database=desk" })
            .AddEnvironmentVariables().Build();
        DeskDbContext.Configure(options, config);
        // Without Identity's options the context would leave out the passkeys table.
        options.UseApplicationServiceProvider(new ServiceCollection()
            .Configure<IdentityOptions>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .BuildServiceProvider());
        return new DeskDbContext(options.Options);
    }
}
