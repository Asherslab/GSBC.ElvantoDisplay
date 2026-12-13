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
