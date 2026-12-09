using System.Security.Cryptography;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Devices;
using GSBC.ElvantoDisplay.Server.Wiki;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Checklists;

/// <summary>
/// The checklists on the screens (docs/desk.md, "Screens and stations"). An approved screen with a station fetches its
/// checklist for the service on show (<c>GET /device/checklist</c>) when <c>/events</c>' <c>cl</c> differs from its copy's
/// version, ticks its tasks (<c>POST /device/tick</c>, queued on the screen while offline and sent with the time it was
/// ticked), and the Director's screen also checks or reopens other stations' tasks (<c>POST /device/check</c>).
/// </summary>
/// <remarks>
/// The JSON is small and plain for the ESP32: ASCII text (its fonts), times as Unix seconds, short keys, colours as
/// "#rrggbb". Every screen with a station gets one, even with no service on show ("service" empty) or no tasks: its
/// tabs depend on it.
/// <code>
/// {"version", "service", "name", "start", "station", "colour", "who", "kind": "checklist"|"overview",
///  "tasks": [task],                                          its own
///  "stations": [{"name", "colour", "who", "tasks": [task]}], overview: every other station with tasks
///  "check": [{"id", "t", "station", "by"}]}           overview: done, waiting for the Director's check
/// task: {"id", "ph": "b"|"a", "t", "h", "g", "due", "chk", "st": "o"|"d"|"c", "by", "at", "re", "s"}   at: when it was done (0: open)
/// "s": its steps, if it has any, [{"id", "t", "d": done}]; ticked with POST /device/step. The last ticks the task.
/// "g": the guide's address for a QR code; a wiki page's is a signed link (Wiki/WikiLinks.cs), new every 6 hours.
/// </code>
/// A station's screen never sees "c" on its own tasks: the station never sees the Director's check.
/// "who": the people rostered in Elvanto on the position named like the station ("Live Stream" is the Livestream
/// station: case, spaces and punctuation don't count), joined with ", "; "" when nobody is or no position matches.
/// "train": the trainees on the service (docs/desk.md, "Training"), for "How did they go?": on a station's screen those on
/// that station, on the Director's all of them. <c>{"p": person id, "n": name, "s": station, "st": stage, "v": this
/// screen's check-in for them at this service ("" none)}</c>. Check-ins: <c>POST /device/checkin</c>.
/// </remarks>
public static class ScreenChecklists
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    /// <summary>The screen's checklist and its version, or null: it has no station.</summary>
    internal static async Task<(object Body, string Version)?> ForAsync(DeskDbContext db, RunSheetCache cache, WikiLinks links, Guid deviceId,
        GSBC.ElvantoDisplay.Server.Rosters.IRosterSource? rosters = null, CancellationToken ct = default)
    {
        if (await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => d.StationId).FirstOrDefaultAsync(ct) is not { } stationId
            || await db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stationId, ct) is not { } station)
            return null;
        bool overview = station.Kind == StationKind.Overview;
        var body = new Dictionary<string, object?>
        {
            ["service"] = "", ["name"] = "", ["start"] = 0L,
            ["station"] = Html.Ascii(station.Name), ["colour"] = station.Colour, ["who"] = "", ["kind"] = overview ? "overview" : "checklist",
            ["tasks"] = Array.Empty<object>(),
        };
        if (Checklists.Current(cache) is { } service)
        {
            ChecklistView view = await Checklists.ResolveAsync(db, service);
            // A wiki page as a guide: a signed link, while the page may be opened from the desk; else no QR code.
            List<Guid> pageIds = [.. view.Stations.SelectMany(s => s.Tasks).Select(t => t.GuidePageId).OfType<Guid>().Distinct()];
            Dictionary<Guid, string> pageLinks = [];
            foreach (Guid pageId in await db.WikiPages.AsNoTracking().Where(p => pageIds.Contains(p.Id) && p.DeskLink).Select(p => p.Id).ToListAsync(ct))
                pageLinks[pageId] = await links.UrlAsync(pageId);
            string Guide(TaskView t) => t.GuidePageId is { } g ? pageLinks.GetValueOrDefault(g, "") : t.Guide ?? "";
            static long Unix(DateTimeOffset? t) => t?.ToUnixTimeSeconds() ?? 0;
            object Task(TaskView t, bool seesCheck) => new
            {
                id = t.Id, ph = t.Phase == TaskPhases.Before ? "b" : "a", t = t.Title, h = t.Hint ?? "", g = Guide(t), due = Unix(t.Due),
                chk = t.NeedsCheck,
                st = t.State == TaskStates.Open ? "o" : seesCheck && t.State == TaskStates.Checked ? "c" : "d",
                by = Html.Ascii(t.DoneBy ?? ""), at = Unix(t.DoneAt), re = Html.Ascii(t.ReopenedBy ?? ""),
                s = t.Steps?.Select(x => new { id = x.Id, t = x.Title, d = x.DoneAt is not null }).ToList(),
            };
            List<RosterPosition> roster = cache.Roster.FirstOrDefault(r => r.Id == service.Id)?.Positions ?? [];
            body["who"] = Who(roster, station.Name);
            body["service"] = service.Id;
            body["name"] = Html.Ascii(service.Name);
            body["start"] = service.Start.ToUnixTimeSeconds();
            body["tasks"] = view.Stations.FirstOrDefault(s => s.StationId == stationId)?.Tasks.Select(t => Task(t, overview)).ToList() ?? [];
            if (rosters?.Cached?.Services.FirstOrDefault(s => s.Id == service.Id) is { } elvanto)
            {
                var trainees = GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.TraineesOn(elvanto, await db.RosterTrainings.AsNoTracking().ToListAsync(ct))
                    .Where(t => overview || GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(t.Station) == GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(station.Name))
                    .ToList();
                if (trainees.Count > 0)
                {
                    List<RosterCheckIn> mine = await db.RosterCheckIns.AsNoTracking()
                        .Where(c => c.ServiceId == service.Id && c.Station == station.Name).OrderByDescending(c => c.At).ToListAsync(ct);
                    body["train"] = trainees.Select(t => new
                    {
                        p = t.PersonId, n = Html.Ascii(t.Name), s = Html.Ascii(t.Station), st = t.Stage,
                        v = mine.FirstOrDefault(c => c.PersonId == t.PersonId && c.Position == t.Station)?.Verdict ?? "",
                    }).ToList();
                }
            }
            if (overview)
            {
                body["stations"] = view.Stations.Where(s => s.StationId != stationId && s.Tasks.Count > 0)
                    .Select(s => new { name = Html.Ascii(s.Name), colour = s.Colour, who = Who(roster, s.Name), tasks = s.Tasks.Select(t => Task(t, true)).ToList() }).ToList();
                body["check"] = view.ToCheck.Select(t => new
                {
                    id = t.Id, t = t.Title, station = Html.Ascii(view.Stations.First(s => s.StationId == t.StationId).Name), by = Html.Ascii(t.DoneBy ?? ""),
                }).ToList();
            }
        }
        string version = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body, Json)))[..16];
        body = new Dictionary<string, object?> { ["version"] = version }.Concat(body).ToDictionary();
        return (body, version);
    }

    /// <summary>Who is rostered on the position named like the station, for its screen ("" if nobody).</summary>
    internal static string Who(IEnumerable<RosterPosition> roster, string station)
    {
        static string Key(string s) => new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        string key = Key(station);
        return Html.Ascii(string.Join(", ", roster.Where(p => Key(p.Position) == key).SelectMany(p => p.Names).Distinct()));
    }

    public static void MapScreenChecklists(this WebApplication app)
    {
        RouteGroupBuilder screen = app.MapGroup("/device").RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());

        screen.MapGet("/checklist", async (HttpContext http, DeskDbContext db, RunSheetCache cache, WikiLinks links, GSBC.ElvantoDisplay.Server.Rosters.IRosterSource rosters) =>
            DeviceAuthentication.DeviceId(http.User) is { } id && await ForAsync(db, cache, links, id, rosters, http.RequestAborted) is { } list
                ? Results.Json(list.Body, Json)
                : Results.NoContent());

        screen.MapPost("/tick", async (ScreenTick tick, HttpContext http, DeskDbContext db, RunSheetCache cache, Changes changes, ILogger<TaskTick> log) =>
        {
            if (await StationAsync(http, db) is not { } station)
                return Results.Json(new { error = "This screen has no station." }, statusCode: StatusCodes.Status403Forbidden);
            if (Checklists.Find(cache, tick.Service) is not { } service || await Checklists.TaskOnAsync(db, service, tick.Task) is not { } task)
                return Results.Json(new { error = "That task isn't on the checklist any more." }, statusCode: StatusCodes.Status404NotFound);
            bool director = station.Kind == StationKind.Overview;
            if (!director && task.StationId != station.Id)
                return Results.Json(new { error = "That is another station's task." }, statusCode: StatusCodes.Status403Forbidden);
            await Checklists.TickAsync(db, service.Id, task, tick.Done, director ? "Director" : station.Name, director,
                tick.At is > 0 and var at ? DateTimeOffset.FromUnixTimeSeconds(at) : null);
            log.LogInformation("{Station} {Ticked} {Task}", station.Name, tick.Done ? "ticked" : "unticked", task.Title);
            changes.Signal();
            return Results.NoContent();
        });

        screen.MapPost("/step", async (ScreenStep step, HttpContext http, DeskDbContext db, RunSheetCache cache, Changes changes) =>
        {
            if (await StationAsync(http, db) is not { } station)
                return Results.Json(new { error = "This screen has no station." }, statusCode: StatusCodes.Status403Forbidden);
            if (Checklists.Find(cache, step.Service) is not { } service || await Checklists.TaskOnAsync(db, service, step.Task) is not { } task)
                return Results.Json(new { error = "That task isn't on the checklist any more." }, statusCode: StatusCodes.Status404NotFound);
            bool director = station.Kind == StationKind.Overview;
            if (!director && task.StationId != station.Id)
                return Results.Json(new { error = "That is another station's task." }, statusCode: StatusCodes.Status403Forbidden);
            if (await Checklists.TickStepAsync(db, service.Id, task, step.Step, step.Done, director ? "Director" : station.Name, director,
                    step.At is > 0 and var at ? DateTimeOffset.FromUnixTimeSeconds(at) : null) is { } problem)
                return Results.Json(new { error = problem }, statusCode: StatusCodes.Status404NotFound);
            changes.Signal();
            return Results.NoContent();
        });

        screen.MapPost("/checkin", CheckInAsync);

        screen.MapPost("/check", async (ScreenCheck check, HttpContext http, DeskDbContext db, RunSheetCache cache, Changes changes) =>
        {
            if (await StationAsync(http, db) is not { Kind: StationKind.Overview })
                return Results.Json(new { error = "Only the Director's screen checks tasks." }, statusCode: StatusCodes.Status403Forbidden);
            if (Checklists.Find(cache, check.Service) is not { } service || await Checklists.TaskOnAsync(db, service, check.Task) is not { } task)
                return Results.Json(new { error = "That task isn't on the checklist any more." }, statusCode: StatusCodes.Status404NotFound);
            if (await Checklists.CheckAsync(db, service.Id, task, check.Reopen, "Director") is { } problem)
                return Results.Json(new { error = problem }, statusCode: StatusCodes.Status409Conflict);
            changes.Signal();
            return Results.NoContent();
        });
    }

    /// <summary>
    /// How a trainee went, from a station's screen (as their mentor) or the Director's. At: Unix seconds, for one queued
    /// while offline. The screen's own latest one shows on it; a later one replaces it there.
    /// </summary>
    static async Task<IResult> CheckInAsync(ScreenCheckIn r, HttpContext http, DeskDbContext db, RunSheetCache cache, GSBC.ElvantoDisplay.Server.Rosters.IRosterSource rosters, Changes changes)
    {
        if (await StationAsync(http, db) is not { } station)
            return Results.Json(new { error = "This screen has no station." }, statusCode: StatusCodes.Status403Forbidden);
        if (!RosterVerdicts.All.Contains(r.Verdict))
            return Results.Json(new { error = "How did they go: more-time, getting-there or ready." }, statusCode: StatusCodes.Status400BadRequest);
        bool director = station.Kind == StationKind.Overview;
        if (!director && GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(r.Station) != GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(station.Name))
            return Results.Json(new { error = "That is another station's trainee." }, statusCode: StatusCodes.Status403Forbidden);
        if (rosters.Cached?.Services.FirstOrDefault(s => s.Id == r.Service) is not { } service
            || GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.TraineesOn(service, await db.RosterTrainings.AsNoTracking().ToListAsync())
                .FirstOrDefault(t => t.PersonId == r.Person && GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(t.Station) == GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Key(r.Station)) is not { } trainee)
            return Results.Json(new { error = "They aren't training on that service." }, statusCode: StatusCodes.Status404NotFound);
        string who = Who(cache.Roster.FirstOrDefault(s => s.Id == service.Id)?.Positions ?? [], director ? "Director" : station.Name);
        DateTimeOffset at = r.At is > 0 and var t ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.UtcNow;
        db.RosterCheckIns.Add(new RosterCheckIn
        {
            Id = Guid.NewGuid(), PersonId = trainee.PersonId, PersonName = trainee.Name, Position = trainee.Station, ServiceId = service.Id,
            Date = GSBC.ElvantoDisplay.Server.Rosters.RosterPlan.Day(service.Start), Stage = trainee.Stage, Verdict = r.Verdict,
            By = who.Length > 0 ? $"{who} ({(director ? "Director" : station.Name)} screen)" : $"{station.Name} screen",
            Role = director ? RosterCheckInRoles.Director : RosterCheckInRoles.Mentor, Source = "screen", Station = station.Name, At = at,
        });
        await db.SaveChangesAsync();
        changes.Signal();
        return Results.NoContent();
    }

    static async Task<Station?> StationAsync(HttpContext http, DeskDbContext db) =>
        DeviceAuthentication.DeviceId(http.User) is { } id
        && await db.Devices.AsNoTracking().Where(d => d.Id == id).Select(d => d.StationId).FirstOrDefaultAsync() is { } sid
            ? await db.Stations.FindAsync(sid)
            : null;

    /// <summary>A screen's tick. At: Unix seconds when it was ticked, for one queued while offline (0: now).</summary>
    public sealed record ScreenTick(string Service, Guid Task, bool Done, long At = 0);

    public sealed record ScreenCheck(string Service, Guid Task, bool Reopen);

    /// <summary>A screen's tick of one step of a task. At: as a tick's.</summary>
    public sealed record ScreenStep(string Service, Guid Task, Guid Step, bool Done, long At = 0);

    /// <summary>A screen's check-in on a trainee: the service, the person, their station, a verdict (RosterVerdicts).</summary>
    public sealed record ScreenCheckIn(string Service, string Person, string Station, string Verdict, long At = 0);
}
