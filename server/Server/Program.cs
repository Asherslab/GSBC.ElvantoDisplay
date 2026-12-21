// Elvanto Display server: fetches the current run sheet from Elvanto and serves it to the displays
// (small, ready-to-draw JSON), prints it on request, and serves the desk's web UI (Web/, Blazor WASM)
// with its sign-in, people and fleet of screens (docs/desk.md). Keeps the Elvanto key, the PDF work and
// the accounts off the ESP32.
//
// The screens' endpoints below answer a screen's bearer token (Devices/DeviceFlow.cs) or a signed-in
// person; with REQUIRE_DEVICE_AUTH off (until every screen enrols) they also answer anyone, as before.
//
//   GET  /display    the run sheet in the display's format (also what it saves to its SD card)
//   GET  /print.pdf  the printable 3-up run sheet, for checking in a browser
//                    (both GETs take ?at=2026-11-22T17:00+10:00 to show what was current then)
//   POST /print      {"pin": "1234", "copies": 2, "dryRun": false}  prints it (needs PRINT_PIN)
//   POST /dev/unlock {"pin": "12345678"}  checks the code for a display's hidden developer menu
//                    (needs DEV_PIN); the display only shows the menu if this says ok
//   GET  /roster     who is rostered on the service on show and those of the next three weeks (with a
//                    plan), for the display's roster screen, each position with its station's glass ("c"); also takes ?at=
//   GET  /progress   {"service": "<id>", "done": "<item id>"}: the last item marked done on a display
//                    ("" for none), shared by every display; reset when the service changes
//   POST /progress   the same body, from a swipe; 409 (with the current state) if the service has moved on
//   GET  /events     server-sent events, so the displays need not poll: a `data:` line of
//                    {"service", "done", "sheet", "fetched"} on connecting and whenever any of it changes
//                    (sheet is the run sheet's version: fetch /display when it differs), else a ping
//                    comment every 15 s. To an approved screen, also "fw": the version it should install now
//                    ("" for none: up to date, updates off, or a service on), and "cmds": [{"cmd", "id", "arg"}] when
//                    something is asked of it (Devices/DeviceCommands.cs), and "cl": its checklist's version ("" for none):
//                    when it differs from its copy's, it fetches GET /device/checklist (Checklists/ScreenChecklists.cs)
//
// Elvanto is fetched every minute, and every FAST_REFRESH_SECONDS (default 5) from an hour before the
// service until every item is marked done or two hours past its estimated end, whichever is first.
//
//   POST /device/code, /device/token   a screen's enrolment (Devices/DeviceFlow.cs); GET /device/me its identity
//   POST /device/state  an approved screen's report about itself, for the fleet page (Devices/DeviceReport.cs)
//   GET  /device/checklist, POST /device/tick, /device/check   a station screen's checklist (Checklists/ScreenChecklists.cs)
//   POST /device/ack    a screen acknowledging a command it was sent in /events' `cmds` (Devices/DeviceCommands.cs)
//   GET  /device/update what an approved screen should install, if anything; GET /firmware/<sha256>.bin the image
//                    (Firmware/FirmwareReleases.cs)
//   GET  /device/codes  {"salt", "print", "dev"}: salted SHA-256 of PRINT_PIN and DEV_PIN ("" if not set), so an
//                    approved screen checks typed codes itself, without a ~2 s TLS handshake each time
//   /api/roster      the desk roster: Elvanto's, and the plan for what it doesn't have yet (Rosters/)
//   /api/checklists  the checklists: templates, a service's changes, ticks (Checklists/)
//   /api/songs       the song library, copied from ProPresenter's network API (read only) every 30 minutes (Songs/)
//   /api/spectrum    the RF Explorer's live spectrum, through its bridge on the Mac mini (Spectrum/, docs/spectrum.md)
//   /mcp             the MCP endpoint, for an app such as Claude Code acting as a signed-in person, with its OAuth
//                    sign-in (/.well-known/oauth-*, /oauth/register, /oauth/authorize, /oauth/token; Mcp/OAuth.cs)
//   /api/...         the web UI's API (Accounts/Accounts.cs, Devices/DeviceFlow.cs); everything else is the web UI
//
// Configuration (environment): PUBLIC_URL, ConnectionStrings__desk (Postgres), REQUIRE_DEVICE_AUTH, RESET_ACCESS
// (Accounts/DeskOptions.cs), ELVANTO_KEY, PRINT_PIN (4-6 digits), DEV_PIN (4-8 digits), PRINTER_URI (default
// ipps://192.168.2.254:443/ipp/print), PRINT_SIDES (default two-sided-short-edge), FAST_REFRESH_SECONDS, RF_EXPLORER (the
// RF Explorer bridge's host:port, Spectrum/RfExplorer.cs).

using System.Security.Cryptography;
using System.Text.Json;
using GSBC.ElvantoDisplay.Server;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Devices;
using GSBC.ElvantoDisplay.Server.Firmware;
using GSBC.ElvantoDisplay.Server.Mcp;
using GSBC.ElvantoDisplay.Server.Checklists;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var builder = WebApplication.CreateBuilder(args);
var desk = DeskOptions.From(builder.Configuration);
builder.AddDesk(desk);
builder.AddDeviceFlow();
builder.AddDeviceCommands();
builder.AddFirmware();
builder.AddMcpEndpoint();
GSBC.ElvantoDisplay.Server.Rosters.RosterEndpoints.AddRoster(builder);
GSBC.ElvantoDisplay.Server.Songs.SongEndpoints.AddSongs(builder);
GSBC.ElvantoDisplay.Server.Spectrum.SpectrumEndpoints.AddSpectrum(builder);
builder.Services.AddHttpClient<ElvantoClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient<IppPrinter>(c => c.Timeout = TimeSpan.FromSeconds(60))
    // The printer's certificate is self-signed; this client only ever talks to it, on the LAN.
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    });
builder.Services.AddSingleton<RunSheetCache>();
builder.Services.AddSingleton<PrintPinGuard>();
builder.Services.AddSingleton<DevPinGuard>();
builder.Services.AddSingleton<Progress>();
builder.Services.AddSingleton<Changes>();
builder.Services.AddSingleton<GSBC.ElvantoDisplay.Server.Wiki.WikiLinks>();
builder.Services.AddHostedService<GSBC.ElvantoDisplay.Server.Wiki.WikiCleanup>();
builder.Services.AddHostedService<Refresher>();
var app = builder.Build();

// Cloudflare sits in front of the public address and replaces any short Cache-Control (no-cache included) with a
// four-hour one. So every response is either fingerprinted and immutable (the WASM app's files, as MapStaticAssets
// marks them) or no-store, which Cloudflare respects: nothing in between can reach a browser stale.
app.Use((context, next) =>
{
    context.Response.OnStarting(() =>
    {
        if (!context.Response.Headers.CacheControl.ToString().Contains("immutable", StringComparison.Ordinal))
            context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    return next(context);
});

app.UseDesk();
if (app.Environment.IsDevelopment())
    app.UseWebAssemblyDebugging();
// The WASM app's files, _framework/ included, are MapStaticAssets endpoints (below): the fingerprinted names carry
// "immutable" from the build's manifest. No UseBlazorFrameworkFiles: it would answer _framework/ first, as no-cache.
app.UseRouting();
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/healthz", () => "ok");
app.MapAccounts();
app.MapDeviceFlow();
app.MapDeviceReport();
app.MapDeviceCommands();
app.MapFirmware();
app.MapMcpEndpoint();
app.MapChecklists();
GSBC.ElvantoDisplay.Server.Wiki.WikiEndpoints.MapWiki(app);
app.MapScreenChecklists();
GSBC.ElvantoDisplay.Server.Rosters.RosterEndpoints.MapRoster(app);
GSBC.ElvantoDisplay.Server.Songs.SongEndpoints.MapSongs(app);
GSBC.ElvantoDisplay.Server.Spectrum.SpectrumEndpoints.MapSpectrum(app);

// A screen asking who it is: 401 once its token is revoked (or never was), which sends it back to its approval QR code.
app.MapGet("/device/me", async (HttpContext http, GSBC.ElvantoDisplay.Server.Data.DeskDbContext db) =>
    DeviceAuthentication.DeviceId(http.User) is { } id && await db.Devices.FindAsync(id) is { } d
        ? Results.Json(new { device_id = d.Id, name = d.Name, station = d.StationId is { } s ? (await db.Stations.FindAsync(s))?.Name : null })
        : Results.Unauthorized()).RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());

// The print and developer codes, for an approved screen to check typed codes on its own (a request costs the ESP32 a
// ~2 s TLS handshake). Each is hex SHA-256 of "<salt>:<code>", the salt fresh for every response. A 4 to 8 digit code
// is found from its hash in milliseconds, so this answers a screen's token only, never the LAN exemption below:
// anyone on the church WiFi could otherwise read the codes. /print still checks the code itself.
app.MapGet("/device/codes", (IConfiguration config) =>
{
    string salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    string Hash(string key) => config[key] is { Length: > 0 } code
        ? Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{salt}:{code}")))
        : "";
    return Results.Json(new { salt, print = Hash("PRINT_PIN"), dev = Hash("DEV_PIN") });
}).RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());

// The screens' endpoints: a screen's token or a signed-in person. With REQUIRE_DEVICE_AUTH off (until every screen
// enrols), also anyone on the LAN, as before, but never from the internet: the run sheet, roster (people's names)
// and printing aren't public. Cloudflare sets CF-Connecting-IP on everything it forwards, and the tunnel is the
// only way in from outside, so a request without it came from the LAN.
var screens = app.MapGroup("").AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    bool fromInternet = http.Request.Headers.ContainsKey("CF-Connecting-IP");
    return http.User.Identity?.IsAuthenticated == true || (!desk.RequireDeviceAuth && !fromInternet)
        ? await next(context)
        : Results.Json(new { error = "This screen needs approving: it has no token, or its token was revoked." }, statusCode: 401);
});

screens.MapGet("/display", async (DateTimeOffset? at, RunSheetCache cache, ElvantoClient elvanto, IConfiguration config, CancellationToken ct) =>
    (at is { } t ? await elvanto.FetchCurrentAsync(t, ct) : cache.Current) is { } s
        ? Results.Json(DisplayJson(s, config["PRINT_PIN"]?.Length ?? 0))
        : Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503));

screens.MapGet("/roster", async (DateTimeOffset? at, RunSheetCache cache, ElvantoClient elvanto, GSBC.ElvantoDisplay.Server.Data.DeskDbContext db, CancellationToken ct) =>
    (at is { } t ? (await elvanto.FetchAsync(t, ct)).Roster : cache.Current != null ? cache.Roster : null) is { } r
        ? Results.Json(RosterJson(r, await db.Stations.AsNoTracking().Select(s => new { s.Name, s.Colour }).ToDictionaryAsync(s => s.Name, s => s.Colour, ct)))
        : Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503));

screens.MapGet("/print.pdf", async (DateTimeOffset? at, RunSheetCache cache, ElvantoClient elvanto, CancellationToken ct) =>
    (at is { } t ? await elvanto.FetchCurrentAsync(t, ct) : cache.Current) is { } s
        ? Results.File(RunSheetPdf.Render(s), "application/pdf", "run-sheet.pdf")
        : Results.StatusCode(503));

screens.MapGet("/progress", (RunSheetCache cache, Progress progress) =>
    cache.Current is { } s
        ? Results.Json(progress.Get(s))
        : Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503));

screens.MapPost("/progress", (ProgressState req, RunSheetCache cache, Progress progress, Changes changes, ILogger<Program> log) =>
{
    if (cache.Current is not { } s) return Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503);
    var done = req.Done ?? "";
    if (req.Service != s.Id || (done.Length > 0 && !s.Items.Any(i => i.Id == done && !i.Heading)))
        return Results.Json(progress.Get(s), statusCode: 409);
    log.LogInformation("progress {Service}: done through {Item}", s.Name,
        done.Length > 0 ? s.Items.First(i => i.Id == done).Title : "(none)");
    var state = progress.Set(s, done);
    changes.Signal();
    return Results.Json(state);
});

// Held open for as long as the display stays connected. Each wake (a change, or the ping interval) sends
// the state if it differs from what this connection last sent, else a comment line as a keepalive.
screens.MapGet("/events", async (HttpContext http, RunSheetCache cache, Progress progress, Changes changes, IConfiguration config, DeviceSeen seen,
    FleetSignal fleet, FirmwareReleases releases, GSBC.ElvantoDisplay.Server.Data.DeskDbContext db, GSBC.ElvantoDisplay.Server.Wiki.WikiLinks links,
    GSBC.ElvantoDisplay.Server.Rosters.IRosterSource rosters) =>
{
    var ct = http.RequestAborted;
    var device = DeviceAuthentication.DeviceId(http.User);   // an approved screen: online for as long as this stream is open
    http.Response.ContentType = "text/event-stream";
    http.Response.Headers.CacheControl = "no-store";
    http.Response.Headers["X-Accel-Buffering"] = "no";  // for any proxy that would otherwise hold it back
    http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    int pinLength = config["PRINT_PIN"]?.Length ?? 0;
    string? running = FirmwareReleases.RunningVersion(http.Request);
    string? last = null;
    Dictionary<Guid, DateTimeOffset> sent = [];
    while (!ct.IsCancellationRequested)
    {
        var next = changes.Next;  // before reading the state, so a change in between still wakes us
        var nextCommand = fleet.Next;
        var json = JsonSerializer.Serialize(StateJson(cache.Current, progress, pinLength));
        try
        {
            // An approved screen hears which version to run: when it differs from its own, it asks /device/update.
            if (device is { } screen && await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == screen, ct) is { } row)
            {
                var offer = releases.Decide(FirmwareReleases.ChannelOf(row), running, false, ServiceWindow.Live(cache.Current, progress, DateTimeOffset.UtcNow));
                json = $"{json[..^1]},\"fw\":{JsonSerializer.Serialize(offer.Image?.Version ?? "")}}}";
                // Its checklist's version ("" for none): when it differs from its copy's, it fetches /device/checklist.
                var checklist = await ScreenChecklists.ForAsync(db, cache, links, screen, rosters, ct);
                json = $"{json[..^1]},\"cl\":{JsonSerializer.Serialize(checklist?.Version ?? "")}}}";
                // Who it is, as the fleet page names it ("Mixer screen (Mixer)"): it shows it, and changes at once when renamed.
                string? stationName = row.StationId is { } sid ? await db.Stations.AsNoTracking().Where(x => x.Id == sid).Select(x => x.Name).FirstOrDefaultAsync(ct) : null;
                json = $"{json[..^1]},\"me\":{JsonSerializer.Serialize(Html.Ascii(stationName is { Length: > 0 } ? $"{row.Name} ({stationName})" : row.Name))}}}";
            }
            // A command rides in the state line, which then goes even if the state hasn't changed.
            var commands = device is { } id ? await DeviceCommands.DueAsync(db, id, sent, ct) : [];
            var line = commands.Count > 0
                ? $"data: {json[..^1]},\"cmds\":{JsonSerializer.Serialize(commands)}}}\n\n"
                : json != last ? $"data: {json}\n\n" : ": ping\n\n";
            await http.Response.WriteAsync(line, ct);
            await http.Response.Body.FlushAsync(ct);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { break; }
        last = json;
        if (device is { } d) seen.Saw(d);
        await Task.WhenAny(next, nextCommand, Task.Delay(TimeSpan.FromSeconds(15), ct));
    }
});

screens.MapPost("/print", async (PrintRequest req, RunSheetCache cache, PrintPinGuard guard, IppPrinter printer, ILogger<Program> log, CancellationToken ct) =>
{
    var check = guard.Check(req.Pin);
    if (check != null) return Results.Json(new PrintResult(false, check), statusCode: 403);
    if (cache.Current is not { } s) return Results.Json(new PrintResult(false, "No run sheet loaded"), statusCode: 503);
    int copies = Math.Clamp(req.Copies, 1, 20);
    var (ok, status) = await printer.PrintAsync(RunSheetPdf.Render(s), copies, $"Run sheet - {s.Name}", req.DryRun, ct);
    log.LogInformation("print {Copies} x {Service}{Dry}: {Status}", copies, s.Name, req.DryRun ? " (dry run)" : "", status);
    return ok
        ? Results.Json(new PrintResult(true, req.DryRun ? "Printer accepted the job (dry run)" : $"Printing {copies} {(copies == 1 ? "sheet" : "sheets")}"))
        : Results.Json(new PrintResult(false, $"Printer error {status}"), statusCode: 502);
});

screens.MapPost("/dev/unlock", (UnlockRequest req, DevPinGuard guard, ILogger<Program> log) =>
{
    var check = guard.Check(req.Pin);
    log.LogInformation("dev unlock: {Result}", check ?? "ok");
    return check == null
        ? Results.Json(new PrintResult(true, "Unlocked"))
        : Results.Json(new PrintResult(false, check), statusCode: 403);
});

// --- The web UI's live view ------------------------------------------------------------------------------------------
var live = app.MapGroup("/api/live").RequireAuthorization(Accounts.Person);

live.MapGet("", async (RunSheetCache cache, Progress progress, GSBC.ElvantoDisplay.Server.Data.DeskDbContext db) =>
    Results.Json(await LiveView(cache, progress, db)));

// Server-sent events: a `data: changed` line whenever anything the Live page shows may have changed (the browser then
// fetches /api/live), and a comment every 15 s so proxies and the tunnel keep the stream open.
live.MapGet("/stream", async (HttpContext http, Changes changes) =>
{
    var ct = http.RequestAborted;
    http.Response.ContentType = "text/event-stream";
    http.Response.Headers["X-Accel-Buffering"] = "no";
    http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    bool first = true;
    while (!ct.IsCancellationRequested)
    {
        var next = changes.Next;
        try
        {
            await http.Response.WriteAsync(first ? "data: changed\n\n" : ": ping\n\n", ct);
            await http.Response.Body.FlushAsync(ct);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { break; }
        first = false;
        if (await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(15), ct)) == next)
            first = true;   // a change: say so on the next turn of the loop
    }
});

// Anything else under /api or /device is a 404, never the web UI's page.
app.Map("/api/{**rest}", () => Results.NotFound());
app.Map("/device/{**rest}", () => Results.NotFound());
app.MapStaticAssets();
// The web UI's page for every other path: deep links (a reload on /fleet) are the WASM router's to answer.
app.MapFallbackToFile("index.html");

await Accounts.StartAsync(app);
app.Run();

// The display's format (the same JSON it keeps as its saved copy). Its fonts are 7-bit ASCII.
// pin_length tells the keypad how many digits to ask for (0: printing not set up).
static object DisplayJson(RunSheet s, int pinLength) => new
{
    version = SheetVersion(s, pinLength),
    pin_length = pinLength,
    service = s.Id,
    name = Html.Ascii(s.Name),
    start = s.Start.ToUnixTimeSeconds(),
    total = s.Items.Where(i => i.When != "before").Sum(i => i.DurationSec),
    fetched = s.Fetched.ToUnixTimeSeconds(),
    items = s.Items.Select(i => new
    {
        id = i.Id,
        h = i.Heading,
        when = i.When,
        title = Html.Ascii(i.Title),
        song = Html.Ascii(i.SongLine),
        // A song's note is its song line, so only other items show notes.
        desc = i.Arrangement != null || i.SongLine.Length > 0
            ? ""
            : Html.Ascii(string.Join("\n", i.Notes.Select(p => string.Concat(p.Select(x => x.Text))))),
        dur = i.DurationSec,
        start = i.Start.ToUnixTimeSeconds(),
    }),
};

// Changes whenever anything in the run sheet does (bar the fetch time), so a display can tell from
// /events whether its copy is current.
static string SheetVersion(RunSheet s, int pinLength) =>
    Convert.ToHexString(SHA1.HashData(JsonSerializer.SerializeToUtf8Bytes(new { s = s with { Fetched = default }, pinLength })))[..16];

// What /events reports. fetched: when the server last heard from Elvanto (the display's "updated" time).
static object StateJson(RunSheet? s, Progress progress, int pinLength) => s != null
    ? new { service = s.Id, done = progress.Get(s).Done ?? "", sheet = SheetVersion(s, pinLength), fetched = s.Fetched.ToUnixTimeSeconds() }
    : new { service = "", done = "", sheet = "", fetched = 0L };

// The Live page's view. A screen counts as online if it was heard from in the last two minutes (its events stream pings
// every 15 s, and DeviceSeen writes at most once a minute).
static async Task<GSBC.ElvantoDisplay.Contracts.LiveView> LiveView(RunSheetCache cache, Progress progress, GSBC.ElvantoDisplay.Server.Data.DeskDbContext db)
{
    var since = DateTimeOffset.UtcNow.AddMinutes(-2);
    var devices = await db.Devices.Where(d => d.RevokedAt == null).OrderBy(d => d.Name).Select(d => new { d.Name, d.LastSeenAt }).ToListAsync();
    var stations = await db.Stations.OrderBy(x => x.Order)
        .Select(x => new GSBC.ElvantoDisplay.Contracts.StationView(x.Id, x.Name, x.Kind, x.Order, x.Colour)).ToListAsync();
    var s = cache.Current;
    var service = s is null ? null : new GSBC.ElvantoDisplay.Contracts.LiveService(s.Id, s.Name, s.Start,
        progress.Get(s).Done is { Length: > 0 } done ? done : null,
        [.. s.Items.Select(i => new GSBC.ElvantoDisplay.Contracts.LiveItem(i.Id, i.Heading, i.When, i.Title, i.SongLine,
            i.Arrangement != null || i.SongLine.Length > 0 ? "" : string.Join("\n", i.Notes.Select(p => string.Concat(p.Select(x => x.Text)))),
            i.DurationSec, i.Start))]);
    return new GSBC.ElvantoDisplay.Contracts.LiveView(service, cache.Error, s?.Fetched, devices.Count(d => d.LastSeenAt >= since), devices.Count,
        [.. devices.Where(d => !(d.LastSeenAt >= since)).Select(d => new GSBC.ElvantoDisplay.Contracts.OfflineScreen(d.Name, d.LastSeenAt))], stations);
}

// One position per entry, in Elvanto's order; the display starts a heading wherever g changes.
// Names are one per line.
// c: the glass of the station a position is named like ("Live Stream" and "Mixer - Trainee" too), "#rrggbb"; "" if none.
static object RosterJson(List<RosterService> roster, Dictionary<string, string> stations)
{
    Dictionary<string, string> glass = stations.GroupBy(s => GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(s.Key)).ToDictionary(g => g.Key, g => g.First().Value);
    return new
    {
        services = roster.Select(s => new
        {
            name = Html.Ascii(s.Name),
            start = s.Start.ToUnixTimeSeconds(),
            positions = s.Positions.Select(p => new
            {
                g = Html.Ascii(p.Group),
                p = Html.Ascii(p.Position),
                n = Html.Ascii(string.Join("\n", p.Names)),
                c = glass.GetValueOrDefault(GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Base(p.Position)), ""),
            }),
        }),
    };
}

record ProgressState(string Service, string? Done);
record PrintRequest(string Pin, int Copies = 1, bool DryRun = false);
record PrintResult(bool Ok, string Message);
record UnlockRequest(string Pin);

class RunSheetCache
{
    public volatile RunSheet? Current;
    public volatile List<RosterService> Roster = [];
    public volatile string? Error;
}

/// <summary>
/// How far through the service the displays have got: the last item swiped done (everything above it
/// counts as done too). In memory, so a server restart clears it; it belongs to one service and reads
/// as nothing done once the run sheet moves on.
/// </summary>
class Progress
{
    readonly object _lock = new();
    string _service = "", _done = "";

    public ProgressState Get(RunSheet s)
    {
        lock (_lock) return new(s.Id, _service == s.Id ? _done : "");
    }

    public ProgressState Set(RunSheet s, string done)
    {
        lock (_lock)
        {
            _service = s.Id;
            _done = done;
            return new(s.Id, done);
        }
    }
}

/// <summary>Wakes the /events streams when anything they report may have changed.</summary>
class Changes
{
    TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Next => Volatile.Read(ref _next).Task;

    public void Signal() =>
        Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

class Refresher(ElvantoClient elvanto, RunSheetCache cache, Progress progress, Changes changes, IConfiguration config,
    IServiceScopeFactory scopes, ILogger<Refresher> log) : BackgroundService
{
    static readonly TimeSpan Slow = TimeSpan.FromMinutes(1);
    string _typesSeen = "";

    // The service types Elvanto shows, kept so checklist templates can be made for them. Only when they change.
    async Task RememberTypesAsync(Schedule sched, CancellationToken ct)
    {
        List<ServiceType> types = [.. sched.Roster.Select(r => r.Type).Append(sched.Current?.Type).OfType<ServiceType>().DistinctBy(t => t.Id).OrderBy(t => t.Id)];
        string seen = string.Join('|', types.Select(t => t.Id + ":" + t.Name));
        if (seen == _typesSeen) return;
        try
        {
            using var scope = scopes.CreateScope();
            await Checklists.RememberTypesAsync(scope.ServiceProvider.GetRequiredService<GSBC.ElvantoDisplay.Server.Data.DeskDbContext>(), types, ct);
            _typesSeen = seen;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "couldn't save the service types");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var fast = TimeSpan.FromSeconds(Math.Max(5, config.GetValue("FAST_REFRESH_SECONDS", 5)));
        bool wasFast = false;
        for (;;)
        {
            try
            {
                var sched = await elvanto.FetchAsync(DateTimeOffset.UtcNow, ct);
                cache.Roster = sched.Roster;
                cache.Current = sched.Current;
                cache.Error = cache.Current == null ? "No upcoming service with a plan" : null;
                await RememberTypesAsync(sched, ct);
            }
            // Not `e is not OperationCanceledException`: HttpClient's own timeout is a TaskCanceledException, and letting
            // it out stopped the whole server (2026-12-13, Elvanto slow for 30 s). Only shutting down ends the loop.
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Keep serving the last good sheet.
                cache.Error = e.Message;
                log.LogWarning(e, "Elvanto fetch failed");
            }
            changes.Signal();
            bool isFast = ServiceWindow.Live(cache.Current, progress, DateTimeOffset.UtcNow);
            if (isFast != wasFast) log.LogInformation("refreshing every {Interval}", isFast ? fast : Slow);
            wasFast = isFast;
            await Task.Delay(isFast ? fast : Slow, ct);
        }
    }
}

static class ServiceWindow
{
    /// <summary>
    /// The service is on, or about to be: from an hour before its start until every item is marked done, or
    /// two hours past Elvanto's estimate of its end (the start plus the items' durations, "before" items
    /// aside: a rough guess), whichever comes first. Elvanto is fetched fast then, and screens aren't updated.
    /// </summary>
    public static bool Live(RunSheet? s, Progress progress, DateTimeOffset now)
    {
        if (s == null || now < s.Start.AddHours(-1)) return false;
        var estEnd = s.Start.AddSeconds(s.Items.Where(i => i.When != "before").Sum(i => i.DurationSec));
        if (now >= estEnd.AddHours(2)) return false;
        var last = s.Items.LastOrDefault(i => !i.Heading);
        return last == null || progress.Get(s).Done != last.Id;
    }
}

class PrintPinGuard(IConfiguration config) : PinGuard(config, "PRINT_PIN", "Printing is not set up");
class DevPinGuard(IConfiguration config) : PinGuard(config, "DEV_PIN", "Developer menu is not set up");

/// <summary>Checks a code from the config key, with a lockout after repeated wrong guesses.</summary>
abstract class PinGuard(IConfiguration config, string key, string notSetUp)
{
    const int MaxFailures = 5;
    static readonly TimeSpan Lockout = TimeSpan.FromMinutes(10);
    readonly object _lock = new();
    int _failures;
    DateTimeOffset _lockedUntil;

    public string? Check(string? pin)
    {
        var expected = config[key];
        if (string.IsNullOrEmpty(expected)) return notSetUp;
        lock (_lock)
        {
            if (DateTimeOffset.UtcNow < _lockedUntil) return "Too many wrong codes, try again later";
            if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(pin ?? ""), System.Text.Encoding.UTF8.GetBytes(expected)))
            {
                _failures = 0;
                return null;
            }
            if (++_failures >= MaxFailures)
            {
                _failures = 0;
                _lockedUntil = DateTimeOffset.UtcNow + Lockout;
            }
            return "Wrong code";
        }
    }
}

// Visible to WebApplicationFactory in the tests.
public partial class Program;
