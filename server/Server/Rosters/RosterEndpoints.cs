using System.Globalization;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Rosters;

/// <summary>
/// The web UI's roster API (docs/desk.md, "Roster planner"). Reading the month needs a signed-in person; planning (a cell,
/// auto-fill, a week off, who is away, someone's limits) needs <see cref="Permissions.Roster"/>.
/// </summary>
public static class RosterEndpoints
{
    public static void AddRoster(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpClient(nameof(RosterSource), c => c.Timeout = TimeSpan.FromSeconds(60));
        builder.Services.AddSingleton<IRosterSource, RosterSource>();
    }

    public static void MapRoster(this WebApplication app)
    {
        RouteGroupBuilder read = app.MapGroup("/api/roster").RequireAuthorization(Accounts.Accounts.Person);
        RouteGroupBuilder plan = app.MapGroup("/api/roster").RequireAuthorization(Permissions.Policy(Permissions.Roster));

        // ?m=2027-01 (default: this month); ?fresh=true reads Elvanto again (at most every 20 s).
        read.MapGet("/month", async (string? m, bool? fresh, IRosterSource source, DeskDbContext db, ILogger<RosterPlan> log, CancellationToken ct) =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            (int year, int month) = Month(m) ?? (now.ToOffset(ElvantoClient.Local).Year, now.ToOffset(ElvantoClient.Local).Month);
            try
            {
                (RosterPlan roster, RosterData data) = await LoadAsync(source, db, fresh == true, ct);
                RosterMonthView view = roster.Month(year, month, data.Fetched);
                return Results.Ok(roster.Department.Length > 0 ? view : view with
                {
                    Problem = "No Elvanto department has positions named like the stations (Mixer, Presenter PC, ...), so there is no desk roster to show.",
                });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "roster: couldn't read Elvanto");
                return Results.Ok(new RosterMonthView($"{year:0000}-{month:00}", "", null, $"Couldn't read Elvanto: {e.Message}", [], [], [], [], 0, null));
            }
        });

        // What to enter in Elvanto, and a brief for whoever does (a person, or Claude in Chrome). ?fresh=true reads Elvanto again.
        read.MapGet("/handoff", async (bool? fresh, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, RosterData data) = await LoadAsync(source, db, fresh == true, ct);
            return Results.Ok(roster.Handoff(data.Fetched));
        });

        plan.MapGet("/candidates", async (string key, string position, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, _) = await LoadAsync(source, db, false, ct);
            return roster.Find(key) is { } slot && slot.Positions.FirstOrDefault(p => p.Id == position) is { } pos
                ? Results.Ok(roster.Candidates(slot, pos))
                : Results.Json(new Problem("That service or position isn't on the roster any more."), statusCode: StatusCodes.Status404NotFound);
        });

        plan.MapPost("/pick", async (RosterPickRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, RosterData data) = await LoadAsync(source, db, false, ct);
            if (roster.Find(r.Key) is not { } slot || slot.Positions.FirstOrDefault(p => p.Id == r.PositionId) is not { } pos)
                return Results.Json(new Problem("That service or position isn't on the roster any more."), statusCode: StatusCodes.Status404NotFound);
            if (slot.Date < RosterPlan.Day(DateTimeOffset.UtcNow))
                return Results.Json(new Problem("That service is over."), statusCode: StatusCodes.Status409Conflict);
            if (slot.Service?.People.Where(a => a.PositionId == pos.Id).Select(a => a.Name).ToList() is { Count: > 0 } there)
                return Results.Json(new Problem($"Elvanto already has {string.Join(", ", there)} on it: change it in Elvanto."), statusCode: StatusCodes.Status409Conflict);
            RosterPick? pick = await db.RosterPicks.FirstOrDefaultAsync(p => p.Slot == r.Key && p.PositionId == r.PositionId, ct);
            if (r.PersonId is null)
            {
                if (pick is not null) db.RosterPicks.Remove(pick);
                await db.SaveChangesAsync(ct);
                return Results.Ok();
            }
            ElvantoPerson? person = data.People.FirstOrDefault(p => p.Id == r.PersonId && p.Positions.Any(x => x.Department == roster.Department));
            if (r.PersonId.Length > 0 && person is null)
                return Results.Json(new Problem($"They aren't in {roster.Department} in Elvanto."), statusCode: StatusCodes.Status400BadRequest);
            string name = person?.Name ?? "";
            if (pick is null)
                db.RosterPicks.Add(pick = new RosterPick { Slot = r.Key, PositionId = r.PositionId });
            pick.Date = slot.Date;
            pick.PersonId = r.PersonId;
            pick.PersonName = name;
            pick.Auto = false;
            pick.UpdatedAt = DateTimeOffset.UtcNow;
            pick.UpdatedBy = Checklists.Checklists.Who(http.User);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        plan.MapPost("/fill", async (RosterFillRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            if (Month(r.Month) is not { } ym)
                return Results.Json(new Problem("Which month? Send it as 2027-01."), statusCode: StatusCodes.Status400BadRequest);
            (int year, int month) = ym;
            (RosterPlan roster, _) = await LoadAsync(source, db, false, ct);
            (List<RosterPick> save, List<(string Slot, string Position)> remove, int left) = roster.Fill(year, month, r.Redo, Checklists.Checklists.Who(http.User));
            List<string> slots = [.. save.Select(p => p.Slot).Concat(remove.Select(x => x.Slot)).Distinct()];
            Dictionary<(string, string), RosterPick> existing = (await db.RosterPicks.Where(p => slots.Contains(p.Slot)).ToListAsync(ct))
                .ToDictionary(p => (p.Slot, p.PositionId));
            foreach (RosterPick p in save)
            {
                if (existing.TryGetValue((p.Slot, p.PositionId), out RosterPick? old))
                {
                    if (!old.Auto) continue;   // a person chose it meanwhile
                    old.PersonId = p.PersonId;
                    old.PersonName = p.PersonName;
                    old.UpdatedAt = p.UpdatedAt;
                    old.UpdatedBy = p.UpdatedBy;
                }
                else
                    db.RosterPicks.Add(p);
            }
            foreach (var key in remove)
                if (existing.TryGetValue(key, out RosterPick? old) && old.Auto)
                    db.RosterPicks.Remove(old);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new RosterFillResult(save.Count, left));
        });

        plan.MapPost("/skip", async (RosterSkipRequest r, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, _) = await LoadAsync(source, db, false, ct);
            if (roster.Find(r.Key) is not { } slot)
                return Results.Json(new Problem("That service isn't on the roster any more."), statusCode: StatusCodes.Status404NotFound);
            if (slot.Service is not null)
                return Results.Json(new Problem("Elvanto has this service: remove it there if it isn't on."), statusCode: StatusCodes.Status409Conflict);
            RosterSkip? skip = await db.RosterSkips.FindAsync([r.Key], ct);
            if (r.Skip && skip is null) db.RosterSkips.Add(new RosterSkip { Slot = r.Key, Date = slot.Date });
            if (!r.Skip && skip is not null) db.RosterSkips.Remove(skip);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        plan.MapPost("/away", async (RosterAwayRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            if (r.To < r.From)
                return Results.Json(new Problem("The last day is before the first."), statusCode: StatusCodes.Status400BadRequest);
            if (r.To.DayNumber - r.From.DayNumber > 400)
                return Results.Json(new Problem("That's more than a year: put them on hold instead."), statusCode: StatusCodes.Status400BadRequest);
            RosterData data = await source.GetAsync(false, ct);
            if (data.People.FirstOrDefault(p => p.Id == r.PersonId) is not { } person)
                return Results.Json(new Problem("Elvanto doesn't have them in a department."), statusCode: StatusCodes.Status404NotFound);
            RosterAway away = new()
            {
                Id = Guid.NewGuid(), PersonId = person.Id, PersonName = person.Name, From = r.From, To = r.To,
                Note = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim()[..Math.Min(r.Note.Trim().Length, 200)],
                CreatedAt = DateTimeOffset.UtcNow, CreatedBy = Checklists.Checklists.Who(http.User),
            };
            db.RosterAways.Add(away);
            await db.SaveChangesAsync(ct);
            return Results.Ok(RosterPlan.View(away));
        });

        plan.MapPost("/away/remove", async (RosterAwayIdRequest r, DeskDbContext db, CancellationToken ct) =>
            await db.RosterAways.Where(a => a.Id == r.Id).ExecuteDeleteAsync(ct) > 0 ? Results.Ok() : Results.NotFound());

        plan.MapPost("/person", async (RosterPersonRequest r, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            if (r.MaxPerMonth is < 1 or > 31)
                return Results.Json(new Problem("The most a month is between 1 and 31, or none."), statusCode: StatusCodes.Status400BadRequest);
            RosterData data = await source.GetAsync(false, ct);
            if (data.People.FirstOrDefault(p => p.Id == r.PersonId) is not { } person)
                return Results.Json(new Problem("Elvanto doesn't have them in a department."), statusCode: StatusCodes.Status404NotFound);
            RosterPerson? rule = await db.RosterPeople.FindAsync([r.PersonId], ct);
            if (rule is null) db.RosterPeople.Add(rule = new RosterPerson { PersonId = r.PersonId });
            rule.PersonName = person.Name;
            rule.MaxPerMonth = r.MaxPerMonth;
            rule.OnHold = r.OnHold;
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });
    }

    internal static async Task<(RosterPlan Plan, RosterData Data)> LoadAsync(IRosterSource source, DeskDbContext db, bool fresh, CancellationToken ct)
    {
        RosterData data = await source.GetAsync(fresh, ct);
        DateOnly from = RosterPlan.Day(data.From);
        var stations = await db.Stations.AsNoTracking().OrderBy(s => s.Order).Select(s => new { s.Name, s.Colour }).ToListAsync(ct);
        RosterPlan plan = new(data, [.. stations.Select(s => (s.Name, s.Colour))],
            await db.RosterPicks.AsNoTracking().Where(p => p.Date >= from).ToListAsync(ct),
            await db.RosterSkips.AsNoTracking().Where(s => s.Date >= from).ToListAsync(ct),
            await db.RosterAways.AsNoTracking().Where(a => a.To >= from).ToListAsync(ct),
            await db.RosterPeople.AsNoTracking().ToListAsync(ct),
            DateTimeOffset.UtcNow);
        return (plan, data);
    }

    /// <summary>"2027-01" as (2027, 1); null if it isn't one.</summary>
    static (int Year, int Month)? Month(string? m) =>
        DateOnly.TryParseExact((m ?? "") + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ? (d.Year, d.Month) : null;
}
