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
            string who = Checklists.Checklists.Who(http.User);
            string? learned = null;
            // Replacing an auto-fill pick with someone else: why, as a rule, an away day or a lesson.
            if (r.Why is { } why && pick is { Auto: true, PersonId.Length: > 0 } was && r.PersonId is { Length: > 0 } && r.PersonId != was.PersonId)
            {
                if (!RosterWhy.All.Contains(why))
                    return Results.Json(new Problem("That isn't a reason the planner knows."), statusCode: StatusCodes.Status400BadRequest);
                ElvantoPerson? other = r.Other is null ? null : data.People.FirstOrDefault(p => p.Id == r.Other);
                if (why is RosterWhy.NotWith or RosterWhy.With && (other is null || other.Id == was.PersonId && why == RosterWhy.NotWith || other.Id == r.PersonId && why == RosterWhy.With))
                    return Results.Json(new Problem("Who? Choose the other person."), statusCode: StatusCodes.Status400BadRequest);
                string newName = data.People.FirstOrDefault(p => p.Id == r.PersonId)?.Name ?? r.PersonId;
                RosterRule Rule(string personId, string personName, string kind, string arg, bool hard, string? argName = null) => new()
                {
                    Id = Guid.NewGuid(), PersonId = personId, PersonName = personName, Kind = kind, Arg = arg, ArgName = argName, Hard = hard,
                    Source = "swap", CreatedAt = DateTimeOffset.UtcNow, CreatedBy = who,
                };
                RosterRule? rule = why switch
                {
                    RosterWhy.NotPosition => Rule(was.PersonId, was.PersonName, RosterRuleKinds.AvoidPosition, RosterPlan.Base(pos.Name), true),
                    RosterWhy.NotTeam => Rule(was.PersonId, was.PersonName, RosterRuleKinds.AvoidTeam, slot.Team, false),
                    RosterWhy.NotWith => Rule(was.PersonId, was.PersonName, RosterRuleKinds.NotWith, other!.Id, false, other.Name),
                    RosterWhy.Prefers => Rule(r.PersonId, newName, RosterRuleKinds.PreferPosition, RosterPlan.Base(pos.Name), false),
                    RosterWhy.With => Rule(r.PersonId, newName, RosterRuleKinds.With, other!.Id, false, other.Name),
                    _ => null,
                };
                if (rule is not null)
                {
                    bool have = await db.RosterRules.AnyAsync(x => x.PersonId == rule.PersonId && x.Kind == rule.Kind && x.Arg == rule.Arg, ct);
                    if (!have) db.RosterRules.Add(rule);
                    learned = $"{rule.PersonName}: {RosterPlan.Text(rule.Kind, rule.Arg, rule.ArgName, rule.Hard)}";
                }
                if (why == RosterWhy.Away)
                {
                    db.RosterAways.Add(new RosterAway
                    {
                        Id = Guid.NewGuid(), PersonId = was.PersonId, PersonName = was.PersonName, From = slot.Date, To = slot.Date,
                        CreatedAt = DateTimeOffset.UtcNow, CreatedBy = who,
                    });
                    learned = $"{was.PersonName}: away {slot.Date:d MMM}";
                }
                if (why is RosterWhy.Spread or RosterWhy.Fit)
                    learned = why == RosterWhy.Spread ? "Learned: spread turns out more" : $"Learned: {newName} over {was.PersonName} here";
                db.RosterLessons.Add(new RosterLesson
                {
                    Id = Guid.NewGuid(), Slot = slot.Key, PositionId = pos.Id, Date = slot.Date,
                    FromId = was.PersonId, FromName = was.PersonName, ToId = r.PersonId, ToName = newName, Why = why,
                    Suggested = System.Text.Json.JsonSerializer.Serialize(roster.Features(was.PersonId, slot, pos)),
                    Chosen = System.Text.Json.JsonSerializer.Serialize(roster.Features(r.PersonId, slot, pos)),
                    CreatedAt = DateTimeOffset.UtcNow, CreatedBy = who,
                });
            }
            if (r.PersonId is null)
            {
                if (pick is not null) db.RosterPicks.Remove(pick);
                await db.SaveChangesAsync(ct);
                return Results.Ok();
            }
            ElvantoPerson? person = data.People.FirstOrDefault(p => p.Id == r.PersonId && p.In(roster.Department));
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
            pick.UpdatedBy = who;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new RosterPickResult(learned));
        });

        plan.MapPost("/fill", async (RosterFillRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            if (Month(r.Month) is not { } ym)
                return Results.Json(new Problem("Which month? Send it as 2027-01."), statusCode: StatusCodes.Status400BadRequest);
            (int year, int month) = ym;
            (RosterPlan roster, _) = await LoadAsync(source, db, false, ct);
            if (r.Months is < 1 or > 6)
                return Results.Json(new Problem("Fill one to six months at a time."), statusCode: StatusCodes.Status400BadRequest);
            (List<RosterPick> save, List<(string Slot, string Position)> remove, int left) = roster.Fill(year, month, r.Redo, Checklists.Checklists.Who(http.User), r.Months);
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

        app.MapRosterTraining(read, plan);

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

        plan.MapPost("/rule", async (RosterRuleRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, RosterData data) = await LoadAsync(source, db, false, ct);
            (RosterRule? rule, string? problem) = MakeRule(r, roster, data, Checklists.Checklists.Who(http.User), "planner");
            if (rule is null)
                return Results.Json(new Problem(problem!), statusCode: StatusCodes.Status400BadRequest);
            // One of a kind per person and arg: saying it again changes how hard it is.
            RosterRule? same = await db.RosterRules.FirstOrDefaultAsync(x => x.PersonId == rule.PersonId && x.Kind == rule.Kind && x.Arg == rule.Arg, ct);
            if (same is not null) db.RosterRules.Remove(same);
            if (rule.Kind is RosterRuleKinds.PerMonth or RosterRuleKinds.Gap)
                db.RosterRules.RemoveRange(db.RosterRules.Where(x => x.PersonId == rule.PersonId && x.Kind == rule.Kind));
            db.RosterRules.Add(rule);
            await db.SaveChangesAsync(ct);
            return Results.Ok(RosterPlan.View(rule));
        });

        plan.MapPost("/rule/remove", async (RosterRuleIdRequest r, DeskDbContext db, CancellationToken ct) =>
            await db.RosterRules.Where(x => x.Id == r.Id).ExecuteDeleteAsync(ct) > 0 ? Results.Ok() : Results.NotFound());

        // How the planner weighs people, learned from the reasons given when replacing auto-fill picks.
        read.MapGet("/learning", async (IRosterSource source, DeskDbContext db, CancellationToken ct) =>
            Results.Ok((await LoadAsync(source, db, false, ct)).Plan.Learning()));

        plan.MapPost("/lesson/remove", async (RosterLessonIdRequest r, DeskDbContext db, CancellationToken ct) =>
            await db.RosterLessons.Where(x => x.Id == r.Id).ExecuteDeleteAsync(ct) > 0 ? Results.Ok() : Results.NotFound());

        // Who does what: the planners' list, which auto-fill and the candidates go by, not Elvanto's teams.
        plan.MapPost("/person/positions", async (RosterPositionsRequest r, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPersonView? view, string? problem) = await SetPositionsAsync(r, source, db, ct);
            return view is not null ? Results.Ok(view) : Results.Json(new Problem(problem ?? "Not saved."), statusCode: StatusCodes.Status400BadRequest);
        });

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

    /// <summary>
    /// Sets the positions someone does (null: back to Elvanto's), checked against the department's; the person's row,
    /// or a problem.
    /// </summary>
    internal static async Task<(RosterPersonView? Person, string? Problem)> SetPositionsAsync(RosterPositionsRequest r, IRosterSource source,
        DeskDbContext db, CancellationToken ct)
    {
        (RosterPlan plan, RosterData data) = await LoadAsync(source, db, false, ct);
        if (data.People.FirstOrDefault(p => p.Id == r.PersonId && p.In(plan.Department)) is not { } person)
            return (null, $"They aren't in {plan.Department} in Elvanto.");
        List<string>? names = null;
        if (r.Positions is not null)
        {
            names = [];
            foreach (string asked in r.Positions.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                if (plan.Roles.FirstOrDefault(n => RosterPlan.Key(n) == RosterPlan.Key(asked)) is not { } name)
                    return (null, $"The positions are {string.Join(", ", plan.Roles)}.");
                if (!names.Contains(name)) names.Add(name);
            }
        }
        RosterPerson? row = await db.RosterPeople.FindAsync([person.Id], ct);
        if (row is null) db.RosterPeople.Add(row = new RosterPerson { PersonId = person.Id });
        row.PersonName = person.Name;
        row.Positions = names;
        await db.SaveChangesAsync(ct);
        (RosterPlan after, _) = await LoadAsync(source, db, false, ct);
        DateOnly today = RosterPlan.Day(DateTimeOffset.UtcNow);
        return (after.Month(today.Year, today.Month, data.Fetched).People.FirstOrDefault(p => p.PersonId == person.Id), null);
    }

    /// <summary>A rule as asked, checked against the department; null and a problem if it isn't one.</summary>
    internal static (RosterRule? Rule, string? Problem) MakeRule(RosterRuleRequest r, RosterPlan plan, RosterData data, string by, string source)
    {
        if (!RosterRuleKinds.All.Contains(r.Kind))
            return (null, $"A rule is one of: {string.Join(", ", RosterRuleKinds.All)}.");
        if (data.People.FirstOrDefault(p => p.Id == r.PersonId && p.In(plan.Department)) is not { } person)
            return (null, $"They aren't in {plan.Department} in Elvanto.");
        string arg = (r.Arg ?? "").Trim();
        string? argName = null;
        switch (r.Kind)
        {
            case RosterRuleKinds.AvoidPosition or RosterRuleKinds.PreferPosition or RosterRuleKinds.RegularPosition:
                if (plan.PositionNames.FirstOrDefault(n => RosterPlan.Key(n) == RosterPlan.Key(RosterPlan.Base(arg))) is not { } position)
                    return (null, $"The positions are {string.Join(", ", plan.PositionNames)}.");
                arg = position;
                break;
            case RosterRuleKinds.AvoidTeam or RosterRuleKinds.PreferTeam:
                if (plan.Teams.FirstOrDefault(t => RosterPlan.Key(t) == RosterPlan.Key(arg)) is not { } team)
                    return (null, $"The teams are {string.Join(", ", plan.Teams)}.");
                arg = team;
                break;
            case RosterRuleKinds.With or RosterRuleKinds.NotWith:
                if (data.People.FirstOrDefault(p => p.Id == arg) is not { } other || other.Id == person.Id)
                    return (null, "Who? Another person in Elvanto.");
                argName = other.Name;
                break;
            case RosterRuleKinds.AvoidWeek:
                if (!int.TryParse(arg, out int w) || w is < 1 or > 5) return (null, "A week of the month is 1 to 5.");
                break;
            case RosterRuleKinds.PerMonth:
                if (!int.TryParse(arg, out int n) || n is < 1 or > 31) return (null, "About how many a month: 1 to 31.");
                break;
            case RosterRuleKinds.Gap:
                if (!int.TryParse(arg, out int g) || g is < 1 or > 12) return (null, "Weeks apart: 1 to 12.");
                break;
            case RosterRuleKinds.EveryTime:
                arg = "";
                break;
        }
        bool hard = r.Hard && !RosterRuleKinds.SoftOnly.Contains(r.Kind);
        string? note = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim()[..Math.Min(r.Note.Trim().Length, 200)];
        return (new RosterRule
        {
            Id = Guid.NewGuid(), PersonId = person.Id, PersonName = person.Name, Kind = r.Kind, Arg = arg, ArgName = argName, Hard = hard,
            Note = note, Source = source, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = by,
        }, null);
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
            DateTimeOffset.UtcNow,
            await db.RosterRules.AsNoTracking().ToListAsync(ct),
            await db.RosterLessons.AsNoTracking().ToListAsync(ct),
            await db.RosterTrainings.AsNoTracking().ToListAsync(ct),
            await db.RosterCheckIns.AsNoTracking().ToListAsync(ct),
            await db.RosterAdvanced.AsNoTracking().Where(a => a.Date >= from).ToListAsync(ct),
            await db.RosterAdded.AsNoTracking().ToListAsync(ct));
        return (plan, data);
    }

    /// <summary>"2027-01" as (2027, 1); null if it isn't one.</summary>
    static (int Year, int Month)? Month(string? m) =>
        DateOnly.TryParseExact((m ?? "") + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ? (d.Year, d.Month) : null;
}
