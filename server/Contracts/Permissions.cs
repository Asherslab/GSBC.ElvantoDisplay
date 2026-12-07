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

    /// <summary>Every permission, with what it allows, for the people page and the built-in Admin role.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> All =
    [
        (People, "Invite and remove people, and choose their roles"),
        (Fleet, "Approve, manage and revoke screens"),
        (Tasks, "Edit checklist templates and per-service tasks"),
        (Direct, "Tick any station's tasks and check them as Director"),
    ];

    /// <summary>The claim a signed-in person carries once for each permission they hold.</summary>
    public const string ClaimType = "perm";

    /// <summary>The authorization policy that requires one permission.</summary>
    public static string Policy(string permission) => "perm:" + permission;
}
