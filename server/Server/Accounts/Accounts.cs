using System.Security.Claims;
using System.Threading.RateLimiting;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GSBC.ElvantoDisplay.Server.Accounts;

/// <summary>
/// The web UI's sign-in: people and their passkeys, nothing else (docs/desk.md, "Identity: hybrid"). ASP.NET Core Identity
/// does the WebAuthn ceremonies and stores the passkeys; this is the rest: who may sign up (a one-time link, the first from
/// the server log, the rest from someone with <see cref="Permissions.People"/>), the session cookie, roles and their
/// permissions, and the endpoints the WASM app calls.
/// </summary>
/// <remarks>
/// What protects it, in order: every <c>/api</c> endpoint but signing in needs a signed-in person, and most a permission; the
/// session cookie is HttpOnly, Secure and SameSite=Strict; every POST from a browser must carry this site's origin (see
/// <see cref="UseDesk"/>); passkeys and their ceremonies are bound to the public address's host and origin; sign-in and
/// sign-up are rate-limited; and links and tokens are stored only as hashes.
/// </remarks>
public static class Accounts
{
    public const string RateLimit = "sign-in";
    public const string Cookie = "desk.session";

    public static void AddDesk(this WebApplicationBuilder builder, DeskOptions desk)
    {
        builder.Services.AddSingleton(desk);
        builder.Services.AddDbContext<DeskDbContext>((sp, o) => DeskDbContext.Configure(o, sp.GetRequiredService<IConfiguration>()));

        // The keys that sign the session cookie live in the database: the pod has no volume, so without this every
        // restart would sign everyone out.
        builder.Services.AddDataProtection().PersistKeysToDbContext<DeskDbContext>().SetApplicationName("GSBC.ElvantoDisplay");

        builder.Services.AddAuthentication(o =>
            {
                // A screen's request carries a bearer token, a browser's the session cookie: the smart scheme sends each to its own.
                o.DefaultScheme = Devices.DeviceAuthentication.Smart;
                o.DefaultChallengeScheme = Devices.DeviceAuthentication.Smart;
            })
            // An app's token on /mcp (Mcp/OAuth.cs) starts "mcp_".
            .AddPolicyScheme(Devices.DeviceAuthentication.Smart, null, o => o.ForwardDefaultSelector = c =>
                c.Request.Headers.Authorization.ToString() is var auth && auth.StartsWith("Bearer " + Mcp.OAuth.Prefix, StringComparison.Ordinal)
                    ? Mcp.OAuth.SchemeName
                    : auth.StartsWith("Bearer ", StringComparison.Ordinal)
                        ? Devices.DeviceAuthentication.SchemeName
                        : IdentityConstants.ApplicationScheme)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Devices.DeviceAuthentication>(Devices.DeviceAuthentication.SchemeName, null)
            .AddIdentityCookies();

        builder.Services.AddIdentityCore<Person>(o =>
            {
                o.Stores.SchemaVersion = IdentitySchemaVersions.Version3;   // the passkeys table
                o.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyz0123456789-";   // the person's id
            })
            .AddEntityFrameworkStores<DeskDbContext>()
            .AddSignInManager()
            .AddClaimsPrincipalFactory<PersonClaims>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTransient<Microsoft.AspNetCore.Authentication.IClaimsTransformation, ViewAs>();

        builder.Services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = Cookie;
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.ExpireTimeSpan = Tokens.Session;
            o.SlidingExpiration = true;
            // An API, not pages: a plain 401 or 403, never a redirect to a login page that does not exist.
            o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });
        builder.Services.Configure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, o =>
        {
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
        });
        // Each check rebuilds the person's claims, so a changed role or a removed person reaches an open session within a minute.
        builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = Tokens.RecheckEvery);
        builder.Services.Configure<IdentityPasskeyOptions>(o =>
        {
            o.ServerDomain = desk.PublicUrl.Host;
            o.UserVerificationRequirement = "required";   // Face ID, a fingerprint or the phone's PIN, not just a tap
            o.ResidentKeyRequirement = "required";        // discoverable: sign in without typing a name
            o.ValidateOrigin = c => ValueTask.FromResult(!c.CrossOrigin && c.Origin == desk.Origin);
        });

        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy(Person, p => p.RequireAuthenticatedUser().AddAuthenticationSchemes(IdentityConstants.ApplicationScheme));
            foreach ((string name, _) in Permissions.All)
                o.AddPolicy(Permissions.Policy(name), p => p
                    .AddAuthenticationSchemes(IdentityConstants.ApplicationScheme)
                    .RequireAuthenticatedUser()
                    .RequireClaim(Permissions.ClaimType, name));
        });

        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // One bucket for everyone: a handful of people sign in a few times a week, so 30 a minute is far above use and far
            // below guessing. Not per address: behind the tunnel every request comes from the same place.
            o.AddFixedWindowLimiter(RateLimit, l => { l.PermitLimit = 30; l.Window = TimeSpan.FromMinutes(1); l.QueueLimit = 0; });
        });
    }

    /// <summary>The policy for "any signed-in person", whatever their permissions.</summary>
    public const string Person = "person";

    /// <summary>The cross-site check, then authentication. Before the static files and every endpoint.</summary>
    public static void UseDesk(this WebApplication app)
    {
        DeskOptions desk = app.Services.GetRequiredService<DeskOptions>();

        // A browser sends Origin on every POST (fetch and form alike), same-origin included, so a POST carrying another
        // origin is a cross-site request and is refused before anything reads it. A POST with no Origin is not a browser's
        // (a screen, the GitHub webhook): it is allowed only without the session cookie, so it can never act as a person.
        app.Use(async (context, next) =>
        {
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                string origin = context.Request.Headers.Origin.ToString();
                bool foreign = origin.Length > 0 ? origin != desk.Origin : context.Request.Cookies.ContainsKey(Cookie);
                if (foreign)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Not from this site's own address.", context.RequestAborted);
                    return;
                }
            }
            await next(context);
        });
        app.UseAuthentication();
    }

    /// <summary>Migrates the database and, with nobody able to sign in (or RESET_ACCESS on), prints a setup link to the log.</summary>
    public static async Task StartAsync(WebApplication app)
    {
        DeskOptions desk = app.Services.GetRequiredService<DeskOptions>();
        using IServiceScope scope = app.Services.CreateScope();
        DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
        await db.Database.MigrateAsync();

        // The built-in Admin role holds every permission the code defines, including any added since the last start.
        List<string> all = [.. Permissions.All.Select(p => p.Name)];
        if (await db.DeskRoles.FindAsync(Role.AdminId) is { } admin)
            admin.Permissions = all;
        else
            db.DeskRoles.Add(new Role { Id = Role.AdminId, Name = "Admin", Permissions = all });
        await db.SaveChangesAsync();

        bool anyone = await db.Users.AnyAsync();
        if (anyone && !desk.ResetAccess)
            return;

        // Earlier setup links stop working: only the newest one printed is live.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        db.Invitations.RemoveRange(await db.Invitations.Where(i => i.InvitedBy == null && i.UsedAt == null).ToListAsync());
        string token = Tokens.New();
        db.Invitations.Add(new Invitation
        {
            Id = Guid.CreateVersion7(), TokenHash = Tokens.Hash(token), RoleId = Role.AdminId,
            CreatedAt = now, ExpiresAt = now + Tokens.SetupLifetime,
        });
        await db.SaveChangesAsync();

        app.Logger.LogWarning(
            "{Who} Open this link to set up an admin passkey (it works once, until {Until:yyyy-MM-dd HH:mm} UTC): {Link}{After}",
            anyone ? "RESET_ACCESS is on." : "Nobody can sign in yet.", now + Tokens.SetupLifetime,
            new Uri(desk.PublicUrl, $"welcome#{token}"), anyone ? " Turn RESET_ACCESS off once you are in." : "");
    }

    public static void MapAccounts(this WebApplication app)
    {
        RouteGroupBuilder account = app.MapGroup("/api/account");

        account.MapGet("/me", (HttpContext http) => Results.Ok(MeOf(http.User)));

        // --- Signing in ---------------------------------------------------------------------------------------------------
        account.MapPost("/sign-in/options", async (SignInManager<Person> signIn) =>
            Results.Content(await signIn.MakePasskeyRequestOptionsAsync(null), "application/json")).RequireRateLimiting(RateLimit);

        account.MapPost("/sign-in", async (CredentialRequest request, SignInManager<Person> signIn, UserManager<Person> users) =>
        {
            PasskeyAssertionResult<Person> result = await signIn.PerformPasskeyAssertionAsync(request.CredentialJson);
            if (!result.Succeeded)
                return Results.Json(new Problem("That passkey isn't one this site knows."), statusCode: StatusCodes.Status401Unauthorized);
            await users.AddOrUpdatePasskeyAsync(result.User, result.Passkey);   // its sign count: a cloned key is caught next time
            await signIn.SignInAsync(result.User, isPersistent: true);
            return Results.Ok(MeOf(await signIn.CreateUserPrincipalAsync(result.User)));
        }).RequireRateLimiting(RateLimit);

        // --- An invitation: a new person and their first passkey ----------------------------------------------------------
        account.MapPost("/invitation", async (TokenRequest request, DeskDbContext db) =>
        {
            Invitation? invitation = await Find(db, request.Token);
            if (InvitationProblem(invitation, DateTimeOffset.UtcNow) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status404NotFound);
            string? role = await db.DeskRoles.Where(r => r.Id == invitation!.RoleId).Select(r => r.Name).FirstOrDefaultAsync();
            return Results.Ok(new InvitationView(invitation!.ForName, invitation.InvitedBy is null, role));
        }).RequireRateLimiting(RateLimit);

        account.MapPost("/invitation/options", async (InvitationRequest request, DeskDbContext db, SignInManager<Person> signIn) =>
        {
            Invitation? invitation = await Find(db, request.Token);
            string name = Names.Normalise(invitation?.ForName ?? request.Name);
            if ((InvitationProblem(invitation, DateTimeOffset.UtcNow) ?? Names.Problem(name)) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest);
            if (invitation!.PersonId == Guid.Empty)
            {
                invitation.PersonId = Guid.CreateVersion7();
                await db.SaveChangesAsync();
            }
            return Results.Content(await signIn.MakePasskeyCreationOptionsAsync(Entity(invitation.PersonId, name)), "application/json");
        }).RequireRateLimiting(RateLimit);

        account.MapPost("/invitation/accept", async (AcceptRequest request, DeskDbContext db, SignInManager<Person> signIn, UserManager<Person> users) =>
        {
            Invitation? invitation = await Find(db, request.Token);
            string name = Names.Normalise(invitation?.ForName ?? request.Name);
            if ((InvitationProblem(invitation, DateTimeOffset.UtcNow) ?? Names.Problem(name)) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest);

            PasskeyAttestationResult result = await signIn.PerformPasskeyAttestationAsync(request.CredentialJson);
            // The passkey must be the one made for this invitation's person, never attached to anyone else.
            if (!result.Succeeded || result.UserEntity.Id != invitation!.PersonId.ToString())
                return Results.Json(new Problem("The passkey couldn't be saved. Try again."), statusCode: StatusCodes.Status400BadRequest);

            Person person = new()
            {
                Id = invitation.PersonId, UserName = invitation.PersonId.ToString(), DisplayName = name, JoinedAt = DateTimeOffset.UtcNow,
            };
            if (!(await users.CreateAsync(person)).Succeeded || !(await users.AddOrUpdatePasskeyAsync(person, result.Passkey)).Succeeded)
                return Results.Json(new Problem("This link has been used already. Ask for a new one."), statusCode: StatusCodes.Status400BadRequest);
            db.PersonRoles.Add(new PersonRole { PersonId = person.Id, RoleId = invitation.RoleId });
            invitation.UsedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            await signIn.SignInAsync(person, isPersistent: true);
            return Results.Ok(MeOf(await signIn.CreateUserPrincipalAsync(person)));
        }).RequireRateLimiting(RateLimit);

        // --- Signed in: your own passkeys and signing out -------------------------------------------------------------------
        RouteGroupBuilder me = account.MapGroup("").RequireAuthorization(Person);

        // Another passkey for yourself: a laptop or phone whose passkeys don't sync with the first.
        me.MapPost("/passkeys/options", async (HttpContext http, UserManager<Person> users, SignInManager<Person> signIn) =>
            await users.GetUserAsync(http.User) is { } p
                ? Results.Content(await signIn.MakePasskeyCreationOptionsAsync(Entity(p.Id, p.DisplayName)), "application/json")
                : Results.Unauthorized());

        me.MapPost("/passkeys", async (CredentialRequest request, HttpContext http, UserManager<Person> users, SignInManager<Person> signIn) =>
        {
            if (await users.GetUserAsync(http.User) is not { } p)
                return Results.Unauthorized();
            PasskeyAttestationResult result = await signIn.PerformPasskeyAttestationAsync(request.CredentialJson);
            if (!result.Succeeded || result.UserEntity.Id != p.Id.ToString())
                return Results.Json(new Problem("The passkey couldn't be saved. Try again."), statusCode: StatusCodes.Status400BadRequest);
            await users.AddOrUpdatePasskeyAsync(p, result.Passkey);
            return Results.Ok();
        });

        me.MapPost("/sign-out", async (HttpContext http, SignInManager<Person> signIn) =>
        {
            await signIn.SignOutAsync();
            http.Response.Cookies.Delete(ViewAs.Cookie, ViewAs.Options(http));
            return Results.Ok();
        });

        // View as a role: an admin sees (and may do) only what that role allows, until they stop. See ViewAs.
        me.MapPost("/view-as", async (RoleIdRequest request, HttpContext http, DeskDbContext db) =>
        {
            if (!http.User.HasClaim(PersonClaims.Admin, "true"))
                return Results.Json(new Problem("Only an admin can view as a role."), statusCode: StatusCodes.Status403Forbidden);
            if (request.RoleId == Role.AdminId)
                return Results.Json(new Problem("You're already an admin."), statusCode: StatusCodes.Status400BadRequest);
            if (!await db.DeskRoles.AnyAsync(r => r.Id == request.RoleId))
                return Results.NotFound();
            http.Response.Cookies.Append(ViewAs.Cookie, request.RoleId.ToString(), ViewAs.Options(http));
            return Results.Ok();
        });

        me.MapPost("/view-as/stop", (HttpContext http) =>
        {
            http.Response.Cookies.Delete(ViewAs.Cookie, ViewAs.Options(http));
            return Results.Ok();
        });

        // --- People, roles and invitations ----------------------------------------------------------------------------------
        RouteGroupBuilder people = app.MapGroup("/api/people").RequireAuthorization(Permissions.Policy(Permissions.People));

        people.MapGet("", async (HttpContext http, DeskDbContext db, UserManager<Person> users) =>
        {
            Guid you = PersonId(http.User);
            List<PersonView> list = [];
            foreach (Person p in (await db.Users.Include(u => u.Roles).ToListAsync()).OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
                list.Add(new PersonView(p.Id, p.DisplayName, p.JoinedAt, p.Id == you, [.. p.Roles.Select(r => r.RoleId)],
                    [.. (await users.GetPasskeysAsync(p)).OrderBy(k => k.CreatedAt)
                        .Select(k => new PasskeyView(Tokens.Base64Url(k.CredentialId), k.Name, k.CreatedAt, k.IsBackedUp))]));
            List<RoleView> roles = [.. (await db.DeskRoles.OrderBy(r => r.Name).ToListAsync())
                .Select(r => new RoleView(r.Id, r.Name, r.Permissions, r.Id == Role.AdminId))];
            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<PendingInvitation> invitations = [.. (await db.Invitations.Where(i => i.UsedAt == null && i.InvitedBy != null).ToListAsync())
                .Where(i => i.ExpiresAt > now).OrderBy(i => i.CreatedAt)
                .Select(i => new PendingInvitation(i.Id, i.ForName, roles.FirstOrDefault(r => r.Id == i.RoleId)?.Name ?? "", i.ExpiresAt))];
            return Results.Ok(new PeopleView(list, roles, invitations));
        });

        people.MapPost("/invitations", async (InviteRequest request, HttpContext http, DeskDbContext db) =>
        {
            string? forName = Names.Normalise(request.ForName) is { Length: > 0 } n ? n : null;
            if (forName is not null && Names.Problem(forName) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest);
            if (!await db.DeskRoles.AnyAsync(r => r.Id == request.RoleId))
                return Results.Json(new Problem("Choose a role for them."), statusCode: StatusCodes.Status400BadRequest);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string token = Tokens.New();
            db.Invitations.Add(new Invitation
            {
                Id = Guid.CreateVersion7(), TokenHash = Tokens.Hash(token), ForName = forName, RoleId = request.RoleId,
                InvitedBy = PersonId(http.User), CreatedAt = now, ExpiresAt = now + Tokens.InvitationLifetime,
            });
            await db.SaveChangesAsync();
            return Results.Ok(new InvitationCreated(token, now + Tokens.InvitationLifetime));
        });

        people.MapPost("/invitations/cancel", async (InvitationIdRequest request, DeskDbContext db) =>
        {
            if (await db.Invitations.FirstOrDefaultAsync(i => i.Id == request.InvitationId && i.UsedAt == null) is not { } invitation)
                return Results.NotFound();
            db.Invitations.Remove(invitation);
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        people.MapPost("/roles", async (PersonRolesRequest request, DeskDbContext db, UserManager<Person> users) =>
        {
            if (await users.FindByIdAsync(request.PersonId.ToString()) is not { } person)
                return Results.NotFound();
            HashSet<Guid> wanted = [.. request.RoleIds];
            if (await db.DeskRoles.CountAsync(r => wanted.Contains(r.Id)) != wanted.Count)
                return Results.Json(new Problem("One of those roles no longer exists."), statusCode: StatusCodes.Status400BadRequest);
            if (!wanted.Contains(Role.AdminId) && await IsLastAdmin(db, person.Id))
                return Results.Json(new Problem($"{person.DisplayName} is the only admin. Make someone else an admin first."), statusCode: StatusCodes.Status400BadRequest);
            db.PersonRoles.RemoveRange(await db.PersonRoles.Where(pr => pr.PersonId == person.Id).ToListAsync());
            db.PersonRoles.AddRange(wanted.Select(id => new PersonRole { PersonId = person.Id, RoleId = id }));
            await db.SaveChangesAsync();
            await users.UpdateSecurityStampAsync(person);   // their open sessions pick up the change at the next check
            return Results.Ok();
        });

        // Roles themselves. Admin is built in: it always holds every permission and can't be renamed or removed.
        people.MapPost("/roles/save", async (RoleRequest request, DeskDbContext db, UserManager<Person> users) =>
        {
            if (request.Id == Role.AdminId)
                return Results.Json(new Problem("Admin is built in: it always holds every permission."), statusCode: StatusCodes.Status400BadRequest);
            string name = Names.Normalise(request.Name);
            if (Names.Problem(name) is { } bad)
                return Results.Json(new Problem(name.Length == 0 ? "Name the role, such as Song leaders." : bad), statusCode: StatusCodes.Status400BadRequest);
            HashSet<string> known = [.. Permissions.All.Select(p => p.Name)];
            List<string> granted = [.. request.Permissions.Distinct()];
            if (granted.Count == 0)
                return Results.Json(new Problem("Tick at least one thing this role may do."), statusCode: StatusCodes.Status400BadRequest);
            if (granted.FirstOrDefault(p => !known.Contains(p)) is { } unknown)
                return Results.Json(new Problem($"There's no permission called {unknown}."), statusCode: StatusCodes.Status400BadRequest);
            string lower = name.ToLowerInvariant();
            if (await db.DeskRoles.AnyAsync(r => r.Id != request.Id && r.Name.ToLower() == lower))
                return Results.Json(new Problem($"There's already a role called {name}."), statusCode: StatusCodes.Status400BadRequest);
            Role role;
            if (request.Id is { } id)
            {
                if (await db.DeskRoles.FindAsync(id) is not { } found)
                    return Results.NotFound();
                role = found;
            }
            else
                db.DeskRoles.Add(role = new Role { Id = Guid.CreateVersion7() });
            bool permissionsChanged = !role.Permissions.ToHashSet().SetEquals(granted);
            role.Name = name;
            role.Permissions = [.. Permissions.All.Select(p => p.Name).Where(granted.Contains)];   // in the code's order
            await db.SaveChangesAsync();
            // Whoever holds it picks the change up at their next check, as when their roles change.
            if (permissionsChanged)
                foreach (Guid holder in await db.PersonRoles.Where(pr => pr.RoleId == role.Id).Select(pr => pr.PersonId).ToListAsync())
                    if (await users.FindByIdAsync(holder.ToString()) is { } person)
                        await users.UpdateSecurityStampAsync(person);
            return Results.Ok(new RoleView(role.Id, role.Name, role.Permissions, false));
        });

        people.MapPost("/roles/remove", async (RoleIdRequest request, DeskDbContext db) =>
        {
            if (request.RoleId == Role.AdminId)
                return Results.Json(new Problem("Admin is built in and can't be removed."), statusCode: StatusCodes.Status400BadRequest);
            if (await db.DeskRoles.FindAsync(request.RoleId) is not { } role)
                return Results.NotFound();
            // Only an unused role goes: taking access away from people is done person by person, where it's seen.
            List<string> holders = await db.PersonRoles.Where(pr => pr.RoleId == role.Id)
                .Join(db.Users, pr => pr.PersonId, p => p.Id, (_, p) => p.DisplayName).OrderBy(n => n).ToListAsync();
            if (holders.Count > 0)
                return Results.Json(new Problem($"{Names.List(holders)} {(holders.Count == 1 ? "holds" : "hold")} {role.Name}. Take it off them first."),
                    statusCode: StatusCodes.Status400BadRequest);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (await db.Invitations.AnyAsync(i => i.RoleId == role.Id && i.UsedAt == null && i.ExpiresAt > now))
                return Results.Json(new Problem($"An invitation not yet used gives {role.Name}. Cancel it first."), statusCode: StatusCodes.Status400BadRequest);
            db.DeskRoles.Remove(role);
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        people.MapPost("/passkeys/remove", async (RemovePasskeyRequest request, UserManager<Person> users) =>
        {
            if (await users.FindByIdAsync(request.PersonId.ToString()) is not { } person || Tokens.FromBase64Url(request.PasskeyId) is not { } id)
                return Results.NotFound();
            // A person's last passkey goes with the person, never alone: someone with no way in is a dead end.
            if ((await users.GetPasskeysAsync(person)).Count <= 1)
                return Results.Json(new Problem($"That is {person.DisplayName}'s only passkey. Remove {person.DisplayName} instead, and invite them again."),
                    statusCode: StatusCodes.Status400BadRequest);
            await users.RemovePasskeyAsync(person, id);
            await users.UpdateSecurityStampAsync(person);   // a session that signed in with it ends within a minute
            return Results.Ok();
        });

        people.MapPost("/remove", async (PersonRequest request, DeskDbContext db, UserManager<Person> users) =>
        {
            if (await users.FindByIdAsync(request.PersonId.ToString()) is not { } person)
                return Results.NotFound();
            if (await IsLastAdmin(db, person.Id))
                return Results.Json(new Problem($"{person.DisplayName} is the only admin. Make someone else an admin first."), statusCode: StatusCodes.Status400BadRequest);
            await users.DeleteAsync(person);   // their sessions end at the next check: the person is gone
            return Results.Ok();
        });
    }

    /// <summary>Whether this person is the only one holding the Admin role (who must never be removed or demoted).</summary>
    private static async Task<bool> IsLastAdmin(DeskDbContext db, Guid personId) =>
        await db.PersonRoles.AnyAsync(pr => pr.PersonId == personId && pr.RoleId == Role.AdminId)
        && await db.PersonRoles.CountAsync(pr => pr.RoleId == Role.AdminId) <= 1;

    private static async Task<Invitation?> Find(DeskDbContext db, string? token) =>
        token is { Length: > 20 and < 100 } ? await db.Invitations.FirstOrDefaultAsync(i => i.TokenHash == Tokens.Hash(token)) : null;

    /// <summary>Why an invitation can't be used now, or null.</summary>
    public static string? InvitationProblem(Invitation? invitation, DateTimeOffset now) => invitation switch
    {
        null => "This link isn't one this site made.",
        { UsedAt: not null } => "This link has been used already. Ask for a new one.",
        _ when now >= invitation.ExpiresAt => "This link has expired. Ask for a new one.",
        _ => null,
    };

    private static PasskeyUserEntity Entity(Guid id, string name) => new() { Id = id.ToString(), Name = name, DisplayName = name };

    public static Guid PersonId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out Guid id) ? id : Guid.Empty;

    /// <summary>A browser's view of who it is signed in as. A screen's principal (or nobody) is signed out here.</summary>
    public static Me MeOf(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true, AuthenticationType: not Devices.DeviceAuthentication.SchemeName }
        && PersonId(user) is var id && id != Guid.Empty
            ? new Me(true, id, user.FindFirstValue(PersonClaims.DisplayName), [.. user.FindAll(Permissions.ClaimType).Select(c => c.Value).Distinct()],
                user.HasClaim(PersonClaims.Admin, "true"), user.FindFirstValue(ViewAs.Claim))
            : Me.SignedOut;
}

/// <summary>A person's claims: their display name, and one <see cref="Permissions.ClaimType"/> claim per permission their roles grant.</summary>
public sealed class PersonClaims(UserManager<Person> users, IOptions<IdentityOptions> options, DeskDbContext db)
    : UserClaimsPrincipalFactory<Person>(users, options)
{
    public const string DisplayName = "desk:name";

    /// <summary>Present ("true") when the person holds the built-in Admin role, whatever role they're viewing as.</summary>
    public const string Admin = "desk:admin";

    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(Person user)
    {
        ClaimsIdentity identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(DisplayName, user.DisplayName));
        List<List<string>> granted = await db.PersonRoles.Where(pr => pr.PersonId == user.Id).Select(pr => pr.Role.Permissions).ToListAsync();
        if (await db.PersonRoles.AnyAsync(pr => pr.PersonId == user.Id && pr.RoleId == Role.AdminId))
            identity.AddClaim(new Claim(Admin, "true"));
        foreach (string permission in granted.SelectMany(p => p).Distinct())
            identity.AddClaim(new Claim(Permissions.ClaimType, permission));
        return identity;
    }
}

/// <summary>
/// View as a role. While an admin's browser holds the <see cref="Cookie"/> (a role id, set by <c>POST /api/account/view-as</c>),
/// each request's permissions are that role's alone, so every page and API answers as it would for someone holding only that
/// role. The cookie is honoured only for a signed-in person (by cookie, not a screen or an app's token) whose own claims say
/// they hold Admin; for anyone else it does nothing, so a hand-made one gains nothing. It's a browser-session cookie: closing
/// the browser, signing out or Stop ends it. The person is still themselves: anything they do is done as them.
/// </summary>
public sealed class ViewAs(IHttpContextAccessor http, DeskDbContext db) : Microsoft.AspNetCore.Authentication.IClaimsTransformation
{
    public const string Cookie = "desk.view-as";
    public const string Claim = "desk:viewing-as";

    public static CookieOptions Options(HttpContext http) =>
        new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true };

    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true, AuthenticationType: var type } identity
            || type != IdentityConstants.ApplicationScheme
            || !principal.HasClaim(PersonClaims.Admin, "true")
            || principal.HasClaim(c => c.Type == Claim)   // already narrowed on this request
            || http.HttpContext?.Request.Cookies[Cookie] is not { } value
            || !Guid.TryParse(value, out Guid roleId) || roleId == Role.AdminId
            || await db.DeskRoles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roleId) is not { } role)
            return principal;
        ClaimsIdentity narrowed = identity.Clone();
        foreach (System.Security.Claims.Claim c in narrowed.FindAll(Permissions.ClaimType).ToList())
            narrowed.RemoveClaim(c);
        foreach (string permission in role.Permissions)
            narrowed.AddClaim(new System.Security.Claims.Claim(Permissions.ClaimType, permission));
        narrowed.AddClaim(new System.Security.Claims.Claim(Claim, role.Name));
        return new ClaimsPrincipal(narrowed);
    }
}

/// <summary>People's and screens' names: trimmed, single-spaced, short, printable.</summary>
public static class Names
{
    public const int MaxLength = 40;

    public static string Normalise(string? name) => string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string? Problem(string name) => name switch
    {
        { Length: 0 } => "Write a name.",
        { Length: > MaxLength } => $"Keep the name to {MaxLength} characters.",
        _ when name.Any(char.IsControl) => "The name has a character that can't be shown.",
        _ => null,
    };

    /// <summary>"Kim", "Kim and Lee", "Kim, Lee and Sam".</summary>
    public static string List(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
}
