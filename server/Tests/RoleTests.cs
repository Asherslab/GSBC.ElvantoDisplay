using System.Net;
using System.Net.Http.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>Making, changing and removing roles on the people page; Admin stays as it is.</summary>
public sealed class RoleTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    static string Unique(string name) => $"{name} {Guid.NewGuid():N}"[..30];

    static async Task<string> ProblemAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        return (await r.JsonAsync<Problem>()).Message;
    }

    [Fact]
    public async Task A_role_is_made_changed_and_reaches_whoever_holds_it()
    {
        HttpClient manager = await desk.SignedInAsync(Permissions.People);
        string name = Unique("Song leaders");

        HttpResponseMessage made = await Post(manager, "/api/people/roles/save",
            new RoleRequest(null, $"  {name}  ", [Permissions.WikiRead, Permissions.SongsRead, Permissions.SongsRead]));
        RoleView role = await made.JsonAsync<RoleView>();
        Assert.Equal(name, role.Name);
        Assert.Equal([Permissions.WikiRead, Permissions.SongsRead], role.Permissions);   // once each, in the code's order
        Assert.False(role.BuiltIn);
        Assert.Contains((await (await manager.GetAsync("/api/people")).JsonAsync<PeopleView>()).Roles, r => r.Id == role.Id);

        // Someone holding it can read songs; once the role stops granting it, they can't.
        HttpClient leader = await desk.SignedInAsync();
        Guid leaderId = (await (await leader.GetAsync("/api/account/me")).JsonAsync<Me>()).Id!.Value;
        (await Post(manager, "/api/people/roles", new PersonRolesRequest(leaderId, [role.Id]))).EnsureSuccessStatusCode();
        HttpClient again = await SignInAsync(leaderId);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/songs")).StatusCode);

        string stampBefore = await StampAsync(leaderId);
        (await Post(manager, "/api/people/roles/save", new RoleRequest(role.Id, name, [Permissions.WikiRead]))).EnsureSuccessStatusCode();
        Assert.NotEqual(stampBefore, await StampAsync(leaderId));   // their open sessions pick it up at the next check
        HttpClient after = await SignInAsync(leaderId);
        Assert.Equal(HttpStatusCode.Forbidden, (await after.GetAsync("/api/songs")).StatusCode);

        // Renaming alone doesn't sign anyone out.
        stampBefore = await StampAsync(leaderId);
        (await Post(manager, "/api/people/roles/save", new RoleRequest(role.Id, name + "s", [Permissions.WikiRead]))).EnsureSuccessStatusCode();
        Assert.Equal(stampBefore, await StampAsync(leaderId));
    }

    [Fact]
    public async Task Bad_roles_and_Admin_are_refused()
    {
        HttpClient manager = await desk.SignedInAsync(Permissions.People);
        Assert.Contains("Name the role", await ProblemAsync(await Post(manager, "/api/people/roles/save", new RoleRequest(null, "  ", [Permissions.WikiRead]))));
        Assert.Contains("40", await ProblemAsync(await Post(manager, "/api/people/roles/save", new RoleRequest(null, new string('x', 41), [Permissions.WikiRead]))));
        Assert.Contains("at least one", await ProblemAsync(await Post(manager, "/api/people/roles/save", new RoleRequest(null, Unique("Empty"), []))));
        Assert.Contains("no permission called", await ProblemAsync(await Post(manager, "/api/people/roles/save", new RoleRequest(null, Unique("Odd"), ["root.everything"]))));
        Assert.Contains("already a role called", await ProblemAsync(await Post(manager, "/api/people/roles/save", new RoleRequest(null, "admin", [Permissions.WikiRead]))));
        Assert.Contains("built in", await ProblemAsync(await Post(manager, "/api/people/roles/save", new RoleRequest(Role.AdminId, "Boss", [Permissions.WikiRead]))));
        Assert.Contains("built in", await ProblemAsync(await Post(manager, "/api/people/roles/remove", new RoleIdRequest(Role.AdminId))));
        Assert.Equal(HttpStatusCode.NotFound, (await Post(manager, "/api/people/roles/save", new RoleRequest(Guid.NewGuid(), Unique("Gone"), [Permissions.WikiRead]))).StatusCode);

        // Only people managers touch roles.
        HttpClient reader = await desk.SignedInAsync(Permissions.SongsRead, Permissions.WikiEdit);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(reader, "/api/people/roles/save", new RoleRequest(null, Unique("Mine"), [Permissions.People]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(reader, "/api/people/roles/remove", new RoleIdRequest(Guid.NewGuid()))).StatusCode);
    }

    [Fact]
    public async Task Only_an_unused_role_is_removed()
    {
        HttpClient manager = await desk.SignedInAsync(Permissions.People);
        RoleView role = await (await Post(manager, "/api/people/roles/save", new RoleRequest(null, Unique("Choir"), [Permissions.SongsRead]))).JsonAsync<RoleView>();

        HttpClient member = await desk.SignedInAsync();
        Guid memberId = (await (await member.GetAsync("/api/account/me")).JsonAsync<Me>()).Id!.Value;
        (await Post(manager, "/api/people/roles", new PersonRolesRequest(memberId, [role.Id]))).EnsureSuccessStatusCode();
        Assert.Contains("Tester holds", await ProblemAsync(await Post(manager, "/api/people/roles/remove", new RoleIdRequest(role.Id))));

        (await Post(manager, "/api/people/roles", new PersonRolesRequest(memberId, []))).EnsureSuccessStatusCode();
        InvitationCreated invite = await (await Post(manager, "/api/people/invitations", new InviteRequest("Sam", role.Id))).JsonAsync<InvitationCreated>();
        Assert.Contains("invitation", await ProblemAsync(await Post(manager, "/api/people/roles/remove", new RoleIdRequest(role.Id))));

        Guid inviteId = (await (await manager.GetAsync("/api/people")).JsonAsync<PeopleView>()).Invitations.Single(i => i.ForName == "Sam" && i.RoleName == role.Name).Id;
        (await Post(manager, "/api/people/invitations/cancel", new InvitationIdRequest(inviteId))).EnsureSuccessStatusCode();
        (await Post(manager, "/api/people/roles/remove", new RoleIdRequest(role.Id))).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await (await manager.GetAsync("/api/people")).JsonAsync<PeopleView>()).Roles, r => r.Id == role.Id);
        Assert.NotNull(invite.Token);
    }

    [Fact]
    public async Task An_admin_views_as_a_role_and_stops()
    {
        HttpClient admin = await desk.SignedInAsync();
        Guid adminId = (await (await admin.GetAsync("/api/account/me")).JsonAsync<Me>()).Id!.Value;
        using (IServiceScope scope = desk.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            db.PersonRoles.Add(new PersonRole { PersonId = adminId, RoleId = Role.AdminId });
            await db.SaveChangesAsync();
        }
        admin = await SignInAsync(adminId);
        Me me = await (await admin.GetAsync("/api/account/me")).JsonAsync<Me>();
        Assert.True(me.Admin);
        Assert.Null(me.ViewingAs);
        RoleView role = await (await Post(admin, "/api/people/roles/save", new RoleRequest(null, Unique("Readers"), [Permissions.SongsRead]))).JsonAsync<RoleView>();

        (await Post(admin, "/api/account/view-as", new RoleIdRequest(role.Id))).EnsureSuccessStatusCode();
        me = await (await admin.GetAsync("/api/account/me")).JsonAsync<Me>();
        Assert.Equal(role.Name, me.ViewingAs);
        Assert.Equal([Permissions.SongsRead], me.Permissions);
        Assert.True(me.Admin);   // still allowed to stop, and to switch to another role
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/songs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/people")).StatusCode);   // the server holds to it, not only the page
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/songs/settings")).StatusCode);

        (await Post(admin, "/api/account/view-as/stop", new { })).EnsureSuccessStatusCode();
        me = await (await admin.GetAsync("/api/account/me")).JsonAsync<Me>();
        Assert.Null(me.ViewingAs);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/people")).StatusCode);

        // The same hand-set cookie the next test forges does reach the server: for an admin it takes effect.
        var forged = new HttpRequestMessage(HttpMethod.Get, "/api/account/me");
        forged.Headers.Add("Cookie", $"desk.view-as={role.Id}");
        Assert.Equal(role.Name, (await (await admin.SendAsync(forged)).JsonAsync<Me>()).ViewingAs);

        // Viewing as Admin isn't a thing; a role that's gone is not found.
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(admin, "/api/account/view-as", new RoleIdRequest(Role.AdminId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(admin, "/api/account/view-as", new RoleIdRequest(Guid.NewGuid()))).StatusCode);
    }

    [Fact]
    public async Task Only_an_admin_can_view_as_and_a_made_up_cookie_does_nothing()
    {
        // A people manager who isn't an admin is refused.
        HttpClient manager = await desk.SignedInAsync(Permissions.People);
        RoleView role = await (await Post(manager, "/api/people/roles/save", new RoleRequest(null, Unique("Wide"), [Permissions.People, Permissions.Fleet]))).JsonAsync<RoleView>();
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(manager, "/api/account/view-as", new RoleIdRequest(role.Id))).StatusCode);

        // Someone with almost nothing who writes the cookie themselves gets nothing more.
        HttpClient reader = await desk.SignedInAsync(Permissions.SongsRead);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/fleet");
        request.Headers.Add("Cookie", $"desk.view-as={role.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(request)).StatusCode);
        var meRequest = new HttpRequestMessage(HttpMethod.Get, "/api/account/me");
        meRequest.Headers.Add("Cookie", $"desk.view-as={role.Id}");
        Me me = await (await reader.SendAsync(meRequest)).JsonAsync<Me>();
        Assert.Null(me.ViewingAs);
        Assert.Equal([Permissions.SongsRead], me.Permissions);
    }

    static Task<HttpResponseMessage> Post(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }

    async Task<HttpClient> SignInAsync(Guid id)
    {
        HttpClient client = desk.Client();
        (await client.GetAsync($"/test/sign-in/{id}")).EnsureSuccessStatusCode();
        return client;
    }

    async Task<string> StampAsync(Guid id)
    {
        using IServiceScope scope = desk.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<Person>>();
        return (await users.GetSecurityStampAsync((await users.FindByIdAsync(id.ToString()))!));
    }
}
