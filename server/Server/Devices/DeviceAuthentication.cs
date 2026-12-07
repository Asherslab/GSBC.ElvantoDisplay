using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GSBC.ElvantoDisplay.Server.Devices;

/// <summary>
/// A screen's identity: <c>Authorization: Bearer &lt;token&gt;</c>, the token it collected when it was approved
/// (<see cref="DeviceFlow"/>). The token is looked up by its hash; a revoked screen's hash is gone, so it fails at once.
/// </summary>
public sealed class DeviceAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    DeskDbContext db, DeviceSeen seen)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Device";

    /// <summary>Picks <see cref="SchemeName"/> for a bearer token and the session cookie otherwise.</summary>
    public const string Smart = "Smart";

    public const string DeviceIdClaim = "device:id";
    public const string StationIdClaim = "device:station";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
            return AuthenticateResult.NoResult();
        string token = header["Bearer ".Length..].Trim();
        if (token.Length is < 20 or > 100)
            return AuthenticateResult.Fail("Not a screen token.");

        string hash = Tokens.Hash(token);
        var device = await db.Devices.AsNoTracking()
            .Where(d => d.TokenHash == hash && d.RevokedAt == null)
            .Select(d => new { d.Id, d.Name, d.StationId })
            .FirstOrDefaultAsync(Context.RequestAborted);
        if (device is null)
            return AuthenticateResult.Fail("This screen's token is not one the server knows (revoked, or replaced by a newer approval).");

        seen.Saw(device.Id);
        List<Claim> claims = [new(DeviceIdClaim, device.Id.ToString()), new(ClaimTypes.Name, device.Name)];
        if (device.StationId is { } station)
            claims.Add(new Claim(StationIdClaim, station.ToString()));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
    }

    /// <summary>The screen behind a request, or null for a person or nobody.</summary>
    public static Guid? DeviceId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(DeviceIdClaim), out Guid id) ? id : null;
}

/// <summary>
/// When each screen was last heard from, for the fleet page. Held in memory and written to the database at most once a
/// minute per screen, so a screen's every request (and its five-second polls during a service) costs no write.
/// </summary>
public sealed class DeviceSeen(IServiceScopeFactory scopes, FleetSignal signal, ILogger<DeviceSeen> log)
{
    static readonly TimeSpan WriteEvery = TimeSpan.FromMinutes(1);
    readonly ConcurrentDictionary<Guid, DateTimeOffset> _written = new();

    public void Saw(Guid device)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_written.TryGetValue(device, out DateTimeOffset last) && now - last < WriteEvery)
            return;
        _written[device] = now;
        _ = Task.Run(async () =>
        {
            try
            {
                using IServiceScope scope = scopes.CreateScope();
                DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
                await db.Devices.Where(d => d.Id == device).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now));
                signal.Signal();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "couldn't record when screen {Device} was last seen", device);
            }
        });
    }
}
