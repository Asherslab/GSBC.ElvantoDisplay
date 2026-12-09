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
    public const int StepMax = 60;
    public const int StepsMax = 20;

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
        List<Guid> ids = [.. tasks.Select(t => t.Id)];
        ILookup<Guid, ChecklistStep> steps = (await db.ChecklistSteps.Where(s => ids.Contains(s.TaskId)).OrderBy(s => s.Order).ToListAsync()).ToLookup(s => s.TaskId);
        Dictionary<Guid, StepTick> stepTicks = await db.StepTicks.Where(t => t.ServiceId == service.Id).ToDictionaryAsync(t => t.StepId);

        List<TaskView> views = [.. tasks
            .Where(t => withSkipped || !skipped.Contains(t.Id))
            .OrderBy(t => t.Phase == TaskPhases.Before ? 0 : 1).ThenBy(t => t.Order).ThenBy(t => t.ServiceId is null ? 0 : 1).ThenBy(t => t.CreatedAt)
            .Select(t => View(t, service, skipped.Contains(t.Id), ticks.GetValueOrDefault(t.Id), steps[t.Id], stepTicks))];
        return new ChecklistView(service.Id, service.Name, service.Start, service.Type?.Id, service.Type?.Name,
            [.. stations.Select(s => new StationChecklist(s.Id, s.Name, s.Colour, s.Kind, [.. views.Where(v => v.StationId == s.Id)], ScreenChecklists.Who(roster, s.Name)))],
            [.. views.Where(v => v.NeedsCheck && v.State == TaskStates.Done && !v.Skipped)]);
    }

    public static TaskView View(ChecklistTask t, ServiceRef? service = null, bool skipped = false, TaskTick? tick = null,
        IEnumerable<ChecklistStep>? steps = null, IReadOnlyDictionary<Guid, StepTick>? stepTicks = null) => new(
        t.Id, t.StationId, t.Phase, t.Order, t.Title, t.Hint, t.Guide, t.DueMinutes, t.NeedsCheck,
        Extra: t.ServiceId is not null, Skipped: skipped,
        State: tick?.DoneAt is null ? TaskStates.Open : tick.CheckedAt is null ? TaskStates.Done : TaskStates.Checked,
        Due: service is not null && t.DueMinutes is { } m ? service.Start.AddMinutes(m) : null,
        DoneAt: tick?.DoneAt, DoneBy: tick?.DoneAt is null ? null : tick.DoneBy,
        CheckedAt: tick?.CheckedAt, CheckedBy: tick?.CheckedBy,
        ReopenedBy: tick?.DoneAt is null ? tick?.ReopenedBy : null,
        GuidePageId: t.GuidePageId,
        Steps: steps?.Select(s => stepTicks?.GetValueOrDefault(s.Id) is { } st ? new StepView(s.Id, s.Title, st.DoneAt, st.DoneBy) : new StepView(s.Id, s.Title)).ToList() is { Count: > 0 } l ? l : null);

    /// <summary>
    /// Ticks a step at a service, or unticks it. Ticking the last open step ticks the task (as <paramref name="who"/>);
    /// unticking a step of a done task reopens the task. The problem, or null.
    /// </summary>
    public static async Task<string?> TickStepAsync(DeskDbContext db, string serviceId, ChecklistTask task, Guid stepId, bool done, string who,
        bool director, DateTimeOffset? at = null)
    {
        List<ChecklistStep> steps = await db.ChecklistSteps.Where(s => s.TaskId == task.Id).ToListAsync();
        if (steps.All(s => s.Id != stepId))
            return "That step isn't on the task any more.";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (at is { } when && when < now && now - when < TimeSpan.FromHours(12))
            now = when;
        StepTick? tick = await db.StepTicks.FindAsync(serviceId, stepId);
        if (done && tick is null)
            db.StepTicks.Add(new StepTick { ServiceId = serviceId, StepId = stepId, TaskId = task.Id, DoneAt = now, DoneBy = who });
        else if (!done && tick is not null)
            db.StepTicks.Remove(tick);
        await db.SaveChangesAsync();
        HashSet<Guid> ticked = [.. await db.StepTicks.Where(t => t.ServiceId == serviceId && t.TaskId == task.Id).Select(t => t.StepId).ToListAsync()];
        bool taskDone = await db.TaskTicks.AnyAsync(t => t.ServiceId == serviceId && t.TaskId == task.Id && t.DoneAt != null);
        if (done && !taskDone && steps.All(s => ticked.Contains(s.Id)))
            await TickAsync(db, serviceId, task, true, who, director, at);
        else if (!done && taskDone)
            await TickAsync(db, serviceId, task, false, who, director);
        return null;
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
        return await db.ChecklistSkips.AnyAsync(k => k.ServiceId == service.Id && k.TaskId == taskId) ? null : task;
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

    /// <summary>The steps cleaned up (plain, one line each, blanks dropped), or the problem.</summary>
    public static (List<string> Steps, string? Problem) Steps(IEnumerable<string> steps)
    {
        List<string> clean = [];
        foreach (string raw in steps)
        {
            (string text, string? problem) = Plain(raw, "step");
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (problem is not null) return ([], problem);
            if (text.Length == 0) continue;
            if (text.Length > StepMax) return ([], $"Keep each step to {StepMax} characters: \"{text[..20]}...\" is longer.");
            clean.Add(text);
        }
        return clean.Count > StepsMax ? ([], $"At most {StepsMax} steps: make it two tasks.") : (clean, null);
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
        (string title, string? hint, string? guide, string? problem) = await ValidateAsync(db, request);
        (List<string> stepTitles, string? stepProblem) = Steps(request.Steps ?? []);
        problem ??= stepProblem;
        if (problem is not null)
            return (null, problem, StatusCodes.Status400BadRequest);
        task ??= db.ChecklistTasks.Add(new ChecklistTask
        {
            Id = Guid.CreateVersion7(), ServiceTypeId = request.ServiceTypeId, ServiceId = request.ServiceId, CreatedAt = DateTimeOffset.UtcNow,
        }).Entity;
        // A new task, or one moved to another station or phase, goes to the end of its list.
        if (task.Order == 0 || task.StationId != request.StationId || task.Phase != request.Phase)
            task.Order = 1 + (await db.ChecklistTasks
                .Where(t => t.Id != task.Id && t.StationId == request.StationId && t.Phase == request.Phase
                    && t.ServiceTypeId == task.ServiceTypeId && t.ServiceId == task.ServiceId)
                .MaxAsync(t => (int?)t.Order) ?? 0);
        task.StationId = request.StationId;
        task.Phase = request.Phase;
        task.Title = title;
        task.Hint = hint;
        task.Guide = guide;
        task.GuidePageId = request.GuidePageId;
        task.DueMinutes = request.DueMinutes;
        task.NeedsCheck = request.NeedsCheck;
        List<ChecklistStep> steps = await db.ChecklistSteps.Where(s => s.TaskId == task.Id).OrderBy(s => s.Order).ToListAsync();
        if (request.Steps is not null)
        {
            // A step whose title stays keeps its id, and so its ticks; the rest are new, and the old ones go.
            List<ChecklistStep> kept = [];
            for (int i = 0; i < stepTitles.Count; i++)
            {
                ChecklistStep step = steps.FirstOrDefault(s => s.Title == stepTitles[i] && !kept.Contains(s))
                    ?? db.ChecklistSteps.Add(new ChecklistStep { Id = Guid.CreateVersion7(), TaskId = task.Id, Title = stepTitles[i] }).Entity;
                step.Order = i + 1;
                kept.Add(step);
            }
            db.ChecklistSteps.RemoveRange(steps.Except(kept));
            steps = kept;
        }
        await db.SaveChangesAsync();
        return (View(task, steps: steps), null, StatusCodes.Status200OK);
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
