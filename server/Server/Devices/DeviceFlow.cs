using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Devices;

/// <summary>
/// Approving a screen (docs/desk.md, "Screens: device flow"), in the shape of the OAuth device flow (RFC 8628) without an
/// OAuth server:
/// <list type="number">
/// <item>The screen POSTs <c>/device/code</c> with its MAC and gets a device code (secret, kept on the screen) and a user
/// code it shows as text and a QR code of <c>verification_uri_complete</c>.</item>
/// <item>Someone with <see cref="Permissions.Fleet"/> opens that link, sees the screen's MAC and the code, chooses a
/// station and a name, and approves (<c>/api/fleet/approve</c>).</item>
/// <item>Meanwhile the screen polls <c>/device/token</c> every <see cref="Interval"/> and, once approved, collects its
/// token, once. Only the token's hash is stored.</item>
/// </list>
/// A screen already in the fleet (same MAC) is approved as itself: same record, new token, and the old token stops working
/// at that moment, so a copy of it on a lost card dies with the re-approval.
/// </summary>
public static partial class DeviceFlow
{
    public const string RateLimit = "enrol";

    /// <summary>How long a code stays usable: long enough to find a phone and sign in.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>How often the screen may ask for its token.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>At most this many codes wait at once: the endpoint is public, so the table can't be filled from outside.</summary>
    public const int MaxPending = 50;

    /// <summary>RFC 8628's suggestion: consonants only, so a code never spells a word and no letter looks like a digit.</summary>
    const string Alphabet = "BCDFGHJKLMNPQRSTVWXZ";

    public static void AddDeviceFlow(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<DeviceSeen>();
        builder.Services.Configure<RateLimiterOptions>(o =>
            // Screens ask for a code once at enrolment and poll every five seconds while it waits: a couple of screens at a time.
            o.AddFixedWindowLimiter(RateLimit, l => { l.PermitLimit = 60; l.Window = TimeSpan.FromMinutes(1); l.QueueLimit = 0; }));
    }

    public static string NewUserCode() => string.Create(8, 0, (span, _) =>
    {
        for (int i = 0; i < span.Length; i++)
            span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
    });

    /// <summary>"WXYZBCDF" as people read it: "WXYZ-BCDF".</summary>
    public static string Show(string userCode) => userCode.Length == 8 ? $"{userCode[..4]}-{userCode[4..]}" : userCode;

    /// <summary>What a person typed or the link carried, as stored: upper case, letters only.</summary>
    public static string Normalise(string? userCode) => new([.. (userCode ?? "").ToUpperInvariant().Where(char.IsAsciiLetter)]);

    /// <summary>A MAC as stored ("AA:BB:CC:DD:EE:FF"), or null if it isn't one.</summary>
    public static string? Mac(string? mac)
    {
        string hex = new([.. (mac ?? "").ToUpperInvariant().Where(char.IsAsciiHexDigit)]);
        return hex.Length == 12 && MacShape().IsMatch(mac ?? "") ? string.Join(':', hex.Chunk(2).Select(c => new string(c))) : null;
    }

    [GeneratedRegex("^[0-9A-Fa-f]{2}([:-]?[0-9A-Fa-f]{2}){5}$")]
    private static partial Regex MacShape();

    public static void MapDeviceFlow(this WebApplication app)
    {
        DeskOptions desk = app.Services.GetRequiredService<DeskOptions>();

        // --- The screen's half: public, rate-limited ------------------------------------------------------------------
        app.MapPost("/device/code", async (CodeRequest request, DeskDbContext db) =>
        {
            if (Mac(request.Mac) is not { } mac)
                return Results.Json(new OAuthError("invalid_request", "mac is not a MAC address"), statusCode: StatusCodes.Status400BadRequest);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // A screen that asks again (it restarted while waiting) replaces its own waiting code.
            await db.DeviceCodes.Where(c => c.Mac == mac && c.Status == DeviceCodeStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, now));
            await db.DeviceCodes.Where(c => c.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync();
            if (await db.DeviceCodes.CountAsync(c => c.Status == DeviceCodeStatus.Pending && c.ExpiresAt > now) >= MaxPending)
                return Results.Json(new OAuthError("slow_down", "too many screens waiting to be approved"), statusCode: StatusCodes.Status429TooManyRequests);

            string deviceCode = Tokens.New();
            string userCode = NewUserCode();
            db.DeviceCodes.Add(new DeviceCode
            {
                Id = Guid.CreateVersion7(), DeviceCodeHash = Tokens.Hash(deviceCode), UserCode = userCode, Mac = mac,
                Firmware = Clip(request.Firmware, 40), Status = DeviceCodeStatus.Pending, CreatedAt = now, ExpiresAt = now + Lifetime,
            });
            await db.SaveChangesAsync();

            Uri verify = new(desk.PublicUrl, "approve");
            return Results.Json(new CodeResponse(deviceCode, Show(userCode), verify.ToString(), $"{verify}?code={Show(userCode)}",
                (int)Lifetime.TotalSeconds, (int)Interval.TotalSeconds));
        }).RequireRateLimiting(RateLimit);

        app.MapPost("/device/token", async (TokenPoll request, DeskDbContext db, ILogger<DeviceCode> log) =>
        {
            string hash = Tokens.Hash(request.DeviceCode ?? "");
            DeviceCode? code = await db.DeviceCodes.FirstOrDefaultAsync(c => c.DeviceCodeHash == hash);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (code is null || code.Status == DeviceCodeStatus.Collected)
                return Error("invalid_grant");
            if (code.Status == DeviceCodeStatus.Denied)
                return Error("access_denied");
            if (code.Status == DeviceCodeStatus.Pending && now >= code.ExpiresAt)
                return Error("expired_token");

            bool tooSoon = code.LastPolledAt is { } last && now - last < Interval - TimeSpan.FromSeconds(1);
            code.LastPolledAt = now;
            if (code.Status == DeviceCodeStatus.Pending)
            {
                await db.SaveChangesAsync();
                return Error(tooSoon ? "slow_down" : "authorization_pending");
            }

            // Approved: hand over the token, once.
            Device? device = await db.Devices.FirstOrDefaultAsync(d => d.Id == code.DeviceId);
            if (device is null || device.RevokedAt is not null)
                return Error("access_denied");
            string token = Tokens.New();
            device.TokenHash = Tokens.Hash(token);
            code.Status = DeviceCodeStatus.Collected;
            await db.SaveChangesAsync();
            Station? station = device.StationId is { } sid ? await db.Stations.FindAsync(sid) : null;
            log.LogInformation("screen {Name} ({Mac}) collected its token", device.Name, device.Mac);
            return Results.Json(new TokenResponse(token, "Bearer", device.Id, device.Name, station?.Name, StationKindName(station)));
        }).RequireRateLimiting(RateLimit);

        // --- The person's half: the fleet --------------------------------------------------------------------------------
        RouteGroupBuilder fleet = app.MapGroup("/api/fleet").RequireAuthorization(Permissions.Policy(Permissions.Fleet));

        fleet.MapGet("", async (DeskDbContext db, Firmware.FirmwareReleases releases) => Results.Ok(new FleetView(
            await DeviceViews(db, db.Devices.OrderBy(d => d.Name), releases),
            [.. (await db.Stations.OrderBy(s => s.Order).ToListAsync()).Select(s => new StationView(s.Id, s.Name, s.Kind, s.Order, s.Colour))])));

        fleet.MapGet("/pending/{userCode}", async (string userCode, DeskDbContext db, Firmware.FirmwareReleases releases) =>
        {
            string normal = Normalise(userCode);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DeviceCode? code = await db.DeviceCodes.FirstOrDefaultAsync(c => c.UserCode == normal && c.Status == DeviceCodeStatus.Pending && c.ExpiresAt > now);
            if (code is null)
                return Results.Json(new Problem("No screen is waiting with that code. Codes last 15 minutes: check the screen for its current one."),
                    statusCode: StatusCodes.Status404NotFound);
            DeviceView? known = (await DeviceViews(db, db.Devices.Where(d => d.Mac == code.Mac), releases)).FirstOrDefault();
            return Results.Ok(new PendingDeviceView(Show(code.UserCode), code.Mac, code.Firmware, code.CreatedAt, code.ExpiresAt, known));
        });

        fleet.MapPost("/approve", async (ApproveDeviceRequest request, HttpContext http, DeskDbContext db, FleetSignal signal, Firmware.FirmwareReleases releases, ILogger<DeviceCode> log) =>
        {
            string name = Names.Normalise(request.Name);
            if (Names.Problem(name) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest);
            if (request.StationId is { } sid && !await db.Stations.AnyAsync(s => s.Id == sid))
                return Results.Json(new Problem("That station no longer exists."), statusCode: StatusCodes.Status400BadRequest);
            string normal = Normalise(request.UserCode);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DeviceCode? code = await db.DeviceCodes.FirstOrDefaultAsync(c => c.UserCode == normal && c.Status == DeviceCodeStatus.Pending && c.ExpiresAt > now);
            if (code is null)
                return Results.Json(new Problem("That code has expired or was already used. Check the screen for its current one."),
                    statusCode: StatusCodes.Status404NotFound);
            if (await db.Devices.AnyAsync(d => d.Name == name && d.Mac != code.Mac))
                return Results.Json(new Problem($"Another screen is already called {name}."), statusCode: StatusCodes.Status400BadRequest);

            Device device = await db.Devices.FirstOrDefaultAsync(d => d.Mac == code.Mac)
                ?? db.Devices.Add(new Device { Id = Guid.CreateVersion7(), Mac = code.Mac }).Entity;
            device.Name = name;
            device.StationId = request.StationId;
            device.Firmware = code.Firmware ?? device.Firmware;
            device.TokenHash = null;   // an earlier token for this screen stops working now
            device.RevokedAt = null;
            device.ApprovedAt = now;
            device.ApprovedBy = Accounts.Accounts.PersonId(http.User);
            code.Status = DeviceCodeStatus.Approved;
            code.DeviceId = device.Id;
            await db.SaveChangesAsync();
            log.LogInformation("screen {Name} ({Mac}) approved by {Person}", name, code.Mac, http.User.Identity?.Name);
            signal.Signal();
            return Results.Ok((await DeviceViews(db, db.Devices.Where(d => d.Id == device.Id), releases)).Single());
        });

        fleet.MapPost("/deny", async (UserCodeRequest request, DeskDbContext db) =>
        {
            string normal = Normalise(request.UserCode);
            int denied = await db.DeviceCodes.Where(c => c.UserCode == normal && c.Status == DeviceCodeStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, DeviceCodeStatus.Denied));
            return denied > 0 ? Results.Ok() : Results.NotFound();
        });

        fleet.MapPost("/update", async (UpdateDeviceRequest request, DeskDbContext db, FleetSignal signal) =>
        {
            string name = Names.Normalise(request.Name);
            if (Names.Problem(name) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest);
            if (await db.Devices.FindAsync(request.DeviceId) is not { } device)
                return Results.NotFound();
            if (request.StationId is { } sid && !await db.Stations.AnyAsync(s => s.Id == sid))
                return Results.Json(new Problem("That station no longer exists."), statusCode: StatusCodes.Status400BadRequest);
            if (await db.Devices.AnyAsync(d => d.Name == name && d.Id != device.Id))
                return Results.Json(new Problem($"Another screen is already called {name}."), statusCode: StatusCodes.Status400BadRequest);
            device.Name = name;
            device.StationId = request.StationId;
            await db.SaveChangesAsync();
            signal.Signal();   // its event stream says so now: a new station's checklist, its new name
            return Results.Ok();
        });

        // The screen's token stops working at once; the screen shows its approval QR code again at its next request.
        fleet.MapPost("/revoke", async (DeviceIdRequest request, DeskDbContext db, FleetSignal signal) =>
        {
            int revoked = await db.Devices.Where(d => d.Id == request.DeviceId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.TokenHash, (string?)null).SetProperty(d => d.RevokedAt, DateTimeOffset.UtcNow));
            signal.Signal();
            return revoked > 0 ? Results.Ok() : Results.NotFound();
        });

        fleet.MapPost("/remove", async (DeviceIdRequest request, DeskDbContext db) =>
            await db.Devices.Where(d => d.Id == request.DeviceId).ExecuteDeleteAsync() > 0 ? Results.Ok() : Results.NotFound());
    }

    internal static async Task<List<DeviceView>> DeviceViews(DeskDbContext db, IQueryable<Device> devices, Firmware.FirmwareReleases releases)
    {
        Dictionary<Guid, string> people = await db.Users.ToDictionaryAsync(p => p.Id, p => p.DisplayName);
        Dictionary<Guid, CommandView> commands = await DeviceCommands.LatestAsync(db, people);
        return [.. (await devices.ToListAsync()).Select(d => new DeviceView(d.Id, d.Name, d.Mac, d.StationId, d.Firmware, d.ApprovedAt,
            d.ApprovedBy is { } by && people.TryGetValue(by, out string? who) ? who : null, d.LastSeenAt, d.RevokedAt is not null,
            d.State is { } s ? new ScreenStateView(s.At, s.Channel, s.Path, s.Rssi, s.Ssid, s.UptimeSec, s.Reset, s.Sd, s.SdGb,
                s.Heap, s.HeapLowest, s.HeapLargest, s.Psram, s.Bssid, s.WifiChannel, s.FetchFails, s.FetchErr) : null,
            d.Channel, commands.GetValueOrDefault(d.Id), releases.Target(Firmware.FirmwareReleases.ChannelOf(d))?.Version))];
    }

    private static string? StationKindName(Station? station) => station?.Kind switch
    {
        StationKind.Checklist => "checklist",
        StationKind.Overview => "overview",
        _ => null,
    };

    private static string? Clip(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    private static IResult Error(string error) => Results.Json(new OAuthError(error, null), statusCode: StatusCodes.Status400BadRequest);

    // The screen's JSON, in RFC 8628's snake_case.
    public sealed record CodeRequest(string? Mac, string? Firmware);

    public sealed record CodeResponse(
        [property: JsonPropertyName("device_code")] string DeviceCode,
        [property: JsonPropertyName("user_code")] string UserCode,
        [property: JsonPropertyName("verification_uri")] string VerificationUri,
        [property: JsonPropertyName("verification_uri_complete")] string VerificationUriComplete,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("interval")] int Interval);

    public sealed record TokenPoll([property: JsonPropertyName("device_code")] string? DeviceCode);

    public sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("token_type")] string TokenType,
        [property: JsonPropertyName("device_id")] Guid DeviceId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("station")] string? Station,
        [property: JsonPropertyName("station_kind")] string? StationKind);

    public sealed record OAuthError(
        [property: JsonPropertyName("error")] string Error,
        [property: JsonPropertyName("error_description")] string? Description);
}
