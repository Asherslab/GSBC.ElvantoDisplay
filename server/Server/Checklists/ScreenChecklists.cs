using System.Security.Cryptography;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Devices;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Checklists;

/// <summary>
/// The checklists on the screens (docs/desk.md, "Screens and stations"). An approved screen with a station fetches its
/// checklist for the service on show (<c>GET /device/checklist</c>) when <c>/events</c>' <c>cl</c> differs from its copy's
/// version, ticks its tasks (<c>POST /device/tick</c>, queued on the screen while offline and sent with the time it was
/// ticked), and the Director's screen also checks or reopens other stations' tasks (<c>POST /device/check</c>).
/// </summary>
/// <remarks>
/// The JSON is small and plain for the ESP32: ASCII text (its fonts), times as Unix seconds, short keys.
/// <code>
/// {"version", "service", "start", "station", "kind": "checklist"|"overview",
///  "tasks": [{"id", "ph": "b"|"a", "t", "h", "g", "due", "chk", "st": "o"|"d"|"c", "by", "re"}],   its own tasks
///  "stations": [{"name", "colour", "done", "total", "open": [{"id", "ph", "t", "due"}]}],          overview: the others
///  "check": [{"id", "t", "station", "by"}]}                                                         overview: to check
/// </code>
/// A task's "st" is never "c" on a checklist screen: the station never sees the Director's check.
/// </remarks>
public static class ScreenChecklists
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    /// <summary>The screen's checklist and its version, or null: no station, no service on show, or no tasks.</summary>
    internal static async Task<(object Body, string Version)?> ForAsync(DeskDbContext db, RunSheetCache cache, Guid deviceId, CancellationToken ct = default)
    {
        if (Checklists.Current(cache) is not { } service)
            return null;
        if (await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => d.StationId).FirstOrDefaultAsync(ct) is not { } stationId)
            return null;
        ChecklistView view = await Checklists.ResolveAsync(db, service);
        if (view.Stations.FirstOrDefault(s => s.StationId == stationId) is not { } mine)
            return null;
        bool overview = mine.Kind == StationKind.Overview;
        if (mine.Tasks.Count == 0 && (!overview || view.Stations.All(s => s.Tasks.Count == 0)))
            return null;

        static long Unix(DateTimeOffset? t) => t?.ToUnixTimeSeconds() ?? 0;
        var body = new Dictionary<string, object?>
        {
            ["service"] = service.Id,
            ["start"] = service.Start.ToUnixTimeSeconds(),
            ["station"] = Html.Ascii(mine.Name),
            ["kind"] = overview ? "overview" : "checklist",
            ["tasks"] = mine.Tasks.Select(t => new
            {
                id = t.Id, ph = t.Phase == TaskPhases.Before ? "b" : "a", t = t.Title, h = t.Hint ?? "", g = t.Guide ?? "", due = Unix(t.Due),
                chk = t.NeedsCheck,
                st = t.State == TaskStates.Open ? "o" : overview && t.State == TaskStates.Checked ? "c" : "d",
                by = Html.Ascii(t.DoneBy ?? ""), re = Html.Ascii(t.ReopenedBy ?? ""),
            }).ToList(),
        };
        if (overview)
        {
            body["stations"] = view.Stations.Where(s => s.StationId != stationId && s.Tasks.Count > 0).Select(s => new
            {
                name = Html.Ascii(s.Name), colour = s.Colour,
                done = s.Tasks.Count(t => t.State != TaskStates.Open), total = s.Tasks.Count,
                open = s.Tasks.Where(t => t.State == TaskStates.Open).Select(t => new { id = t.Id, ph = t.Phase == TaskPhases.Before ? "b" : "a", t = t.Title, due = Unix(t.Due) }).ToList(),
            }).ToList();
            body["check"] = view.ToCheck.Select(t => new
            {
                id = t.Id, t = t.Title, station = Html.Ascii(view.Stations.First(s => s.StationId == t.StationId).Name), by = Html.Ascii(t.DoneBy ?? ""),
            }).ToList();
        }
        string version = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body, Json)))[..16];
        body = new Dictionary<string, object?> { ["version"] = version }.Concat(body).ToDictionary();
        return (body, version);
    }

    public static void MapScreenChecklists(this WebApplication app)
    {
        RouteGroupBuilder screen = app.MapGroup("/device").RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());

        screen.MapGet("/checklist", async (HttpContext http, DeskDbContext db, RunSheetCache cache) =>
            DeviceAuthentication.DeviceId(http.User) is { } id && await ForAsync(db, cache, id, http.RequestAborted) is { } list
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

    static async Task<Station?> StationAsync(HttpContext http, DeskDbContext db) =>
        DeviceAuthentication.DeviceId(http.User) is { } id
        && await db.Devices.AsNoTracking().Where(d => d.Id == id).Select(d => d.StationId).FirstOrDefaultAsync() is { } sid
            ? await db.Stations.FindAsync(sid)
            : null;

    /// <summary>A screen's tick. At: Unix seconds when it was ticked, for one queued while offline (0: now).</summary>
    public sealed record ScreenTick(string Service, Guid Task, bool Done, long At = 0);

    public sealed record ScreenCheck(string Service, Guid Task, bool Reopen);
}
