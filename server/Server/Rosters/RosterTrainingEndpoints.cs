using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Rosters;

/// <summary>
/// Training and advanced operators over the web UI's roster API (docs/desk.md, "Training", "Advanced operators"): reading
/// needs a signed-in person, changing anything <see cref="Permissions.Roster"/>. The screens' check-ins are
/// <c>POST /device/checkin</c> (Checklists/ScreenChecklists.cs).
/// </summary>
public static class RosterTrainingEndpoints
{
    public static void MapRosterTraining(this WebApplication app, RouteGroupBuilder read, RouteGroupBuilder plan)
    {
        read.MapGet("/training", async (IRosterSource source, DeskDbContext db, CancellationToken ct) =>
            Results.Ok((await RosterEndpoints.LoadAsync(source, db, false, ct)).Plan.Training()));

        plan.MapPost("/training", async (RosterTrainingRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
            await SetTrainingAsync(r, Checklists.Checklists.Who(http.User), source, db, ct) is { } problem
                ? Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest)
                : Results.Ok((await RosterEndpoints.LoadAsync(source, db, false, ct)).Plan.Training()));

        plan.MapPost("/checkin", async (RosterCheckInRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
            await CheckInAsync(r, Checklists.Checklists.Who(http.User), "web", source, db, ct) is { } problem
                ? Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest)
                : Results.Ok((await RosterEndpoints.LoadAsync(source, db, false, ct)).Plan.Training()));

        plan.MapPost("/checkin/remove", async (RosterCheckInIdRequest r, DeskDbContext db, CancellationToken ct) =>
            await db.RosterCheckIns.Where(c => c.Id == r.Id).ExecuteDeleteAsync(ct) > 0 ? Results.Ok() : Results.NotFound());

        read.MapGet("/services", async (IRosterSource source, DeskDbContext db, CancellationToken ct) =>
            Results.Ok((await RosterEndpoints.LoadAsync(source, db, false, ct)).Plan.Services()));

        plan.MapPost("/services", async (RosterAddRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
            await AddAsync(r, Checklists.Checklists.Who(http.User), source, db, ct) is { } problem
                ? Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest)
                : Results.Ok((await RosterEndpoints.LoadAsync(source, db, false, ct)).Plan.Services()));

        plan.MapPost("/advanced", async (RosterAdvancedRequest r, HttpContext http, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, _) = await RosterEndpoints.LoadAsync(source, db, false, ct);
            if (roster.Find(r.Key) is not { } slot)
                return Results.Json(new Problem("That service isn't on the roster any more."), statusCode: StatusCodes.Status404NotFound);
            RosterAdvanced? mark = await db.RosterAdvanced.FindAsync([r.Key], ct);
            if (r.Advanced && mark is null)
                db.RosterAdvanced.Add(new RosterAdvanced { Slot = r.Key, Date = slot.Date, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = Checklists.Checklists.Who(http.User) });
            if (!r.Advanced && mark is not null) db.RosterAdvanced.Remove(mark);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        plan.MapPost("/person/advanced", async (RosterPersonAdvancedRequest r, IRosterSource source, DeskDbContext db, CancellationToken ct) =>
        {
            (RosterPlan roster, RosterData data) = await RosterEndpoints.LoadAsync(source, db, false, ct);
            if (data.People.FirstOrDefault(p => p.Id == r.PersonId && p.In(roster.Department)) is not { } person)
                return Results.Json(new Problem($"They aren't in {roster.Department} in Elvanto."), statusCode: StatusCodes.Status400BadRequest);
            if (roster.Roles.FirstOrDefault(n => RosterPlan.Key(n) == RosterPlan.Key(r.Position)) is not { } position)
                return Results.Json(new Problem($"The positions are {string.Join(", ", roster.Roles)}."), statusCode: StatusCodes.Status400BadRequest);
            RosterPerson? row = await db.RosterPeople.FindAsync([person.Id], ct);
            if (row is null) db.RosterPeople.Add(row = new RosterPerson { PersonId = person.Id });
            row.PersonName = person.Name;
            List<string> advanced = [.. (row.Advanced ?? []).Where(a => RosterPlan.Key(a) != RosterPlan.Key(position))];
            if (r.Advanced) advanced.Add(position);
            row.Advanced = advanced.Count > 0 ? advanced : null;
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });
    }

    /// <summary>Starts, moves on, finishes or stops someone's training; a problem in words, or null.</summary>
    internal static async Task<string?> SetTrainingAsync(RosterTrainingRequest r, string by, IRosterSource source, DeskDbContext db, CancellationToken ct)
    {
        (RosterPlan plan, RosterData data) = await RosterEndpoints.LoadAsync(source, db, false, ct);
        if (data.People.FirstOrDefault(p => p.Id == r.PersonId && p.In(plan.Department)) is not { } person)
            return $"They aren't in {plan.Department} in Elvanto.";
        if (plan.Roles.FirstOrDefault(n => RosterPlan.Key(n) == RosterPlan.Key(RosterPlan.Base(r.Position))) is not { } position)
            return $"The stations are {string.Join(", ", plan.Roles)}.";
        if (r.PerMonth is < 1 or > 8) return "Turns a month: 1 to 8.";
        RosterTraining? training = await db.RosterTrainings.FirstOrDefaultAsync(t => t.PersonId == person.Id && t.Position == position, ct);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        switch (r.Stage)
        {
            case RosterStages.Stop:
                if (training is null) return $"{person.Name} isn't training on {position}.";
                db.RosterTrainings.Remove(training);
                break;
            case RosterStages.Trained:
                if (training is not null) db.RosterTrainings.Remove(training);
                RosterPerson? row = await db.RosterPeople.FindAsync([person.Id], ct);
                if (row is null) db.RosterPeople.Add(row = new RosterPerson { PersonId = person.Id });
                row.PersonName = person.Name;
                List<string> theirs = row.Positions ?? plan.OwnPositions(person.Id);
                if (!theirs.Any(p => RosterPlan.Key(p) == RosterPlan.Key(position))) theirs = [.. theirs, position];
                row.Positions = theirs;
                break;
            default:
                if (!RosterStages.Training.Contains(r.Stage)) return "A stage is watching, running, solo, trained or stop.";
                if (training is null)
                {
                    if (plan.OwnPositions(person.Id).Any(p => RosterPlan.Key(p) == RosterPlan.Key(position)))
                        return $"{person.Name} already does {position}.";
                    db.RosterTrainings.Add(training = new RosterTraining
                    {
                        Id = Guid.NewGuid(), PersonId = person.Id, PersonName = person.Name, Position = position, Stage = r.Stage,
                        StartedAt = now, StageAt = now,
                    });
                }
                if (training.Stage != r.Stage) training.StageAt = now;
                training.Stage = r.Stage;
                training.PersonName = person.Name;
                if (r.PerMonth is not null) training.PerMonth = r.PerMonth;
                if (r.Note is not null) training.Note = r.Note.Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 300)] : null;
                training.UpdatedAt = now;
                training.UpdatedBy = by;
                break;
        }
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Records how a trainee went, for their latest turn on the station unless a date is given; a problem, or null.</summary>
    internal static async Task<string?> CheckInAsync(RosterCheckInRequest r, string by, string source, IRosterSource rosterSource, DeskDbContext db, CancellationToken ct)
    {
        if (!RosterVerdicts.All.Contains(r.Verdict)) return "How did they go: more-time, getting-there or ready.";
        if (!RosterCheckInRoles.All.Contains(r.Role)) return "As who: mentor, director or planner.";
        (RosterPlan plan, RosterData data) = await RosterEndpoints.LoadAsync(rosterSource, db, false, ct);
        if (data.People.FirstOrDefault(p => p.Id == r.PersonId && p.In(plan.Department)) is not { } person)
            return $"They aren't in {plan.Department} in Elvanto.";
        if (plan.Roles.FirstOrDefault(n => RosterPlan.Key(n) == RosterPlan.Key(RosterPlan.Base(r.Position))) is not { } position)
            return $"The stations are {string.Join(", ", plan.Roles)}.";
        RosterTraineeView? trainee = plan.Training().Trainees.FirstOrDefault(t => t.PersonId == person.Id && t.Position == position);
        DateOnly today = RosterPlan.Day(DateTimeOffset.UtcNow);
        RosterTrainingTurn? turn = r.Date is { } d
            ? trainee?.Turns.FirstOrDefault(t => t.Date == d)
            : trainee?.Turns.Where(t => t.Date <= today).OrderByDescending(t => t.Date).FirstOrDefault();
        DateOnly date = r.Date ?? turn?.Date ?? today;
        db.RosterCheckIns.Add(new RosterCheckIn
        {
            Id = Guid.NewGuid(), PersonId = person.Id, PersonName = person.Name, Position = position,
            ServiceId = plan.Slots.FirstOrDefault(s => s.Date == date && s.Name == turn?.Service)?.Service?.Id,
            Date = date, Stage = trainee?.Stage ?? "", Verdict = r.Verdict,
            Note = r.Note?.Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 500)] : null,
            By = by, Role = r.Role, Source = source, At = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Adds a type or one service of Elvanto's to the roster, on one of the desk's teams, or takes it off.</summary>
    public static async Task<string?> AddAsync(RosterAddRequest r, string who, IRosterSource source, DeskDbContext db, CancellationToken ct)
    {
        if (r.Kind is not (RosterAddKinds.Type or RosterAddKinds.Service))
            return "Add a type or a service.";
        string id = $"{r.Kind}:{r.ElvantoId}";
        RosterAdded? row = await db.RosterAdded.FindAsync([id], ct);
        if (!r.Add)
        {
            if (row is not null) db.RosterAdded.Remove(row);
            await db.SaveChangesAsync(ct);
            return null;
        }
        (RosterPlan roster, RosterData data) = await RosterEndpoints.LoadAsync(source, db, false, ct);
        if (roster.Teams.FirstOrDefault(t => string.Equals(t, r.Team?.Trim(), StringComparison.OrdinalIgnoreCase)) is not { } team)
            return $"Which team's positions: {string.Join(", ", roster.Teams)}?";
        string? name = r.Kind == RosterAddKinds.Type
            ? data.Services.LastOrDefault(s => s.Type?.Id == r.ElvantoId)?.Type!.Name
            : data.Services.FirstOrDefault(s => s.Id == r.ElvantoId) is { } s ? $"{s.Name}, {s.Start.ToOffset(ElvantoClient.Local):d MMM}" : null;
        if (name is null)
            return "Elvanto has no such service now.";
        if (row is null) db.RosterAdded.Add(row = new RosterAdded { Id = id, Kind = r.Kind, ElvantoId = r.ElvantoId });
        row.Name = name;
        row.Team = team;
        row.AddedAt = DateTimeOffset.UtcNow;
        row.AddedBy = who;
        await db.SaveChangesAsync(ct);
        return null;
    }
}
