using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Checklists;

/// <summary>
/// The web UI's checklist API. Reading needs a signed-in person; templates and a service's changes need
/// <see cref="Permissions.Tasks"/>; ticking any station's task, and checking, need <see cref="Permissions.Direct"/>.
/// Every change wakes the Live page (and, later, the screens) through <see cref="Changes"/>.
/// </summary>
public static class ChecklistEndpoints
{
    public static void MapChecklists(this WebApplication app)
    {
        RouteGroupBuilder read = app.MapGroup("/api/checklists").RequireAuthorization(Accounts.Accounts.Person);
        RouteGroupBuilder edit = app.MapGroup("/api/checklists").RequireAuthorization(Permissions.Policy(Permissions.Tasks));
        RouteGroupBuilder direct = app.MapGroup("/api/checklists").RequireAuthorization(Permissions.Policy(Permissions.Direct));

        // --- Templates ------------------------------------------------------------------------------------------------
        read.MapGet("/templates", async (DeskDbContext db) =>
        {
            List<KnownServiceType> types = await db.ServiceTypes.OrderBy(t => t.Name).ToListAsync();
            List<ChecklistTask> tasks = await db.ChecklistTasks.Where(t => t.ServiceTypeId != null)
                .OrderBy(t => t.Phase == TaskPhases.Before ? 0 : 1).ThenBy(t => t.Order).ThenBy(t => t.CreatedAt).ToListAsync();
            ILookup<Guid, ChecklistStep> steps = (await db.ChecklistSteps.Where(s => db.ChecklistTasks.Any(t => t.Id == s.TaskId && t.ServiceTypeId != null))
                .OrderBy(s => s.Order).ToListAsync()).ToLookup(s => s.TaskId);
            return Results.Ok(new TemplatesView(
                [.. types.Select(t => new ServiceTypeView(t.Id, t.Name, [.. tasks.Where(k => k.ServiceTypeId == t.Id).Select(k => Checklists.View(k, steps: steps[k.Id]))]))],
                [.. (await db.Stations.OrderBy(s => s.Order).ToListAsync()).Select(s => new StationView(s.Id, s.Name, s.Kind, s.Order, s.Colour))]));
        });

        edit.MapPost("/tasks", async (TaskRequest request, DeskDbContext db, Changes changes) =>
        {
            (TaskView? task, string? problem, int status) = await Checklists.SaveAsync(db, request);
            if (task is null)
                return Results.Json(new Problem(problem!), statusCode: status);
            changes.Signal();
            return Results.Ok(task);
        });

        edit.MapPost("/tasks/remove", async (TaskIdRequest request, DeskDbContext db, Changes changes) =>
        {
            // Ticks keep their copy of the title, so a service's history still reads right.
            int removed = await db.ChecklistTasks.Where(t => t.Id == request.Id).ExecuteDeleteAsync();
            changes.Signal();
            return removed > 0 ? Results.Ok() : Results.NotFound();
        });

        edit.MapPost("/tasks/reorder", async (ReorderRequest request, DeskDbContext db, Changes changes) =>
        {
            List<ChecklistTask> tasks = await db.ChecklistTasks.Where(t => request.Ids.Contains(t.Id)).ToListAsync();
            if (tasks.Count != request.Ids.Count || tasks.Select(t => (t.StationId, t.Phase, t.ServiceTypeId, t.ServiceId)).Distinct().Count() != 1)
                return Results.Json(new Problem("Reorder one station's tasks, for one phase, at a time."), statusCode: StatusCodes.Status400BadRequest);
            for (int i = 0; i < request.Ids.Count; i++)
                tasks.Single(t => t.Id == request.Ids[i]).Order = i + 1;
            await db.SaveChangesAsync();
            changes.Signal();
            return Results.Ok();
        });

        // --- Services: the coming ones, and one service's changes ---------------------------------------------------------
        read.MapGet("/services", async (RunSheetCache cache, DeskDbContext db) =>
        {
            Checklists.ServiceRef? current = Checklists.Current(cache);
            List<Checklists.ServiceRef> services = current is null ? [] : [current];
            services.AddRange(cache.Roster.Where(r => r.Id != current?.Id).Select(r => new Checklists.ServiceRef(r.Id, r.Name, r.Start, r.Type)));
            List<string> ids = [.. services.Select(s => s.Id)];
            Dictionary<string, int> extras = await db.ChecklistTasks.Where(t => t.ServiceId != null && ids.Contains(t.ServiceId))
                .GroupBy(t => t.ServiceId!).ToDictionaryAsync(g => g.Key, g => g.Count());
            Dictionary<string, int> skipped = await db.ChecklistSkips.Where(k => ids.Contains(k.ServiceId))
                .GroupBy(k => k.ServiceId).ToDictionaryAsync(g => g.Key, g => g.Count());
            return Results.Ok(services.OrderBy(s => s.Start).Select(s => new UpcomingServiceView(s.Id, s.Name, s.Start, s.Type?.Id, s.Type?.Name,
                extras.GetValueOrDefault(s.Id), skipped.GetValueOrDefault(s.Id))).ToList());
        });

        read.MapGet("/services/{id}", async (string id, RunSheetCache cache, DeskDbContext db) =>
            Checklists.Find(cache, id) is { } service
                ? Results.Ok(await Checklists.ResolveAsync(db, service, withSkipped: true, cache))
                : Results.Json(new Problem("That service isn't in the next three weeks."), statusCode: StatusCodes.Status404NotFound));

        edit.MapPost("/services/skip", async (SkipRequest request, RunSheetCache cache, DeskDbContext db, Changes changes) =>
        {
            if (Checklists.Find(cache, request.ServiceId) is not { } service)
                return Results.Json(new Problem("That service isn't in the next three weeks."), statusCode: StatusCodes.Status404NotFound);
            if (await db.ChecklistTasks.FindAsync(request.TaskId) is not { ServiceTypeId: not null } task || task.ServiceTypeId != service.Type?.Id)
                return Results.Json(new Problem("That task isn't in this service's template."), statusCode: StatusCodes.Status400BadRequest);
            ChecklistSkip? skip = await db.ChecklistSkips.FindAsync(request.ServiceId, request.TaskId);
            if (request.Skip && skip is null)
                db.ChecklistSkips.Add(new ChecklistSkip { ServiceId = request.ServiceId, TaskId = request.TaskId, At = DateTimeOffset.UtcNow });
            else if (!request.Skip && skip is not null)
                db.ChecklistSkips.Remove(skip);
            await db.SaveChangesAsync();
            changes.Signal();
            return Results.Ok();
        });

        // --- Live: the service on show ------------------------------------------------------------------------------------
        read.MapGet("/live", async (RunSheetCache cache, DeskDbContext db) =>
            Checklists.Current(cache) is { } service ? Results.Ok(await Checklists.ResolveAsync(db, service, cache: cache)) : Results.NoContent());

        direct.MapPost("/tick", async (TickRequest request, HttpContext http, RunSheetCache cache, DeskDbContext db, Changes changes) =>
        {
            if (Checklists.Find(cache, request.ServiceId) is not { } service || await Checklists.TaskOnAsync(db, service, request.TaskId) is not { } task)
                return Results.Json(new Problem("That task isn't on this service's checklist any more."), statusCode: StatusCodes.Status404NotFound);
            await Checklists.TickAsync(db, service.Id, task, request.Done, Checklists.Who(http.User), director: true);
            changes.Signal();
            return Results.Ok();
        });

        direct.MapPost("/step", async (StepTickRequest request, HttpContext http, RunSheetCache cache, DeskDbContext db, Changes changes) =>
        {
            if (Checklists.Find(cache, request.ServiceId) is not { } service || await Checklists.TaskOnAsync(db, service, request.TaskId) is not { } task)
                return Results.Json(new Problem("That task isn't on this service's checklist any more."), statusCode: StatusCodes.Status404NotFound);
            if (await Checklists.TickStepAsync(db, service.Id, task, request.StepId, request.Done, Checklists.Who(http.User), director: true) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status404NotFound);
            changes.Signal();
            return Results.Ok();
        });

        direct.MapPost("/check", async (CheckRequest request, HttpContext http, RunSheetCache cache, DeskDbContext db, Changes changes) =>
        {
            if (Checklists.Find(cache, request.ServiceId) is not { } service || await Checklists.TaskOnAsync(db, service, request.TaskId) is not { } task)
                return Results.Json(new Problem("That task isn't on this service's checklist any more."), statusCode: StatusCodes.Status404NotFound);
            if (await Checklists.CheckAsync(db, service.Id, task, request.Reopen, Checklists.Who(http.User)) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status409Conflict);
            changes.Signal();
            return Results.Ok();
        });
    }
}
