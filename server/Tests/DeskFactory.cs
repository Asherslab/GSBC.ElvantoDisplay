using System.Net.Http.Json;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Firmware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>
/// The real server against a throwaway Postgres (Docker). Passkeys can't be made in a test, so a test-only route signs a
/// person in directly: <c>GET /test/sign-in/{id}</c> sets the same session cookie a passkey sign-in would.
/// </summary>
public sealed class DeskFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string PublicUrl = "https://desk.test";
    public const string PrintPin = "4821";
    public const string WebhookSecret = "test-webhook-secret";

    /// <summary>The releases the server sees, in place of GitHub's.</summary>
    public FakeReleases Releases { get; } = new();

    /// <summary>Elvanto's rosters and teams, as a test sets them, for the roster planner.</summary>
    public FakeRoster Roster { get; } = new();

    readonly PostgreSqlContainer _db = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();

    public async ValueTask InitializeAsync()
    {
        await _db.StartAsync();
        _ = Server;   // start the app: it migrates the database
    }

    public new async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _db.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseStaticWebAssets();   // the web UI (Web) as the build left it, as in Development
        builder.UseSetting("PUBLIC_URL", PublicUrl);
        builder.UseSetting("ELVANTO_KEY", "test");
        builder.UseSetting("PRINT_PIN", PrintPin);
        builder.UseSetting("GITHUB_WEBHOOK_SECRET", WebhookSecret);
        builder.UseSetting("ConnectionStrings:desk", _db.GetConnectionString());
        builder.ConfigureServices(s =>
        {
            s.AddTransient<IStartupFilter, SignInRoute>();
            s.AddSingleton<IReleaseSource>(Releases);   // never GitHub
            s.AddSingleton<GSBC.ElvantoDisplay.Server.Rosters.IRosterSource>(Roster);   // never Elvanto
        });
    }

    /// <summary>A client on the public address, cookies kept, redirects not followed.</summary>
    public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(PublicUrl), AllowAutoRedirect = false });

    /// <summary>A new person with the given permissions (in a role of their own), signed in on a new client.</summary>
    public async Task<HttpClient> SignedInAsync(params string[] permissions)
    {
        Guid id;
        using (IServiceScope scope = Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<Person>>();
            var person = new Person { UserName = $"p{Guid.NewGuid():N}", DisplayName = "Tester", JoinedAt = DateTimeOffset.UtcNow };
            (await users.CreateAsync(person)).Succeeded.ShouldBeTrue();
            var role = new Role { Id = Guid.NewGuid(), Name = $"r{Guid.NewGuid():N}"[..20], Permissions = [.. permissions] };
            db.DeskRoles.Add(role);
            db.PersonRoles.Add(new PersonRole { PersonId = person.Id, RoleId = role.Id });
            await db.SaveChangesAsync();
            id = person.Id;
        }
        HttpClient client = Client();
        (await client.GetAsync($"/test/sign-in/{id}")).EnsureSuccessStatusCode();
        return client;
    }

    sealed class SignInRoute : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, go) =>
            {
                if (http.Request.Path.StartsWithSegments("/test/sign-in", out PathString rest) && Guid.TryParse(rest.Value?.Trim('/'), out Guid id))
                {
                    var users = http.RequestServices.GetRequiredService<UserManager<Person>>();
                    var signIn = http.RequestServices.GetRequiredService<SignInManager<Person>>();
                    await signIn.SignInAsync((await users.FindByIdAsync(id.ToString()))!, isPersistent: false);
                    return;
                }
                await go();
            });
            next(app);
        };
    }
}

static class Should
{
    public static void ShouldBeTrue(this bool value) => Assert.True(value);

    public static async Task<T> JsonAsync<T>(this HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<T>())!;
}

/// <summary>GitHub's releases, as a test sets them. Bytes: each release's firmware.bin.</summary>
public sealed class FakeReleases : IReleaseSource
{
    public List<Release> List { get; } = [];
    public Dictionary<string, byte[]> Bytes { get; } = [];

    public Release Add(string version, bool prerelease, DateTimeOffset published, bool wrongDigest = false)
    {
        byte[] bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096);
        string sha = wrongDigest ? new string('0', 64) : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        Release r = new(version, prerelease, published, $"https://example.test/{version}/firmware.bin", bytes.Length, sha);
        lock (List) { List.Add(r); Bytes[version] = bytes; }
        return r;
    }

    public Task<List<Release>> ListAsync(CancellationToken ct) { lock (List) return Task.FromResult(List.ToList()); }

    public Task<byte[]> DownloadAsync(Release release, CancellationToken ct) { lock (List) return Task.FromResult(Bytes[release.Version]); }
}

/// <summary>Elvanto's services and department members, as a test sets them.</summary>
public sealed class FakeRoster : GSBC.ElvantoDisplay.Server.Rosters.IRosterSource
{
    public GSBC.ElvantoDisplay.Server.Rosters.RosterData Data { get; set; } = new([], [], DateTimeOffset.UtcNow.AddMonths(-6), DateTimeOffset.UtcNow);

    /// <summary>Set: Elvanto can't be read.</summary>
    public Exception? Fail { get; set; }

    public Task<GSBC.ElvantoDisplay.Server.Rosters.RosterData> GetAsync(bool fresh = false, CancellationToken ct = default) =>
        Fail is { } e ? Task.FromException<GSBC.ElvantoDisplay.Server.Rosters.RosterData>(e) : Task.FromResult(Data);

    public GSBC.ElvantoDisplay.Server.Rosters.RosterData? Cached => Fail is null ? Data : null;
}
