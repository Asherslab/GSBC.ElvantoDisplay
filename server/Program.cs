// Elvanto Display server: fetches the current run sheet from Elvanto and serves it to the display
// (small, ready-to-draw JSON over plain HTTP on the LAN), and prints it on request. Keeps the
// Elvanto key, the HTTPS and the PDF work off the ESP32.
//
//   GET  /display    the run sheet in the display's format (also what it saves to its SD card)
//   GET  /print.pdf  the printable 3-up run sheet, for checking in a browser
//                    (both GETs take ?at=2026-11-22T17:00+10:00 to show what was current then)
//   POST /print      {"pin": "1234", "copies": 2, "dryRun": false}  prints it (needs PRINT_PIN)
//   GET  /roster     who is rostered on the service on show and those of the next three weeks (with a
//                    plan), for the display's roster screen; also takes ?at=
//   GET  /progress   {"service": "<id>", "done": "<item id>"}: the last item marked done on a display
//                    ("" for none), shared by every display; reset when the service changes
//   POST /progress   the same body, from a swipe; 409 (with the current state) if the service has moved on
//
// Configuration (environment): ELVANTO_KEY, PRINT_PIN (4-6 digits), PRINTER_URI (default
// ipps://192.168.2.254:443/ipp/print), PRINT_SIDES (default two-sided-short-edge).

using GSBC.ElvantoDisplay.Server;

QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient<ElvantoClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient<IppPrinter>(c => c.Timeout = TimeSpan.FromSeconds(60))
    // The printer's certificate is self-signed; this client only ever talks to it, on the LAN.
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    });
builder.Services.AddSingleton<RunSheetCache>();
builder.Services.AddSingleton<PinGuard>();
builder.Services.AddSingleton<Progress>();
builder.Services.AddHostedService<Refresher>();
var app = builder.Build();

app.MapGet("/healthz", () => "ok");

app.MapGet("/display", async (DateTimeOffset? at, RunSheetCache cache, ElvantoClient elvanto, IConfiguration config, CancellationToken ct) =>
    (at is { } t ? await elvanto.FetchCurrentAsync(t, ct) : cache.Current) is { } s
        ? Results.Json(DisplayJson(s, config["PRINT_PIN"]?.Length ?? 0))
        : Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503));

app.MapGet("/roster", async (DateTimeOffset? at, RunSheetCache cache, ElvantoClient elvanto, CancellationToken ct) =>
    (at is { } t ? (await elvanto.FetchAsync(t, ct)).Roster : cache.Current != null ? cache.Roster : null) is { } r
        ? Results.Json(RosterJson(r))
        : Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503));

app.MapGet("/print.pdf", async (DateTimeOffset? at, RunSheetCache cache, ElvantoClient elvanto, CancellationToken ct) =>
    (at is { } t ? await elvanto.FetchCurrentAsync(t, ct) : cache.Current) is { } s
        ? Results.File(RunSheetPdf.Render(s), "application/pdf", "run-sheet.pdf")
        : Results.StatusCode(503));

app.MapGet("/progress", (RunSheetCache cache, Progress progress) =>
    cache.Current is { } s
        ? Results.Json(progress.Get(s))
        : Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503));

app.MapPost("/progress", (ProgressState req, RunSheetCache cache, Progress progress, ILogger<Program> log) =>
{
    if (cache.Current is not { } s) return Results.Json(new { error = cache.Error ?? "loading" }, statusCode: 503);
    var done = req.Done ?? "";
    if (req.Service != s.Id || (done.Length > 0 && !s.Items.Any(i => i.Id == done && !i.Heading)))
        return Results.Json(progress.Get(s), statusCode: 409);
    log.LogInformation("progress {Service}: done through {Item}", s.Name,
        done.Length > 0 ? s.Items.First(i => i.Id == done).Title : "(none)");
    return Results.Json(progress.Set(s, done));
});

app.MapPost("/print", async (PrintRequest req, RunSheetCache cache, PinGuard guard, IppPrinter printer, ILogger<Program> log, CancellationToken ct) =>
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

app.Run();

// The display's format (the same JSON it keeps as its saved copy). Its fonts are 7-bit ASCII.
// pin_length tells the keypad how many digits to ask for (0: printing not set up).
static object DisplayJson(RunSheet s, int pinLength) => new
{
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

// One position per entry, in Elvanto's order; the display starts a heading wherever g changes.
// Names are one per line.
static object RosterJson(List<RosterService> roster) => new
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
        }),
    }),
};

record ProgressState(string Service, string? Done);
record PrintRequest(string Pin, int Copies = 1, bool DryRun = false);
record PrintResult(bool Ok, string Message);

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

class Refresher(ElvantoClient elvanto, RunSheetCache cache, ILogger<Refresher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var sched = await elvanto.FetchAsync(DateTimeOffset.UtcNow, ct);
                cache.Roster = sched.Roster;
                cache.Current = sched.Current;
                cache.Error = cache.Current == null ? "No upcoming service with a plan" : null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Keep serving the last good sheet.
                cache.Error = e.Message;
                log.LogWarning(e, "Elvanto fetch failed");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

/// <summary>Checks the print code, with a lockout after repeated wrong guesses.</summary>
class PinGuard(IConfiguration config)
{
    const int MaxFailures = 5;
    static readonly TimeSpan Lockout = TimeSpan.FromMinutes(10);
    readonly object _lock = new();
    int _failures;
    DateTimeOffset _lockedUntil;

    public string? Check(string? pin)
    {
        var expected = config["PRINT_PIN"];
        if (string.IsNullOrEmpty(expected)) return "Printing is not set up";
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
