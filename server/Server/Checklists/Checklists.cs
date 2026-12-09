using System.Security.Claims;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Checklists;

/// <summary>
/// Station checklists (docs/desk.md, "Checklists"): a template per Elvanto service type, changed for one service by extra
/// tasks or template tasks turned off, resolved live (so a template edited on Sunday morning just works), and ticked per
/// service. A task flagged for the Director goes open, done, checked: the station never sees the third state.
/// </summary>
public static class Checklists
{
    public const int TitleMax = 40;
    public const int HintMax = 600;

    /// <summary>A service the server knows from Elvanto: the one on show, or one in the next three weeks.</summary>
    public sealed record ServiceRef(string Id, string Name, DateTimeOffset Start, ServiceType? Type);

    internal static ServiceRef? Current(RunSheetCache cache) =>
        cache.Current is { } s ? new ServiceRef(s.Id, s.Name, s.Start, s.Type) : null;

    internal static ServiceRef? Find(RunSheetCache cache, string? id)
    {
        if (cache.Current is { } s && s.Id == id)
            return new ServiceRef(s.Id, s.Name, s.Start, s.Type);
        return cache.Roster.FirstOrDefault(r => r.Id == id) is { } r ? new ServiceRef(r.Id, r.Name, r.Start, r.Type) : null;
    }

    /// <summary>
    /// The service's checklists: its type's template plus its extras, minus the tasks turned off for it (kept, marked
    /// skipped, when <paramref name="withSkipped"/>: the services page turns them back on), with the ticks so far.
    /// </summary>
    internal static async Task<ChecklistView> ResolveAsync(DeskDbContext db, ServiceRef service, bool withSkipped = false, RunSheetCache? cache = null)
    {
        List<RosterPosition> roster = cache?.Roster.FirstOrDefault(r => r.Id == service.Id)?.Positions ?? [];
        string? type = service.Type?.Id;
        List<Station> stations = await db.Stations.OrderBy(s => s.Order).ToListAsync();
        List<ChecklistTask> tasks = await db.ChecklistTasks.Where(t => (type != null && t.ServiceTypeId == type) || t.ServiceId == service.Id).ToListAsync();
        HashSet<Guid> skipped = [.. await db.ChecklistSkips.Where(k => k.ServiceId == service.Id).Select(k => k.TaskId).ToListAsync()];
        Dictionary<Guid, TaskTick> ticks = await db.TaskTicks.Where(t => t.ServiceId == service.Id).ToDictionaryAsync(t => t.TaskId);

        // A sub-task is off when it or its task is.
        bool Off(ChecklistTask t) => skipped.Contains(t.Id) || (t.ParentId is { } p && skipped.Contains(p));
        TaskView Make(ChecklistTask t) => View(t, service, Off(t), ticks.GetValueOrDefault(t.Id),
            [.. Ordered(tasks.Where(c => c.ParentId == t.Id && (withSkipped || !Off(c)))).Select(Make)]);
        List<TaskView> views = [.. Ordered(tasks.Where(t => t.ParentId is null && (withSkipped || !Off(t)))).Select(Make)];
        return new ChecklistView(service.Id, service.Name, service.Start, service.Type?.Id, service.Type?.Name,
            [.. stations.Select(s => new StationChecklist(s.Id, s.Name, s.Colour, s.Kind, [.. views.Where(v => v.StationId == s.Id)], ScreenChecklists.Who(roster, s.Name)))],
            [.. WithSubtasks(views).Where(v => v.NeedsCheck && v.State == TaskStates.Done && !v.Skipped)]);
    }

    static IEnumerable<ChecklistTask> Ordered(IEnumerable<ChecklistTask> tasks) =>
        tasks.OrderBy(t => t.Phase == TaskPhases.Before ? 0 : 1).ThenBy(t => t.Order).ThenBy(t => t.ServiceId is null ? 0 : 1).ThenBy(t => t.CreatedAt);

    /// <summary>Each task, then its sub-tasks.</summary>
    public static IEnumerable<TaskView> WithSubtasks(IEnumerable<TaskView> tasks) => tasks.SelectMany(t => (IEnumerable<TaskView>)[t, .. t.Subtasks ?? []]);

    /// <summary>A template's or a list's tasks as views, each with its sub-tasks (no service: no ticks).</summary>
    public static List<TaskView> Tree(IEnumerable<ChecklistTask> tasks)
    {
        List<ChecklistTask> all = [.. tasks];
        TaskView Make(ChecklistTask t) => View(t, subtasks: [.. Ordered(all.Where(c => c.ParentId == t.Id)).Select(Make)]);
        return [.. Ordered(all.Where(t => t.ParentId is null)).Select(Make)];
    }

    public static TaskView View(ChecklistTask t, ServiceRef? service = null, bool skipped = false, TaskTick? tick = null, IReadOnlyList<TaskView>? subtasks = null) => new(
        t.Id, t.StationId, t.Phase, t.Order, t.Title, t.Hint, t.Guide, t.DueMinutes, t.NeedsCheck,
        Extra: t.ServiceId is not null, Skipped: skipped,
        State: tick?.DoneAt is null ? TaskStates.Open : tick.CheckedAt is null ? TaskStates.Done : TaskStates.Checked,
        Due: service is not null && t.DueMinutes is { } m ? service.Start.AddMinutes(m) : null,
        DoneAt: tick?.DoneAt, DoneBy: tick?.DoneAt is null ? null : tick.DoneBy,
        CheckedAt: tick?.CheckedAt, CheckedBy: tick?.CheckedBy,
        ReopenedBy: tick?.DoneAt is null ? tick?.ReopenedBy : null,
        GuidePageId: t.GuidePageId,
        Subtasks: subtasks is { Count: > 0 } ? subtasks : null,
        ParentId: t.ParentId);

    /// <summary>
    /// A task's sub-tasks on the service not done yet (those turned off don't count). A task with any can't be ticked:
    /// its last sub-task ticks it.
    /// </summary>
    public static async Task<int> OpenSubtasksAsync(DeskDbContext db, string serviceId, ChecklistTask task)
    {
        List<Guid> subs = await db.ChecklistTasks.Where(t => t.ParentId == task.Id).Select(t => t.Id).ToListAsync();
        if (subs.Count == 0) return 0;
        HashSet<Guid> off = [.. await db.ChecklistSkips.Where(k => k.ServiceId == serviceId && subs.Contains(k.TaskId)).Select(k => k.TaskId).ToListAsync()];
        HashSet<Guid> done = [.. await db.TaskTicks.Where(t => t.ServiceId == serviceId && subs.Contains(t.TaskId) && t.DoneAt != null).Select(t => t.TaskId).ToListAsync()];
        return subs.Count(id => !off.Contains(id) && !done.Contains(id));
    }

    /// <summary>
    /// Copies a template's task, with its sub-tasks, to the end of each other type's template at the same station and
    /// phase. The copies are tasks of their own: changing one later changes only it.
    /// </summary>
    public static async Task<(int Copied, string? Problem, int Status)> CopyAsync(DeskDbContext db, CopyTaskRequest request)
    {
        if (await db.ChecklistTasks.FindAsync(request.Id) is not { } task)
            return (0, "That task no longer exists.", StatusCodes.Status404NotFound);
        if (task.ServiceTypeId is null || task.ParentId is not null)
            return (0, "Only a template's task can be copied (sub-tasks go with their task).", StatusCodes.Status400BadRequest);
        List<string> types = [.. request.ServiceTypeIds.Distinct().Where(t => t != task.ServiceTypeId)];
        if (types.Count == 0)
            return (0, "Choose a service type to copy it to.", StatusCodes.Status400BadRequest);
        if (await db.ServiceTypes.CountAsync(t => types.Contains(t.Id)) != types.Count)
            return (0, "That service type isn't known here.", StatusCodes.Status400BadRequest);
        List<ChecklistTask> subs = await db.ChecklistTasks.Where(t => t.ParentId == task.Id).OrderBy(t => t.Order).ThenBy(t => t.CreatedAt).ToListAsync();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (string type in types)
        {
            int order = 1 + (await db.ChecklistTasks
                .Where(t => t.ServiceTypeId == type && t.ServiceId == null && t.ParentId == null && t.StationId == task.StationId && t.Phase == task.Phase)
                .MaxAsync(t => (int?)t.Order) ?? 0);
            ChecklistTask copy = Copy(task, type, null, order, now);
            db.ChecklistTasks.Add(copy);
            int i = 0;
            foreach (ChecklistTask sub in subs)
                db.ChecklistTasks.Add(Copy(sub, type, copy.Id, ++i, now));
        }
        await db.SaveChangesAsync();
        return (types.Count, null, StatusCodes.Status200OK);

        static ChecklistTask Copy(ChecklistTask t, string type, Guid? parent, int order, DateTimeOffset at) => new()
        {
            Id = Guid.CreateVersion7(), ServiceTypeId = type, ParentId = parent, CreatedAt = at, Order = order,
            StationId = t.StationId, Phase = t.Phase, Title = t.Title, Hint = t.Hint, Guide = t.Guide, GuidePageId = t.GuidePageId,
            DueMinutes = t.DueMinutes, NeedsCheck = t.NeedsCheck,
        };
    }

    public const string TickSubtasksFirst = "Tick its sub-tasks first: the task is done when they all are.";

    /// <summary>
    /// After a sub-task is ticked (<paramref name="ticked"/>) its task is done once every sub-task on the service is; after
    /// one is unticked or reopened, its task is open again. Ticking one never reopens a task ticked as a whole.
    /// </summary>
    static async Task FollowParentAsync(DeskDbContext db, string serviceId, ChecklistTask task, bool ticked, string who, bool director, DateTimeOffset? at)
    {
        if (task.ParentId is not { } parentId || await db.ChecklistTasks.FindAsync(parentId) is not { } parent)
            return;
        HashSet<Guid> off = [.. await db.ChecklistSkips.Where(k => k.ServiceId == serviceId).Select(k => k.TaskId).ToListAsync()];
        List<Guid> siblings = [.. (await db.ChecklistTasks.Where(t => t.ParentId == parentId).Select(t => t.Id).ToListAsync()).Where(id => !off.Contains(id))];
        int done = await db.TaskTicks.CountAsync(t => t.ServiceId == serviceId && siblings.Contains(t.TaskId) && t.DoneAt != null);
        bool parentDone = await db.TaskTicks.AnyAsync(t => t.ServiceId == serviceId && t.TaskId == parentId && t.DoneAt != null);
        if (ticked && done == siblings.Count && !parentDone)
            await TickAsync(db, serviceId, parent, true, who, director, at);
        else if (!ticked && parentDone)
            await TickAsync(db, serviceId, parent, false, who, director);
    }

    /// <summary>
    /// Ticks a task done, or un-ticks it (which clears a check too). The Director ticking a flagged task themselves makes it
    /// done and checked at once: one pair of eyes, and recorded as such.
    /// </summary>
    /// <remarks><paramref name="at"/>: when it happened, for a tick a screen queued while offline (within the last 12 hours).</remarks>
    public static async Task TickAsync(DeskDbContext db, string serviceId, ChecklistTask task, bool done, string who, bool director, DateTimeOffset? at = null)
    {
        TaskTick tick = await db.TaskTicks.FindAsync(serviceId, task.Id)
            ?? db.TaskTicks.Add(new TaskTick { ServiceId = serviceId, TaskId = task.Id }).Entity;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (at is { } when && when < now && now - when < TimeSpan.FromHours(12))
            now = when;
        tick.Title = task.Title;
        tick.StationId = task.StationId;
        if (done)
        {
            if (tick.DoneAt is null)
            {
                tick.DoneAt = now;
                tick.DoneBy = who;
            }
            tick.ReopenedAt = null;
            tick.ReopenedBy = null;
            if (director && task.NeedsCheck && tick.CheckedAt is null)
            {
                tick.CheckedAt = now;
                tick.CheckedBy = who;
            }
        }
        else
        {
            tick.DoneAt = null;
            tick.DoneBy = null;
            tick.CheckedAt = null;
            tick.CheckedBy = null;
        }
        await db.SaveChangesAsync();
        await FollowParentAsync(db, serviceId, task, done, who, director, at);
    }

    /// <summary>The Director's check of a done task, or its reopening (back to the station, saying who sent it). The problem, or null.</summary>
    public static async Task<string?> CheckAsync(DeskDbContext db, string serviceId, ChecklistTask task, bool reopen, string who)
    {
        if (await db.TaskTicks.FindAsync(serviceId, task.Id) is not { DoneAt: not null } tick)
            return "That task isn't done yet.";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (reopen)
        {
            tick.DoneAt = null;
            tick.DoneBy = null;
            tick.CheckedAt = null;
            tick.CheckedBy = null;
            tick.ReopenedAt = now;
            tick.ReopenedBy = who;
        }
        else if (tick.CheckedAt is null)
        {
            tick.CheckedAt = now;
            tick.CheckedBy = who;
        }
        await db.SaveChangesAsync();
        if (reopen) await FollowParentAsync(db, serviceId, task, false, who, director: true, null);
        return null;
    }

    /// <summary>
    /// The task, if it is on this service's checklist (its type's template or its own extras, and not turned off for it).
    /// </summary>
    public static async Task<ChecklistTask?> TaskOnAsync(DeskDbContext db, ServiceRef service, Guid taskId)
    {
        ChecklistTask? task = await db.ChecklistTasks.FindAsync(taskId);
        if (task is null || !(task.ServiceId == service.Id || (task.ServiceTypeId is not null && task.ServiceTypeId == service.Type?.Id)))
            return null;
        return await db.ChecklistSkips.AnyAsync(k => k.ServiceId == service.Id && (k.TaskId == taskId || k.TaskId == task.ParentId)) ? null : task;
    }

    /// <summary>
    /// Text for the screens, whose fonts are 7-bit ASCII: typographic quotes, dashes and ellipses become plain ones, and
    /// anything else outside ASCII is a problem to fix (an accented letter would vanish).
    /// </summary>
    public static (string Text, string? Problem) Plain(string? text, string what)
    {
        string t = (text ?? "").Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"')
            .Replace('–', '-').Replace('—', '-').Replace("…", "...").Replace(' ', ' ').Replace("\r\n", "\n");
        char? bad = t.FirstOrDefault(c => c > '~' || (c < ' ' && c != '\n'));
        return bad is { } b && b != '\0' ? (t, $"The {what} has \"{b}\", which the screens can't show. Use plain letters.") : (t, null);
    }

    /// <summary>Why a task can't be saved as asked, or null; and the cleaned-up title and hint.</summary>
    public static async Task<(string Title, string? Hint, string? Guide, string? Problem)> ValidateAsync(DeskDbContext db, TaskRequest r)
    {
        (string title, string? problem) = Plain(r.Title, "title");
        title = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        (string hint, string? hintProblem) = Plain(r.Hint, "hint");
        hint = string.Join('\n', hint.Split('\n').Select(l => l.TrimEnd())).Trim();
        string? guide = string.IsNullOrWhiteSpace(r.Guide) ? null : r.Guide.Trim();
        problem = problem ?? hintProblem
            ?? (title.Length == 0 ? "Give the task a title."
                : title.Length > TitleMax ? $"Keep the title to {TitleMax} characters: it is one row on the screen. Put the rest in the hint."
                : hint.Length > HintMax ? $"Keep the hint to {HintMax} characters."
                : guide is not null && r.GuidePageId is not null ? "Choose a wiki page or a web address as the guide, not both."
                : guide is not null && (!Uri.TryCreate(guide, UriKind.Absolute, out Uri? u) || u.Scheme != Uri.UriSchemeHttps || guide.Length > 300)
                    ? "The guide must be a web address starting https://."
                : !TaskPhases.All.Contains(r.Phase) ? "Choose before or after the service."
                : r.DueMinutes is < -24 * 60 or > 24 * 60 ? "A due time is within a day of the start."
                : (r.ServiceTypeId is null) == (r.ServiceId is null) && r.Id is null ? "A task is for a service type's template or for one service."
                : null);
        if (problem is null && !await db.Stations.AnyAsync(s => s.Id == r.StationId))
            problem = "That station no longer exists.";
        if (problem is null && r.GuidePageId is { } page && await db.WikiPages.Where(p => p.Id == page).Select(p => (bool?)p.DeskLink).FirstOrDefaultAsync() is not true)
            problem = "That wiki page isn't marked \"may be opened from the desk\", so the screens couldn't show it. Turn that on in the wiki first.";
        if (problem is null && r.Id is null && r.ServiceTypeId is { } type && !await db.ServiceTypes.AnyAsync(t => t.Id == type))
            problem = "Elvanto has no such service type.";
        if (problem is null && r.Id is null && r.ServiceId is { Length: 0 or > 64 })
            problem = "That isn't a service.";
        return (title, hint.Length > 0 ? hint : null, guide, problem);
    }

    /// <summary>Adds a task (no Id) or changes one: the saved task, or the problem (and its HTTP status).</summary>
    public static async Task<(TaskView? Task, string? Problem, int Status)> SaveAsync(DeskDbContext db, TaskRequest request)
    {
        ChecklistTask? task = null;
        if (request.Id is { } id && (task = await db.ChecklistTasks.FindAsync(id)) is null)
            return (null, "That task no longer exists.", StatusCodes.Status404NotFound);
        // A sub-task is in its task's template or service, at its station and phase.
        if ((task?.ParentId ?? (task is null ? request.ParentId : null)) is { } parentId)
        {
            if (await db.ChecklistTasks.FindAsync(parentId) is not { } parent)
                return (null, "That task no longer exists.", StatusCodes.Status404NotFound);
            if (parent.ParentId is not null)
                return (null, "A sub-task can't have sub-tasks of its own.", StatusCodes.Status400BadRequest);
            request = request with { ServiceTypeId = parent.ServiceTypeId, ServiceId = parent.ServiceId, StationId = parent.StationId, Phase = parent.Phase, ParentId = parentId };
        }
        (string title, string? hint, string? guide, string? problem) = await ValidateAsync(db, request);
        if (problem is not null)
            return (null, problem, StatusCodes.Status400BadRequest);
        task ??= db.ChecklistTasks.Add(new ChecklistTask
        {
            Id = Guid.CreateVersion7(), ServiceTypeId = request.ServiceTypeId, ServiceId = request.ServiceId, CreatedAt = DateTimeOffset.UtcNow,
            ParentId = request.ParentId,
        }).Entity;
        // A new task, or one moved to another station or phase, goes to the end of its list (a sub-task, of its task's).
        if (task.Order == 0 || task.StationId != request.StationId || task.Phase != request.Phase)
            task.Order = 1 + (await db.ChecklistTasks
                .Where(t => t.Id != task.Id && t.StationId == request.StationId && t.Phase == request.Phase
                    && t.ServiceTypeId == task.ServiceTypeId && t.ServiceId == task.ServiceId && t.ParentId == task.ParentId)
                .MaxAsync(t => (int?)t.Order) ?? 0);
        // A task moved to another station or phase takes its sub-tasks with it.
        if (task.ParentId is null && (task.StationId != request.StationId || task.Phase != request.Phase))
            foreach (ChecklistTask sub in await db.ChecklistTasks.Where(t => t.ParentId == task.Id).ToListAsync())
                (sub.StationId, sub.Phase) = (request.StationId, request.Phase);
        task.StationId = request.StationId;
        task.Phase = request.Phase;
        task.Title = title;
        task.Hint = hint;
        task.Guide = guide;
        task.GuidePageId = request.GuidePageId;
        task.DueMinutes = request.DueMinutes;
        task.NeedsCheck = request.NeedsCheck;
        await db.SaveChangesAsync();
        return (View(task, subtasks: Tree(await db.ChecklistTasks.Where(t => t.ParentId == task.Id).ToListAsync())), null, StatusCodes.Status200OK);
    }

    /// <summary>Remembers the service types Elvanto has shown, so templates can be made for them.</summary>
    internal static async Task RememberTypesAsync(DeskDbContext db, IEnumerable<ServiceType> seen, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ServiceType t in seen.DistinctBy(t => t.Id))
        {
            KnownServiceType known = await db.ServiceTypes.FindAsync([t.Id], ct) ?? db.ServiceTypes.Add(new KnownServiceType { Id = t.Id }).Entity;
            known.Name = t.Name.Length > 0 ? t.Name : known.Name;
            known.LastSeenAt = now;
        }
        await db.SaveChangesAsync(ct);
    }

    public static string Who(ClaimsPrincipal user) => user.FindFirstValue(PersonClaims.DisplayName) ?? "Someone";
}
