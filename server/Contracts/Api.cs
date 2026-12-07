namespace GSBC.ElvantoDisplay.Contracts;

// The web UI's JSON. Each record is what one endpoint takes or returns; the server and the WASM app share these, so a
// renamed field is a build error rather than a silently empty page.

/// <summary>An answer that failed, in words to show the person.</summary>
public sealed record Problem(string Message);

// --- Accounts ---------------------------------------------------------------------------------------------------------

/// <summary>Who this browser is signed in as. <c>Permissions</c> are names from <see cref="Contracts.Permissions"/>.</summary>
public sealed record Me(bool SignedIn, Guid? Id, string? Name, IReadOnlyList<string> Permissions)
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
    string? Sd, double? SdGb, int? Heap, int? HeapLowest, int? HeapLargest, int? Psram);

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
