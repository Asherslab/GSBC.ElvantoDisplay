namespace GSBC.ElvantoDisplay.Contracts;

/// <summary>
/// What a person may do, defined here in code and granted through roles (docs/desk.md, "Identity: hybrid"). The same shape
/// as GSBC.ChurchApp's permission nodes, so signing in through ChurchApp later only changes how someone signs in, never what
/// they may do. A role is a named set of these; a person holds roles.
/// </summary>
public static class Permissions
{
    /// <summary>Invite people, remove them and their passkeys, and change who holds which role.</summary>
    public const string People = "people.manage";

    /// <summary>Approve, rename, reassign and revoke screens, and (later) update them.</summary>
    public const string Fleet = "fleet.manage";

    /// <summary>Edit checklist templates and a service's extra tasks.</summary>
    public const string Tasks = "tasks.edit";

    /// <summary>Tick or reopen any station's task, and check the ones flagged for the Director.</summary>
    public const string Direct = "service.direct";

    /// <summary>
    /// On a station's screen they're rostered on, offered "Direct this service" (matched by display name to the roster's).
    /// Anyone rostered on a station and on Director has the screen switch by itself, and back, whatever they hold.
    /// </summary>
    public const string DirectFromStation = "screens.direct";

    /// <summary>Read the wiki.</summary>
    public const string WikiRead = "wiki.read";

    /// <summary>Write, rename and remove wiki pages, and choose which may be opened from the desk.</summary>
    public const string WikiEdit = "wiki.edit";

    /// <summary>Plan the desk roster, auto-fill it, and record who is away.</summary>
    public const string Roster = "roster.plan";

    /// <summary>Read the songs copied from ProPresenter: find one by name or words, and read it by arrangement.</summary>
    public const string SongsRead = "songs.read";

    /// <summary>Choose where ProPresenter is and which of its libraries are copied, and copy them again now.</summary>
    public const string SongsManage = "songs.manage";

    /// <summary>Watch the RF Explorer's live spectrum (docs/spectrum.md).</summary>
    public const string SpectrumView = "spectrum.view";

    /// <summary>Change the frequency range the RF Explorer sweeps: everyone watching sees the new range.</summary>
    public const string SpectrumTune = "spectrum.tune";

    /// <summary>Every permission, with what it allows, for the people page and the built-in Admin role.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> All =
    [
        (People, "Invite and remove people, and choose their roles"),
        (Fleet, "Approve, manage and revoke screens"),
        (Tasks, "Edit checklist templates and per-service tasks"),
        (Direct, "Tick any station's tasks and check them as Director"),
        (DirectFromStation, "Offered \"Direct this service\" on a station's screen they're rostered on"),
        (WikiRead, "Read the wiki"),
        (WikiEdit, "Write and remove wiki pages"),
        (Roster, "Plan the desk roster and record who is away"),
        (SongsRead, "Read the songs copied from ProPresenter"),
        (SongsManage, "Choose which ProPresenter libraries are copied"),
        (SpectrumView, "Watch the RF Explorer's live spectrum"),
        (SpectrumTune, "Change the frequency range the RF Explorer sweeps"),
    ];

    /// <summary>The claim a signed-in person carries once for each permission they hold.</summary>
    public const string ClaimType = "perm";

    /// <summary>The authorization policy that requires one permission.</summary>
    public static string Policy(string permission) => "perm:" + permission;
}
