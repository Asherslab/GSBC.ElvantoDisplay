using System.ComponentModel;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Checklists;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace GSBC.ElvantoDisplay.Server.Mcp;

/// <summary>
/// The checklists, over MCP: reading for anyone signed in; templates and a service's changes with
/// <see cref="Permissions.Tasks"/>; ticking and checking with <see cref="Permissions.Direct"/>, as on the web UI.
/// </summary>
[McpServerToolType]
internal sealed class ChecklistTools(DeskDbContext db, IHttpContextAccessor http, RunSheetCache cache, Changes changes)
{
    [McpServerTool(Name = "upcoming_services", Title = "Upcoming services", ReadOnly = true, Idempotent = true)]
    [Description("The service on show and those of the next three weeks, with their Elvanto service type (which picks the checklist template).")]
    public object Services()
    {
        RunSheet? current = cache.Current;
        return new[] { current is null ? null : new { current.Id, current.Name, current.Start, Type = current.Type?.Name, TypeId = current.Type?.Id, OnShow = true } }
            .Concat(cache.Roster.Where(r => r.Id != current?.Id).Select(r => new { r.Id, r.Name, r.Start, Type = r.Type?.Name, TypeId = r.Type?.Id, OnShow = false }))
            .OfType<object>().ToList();
    }

    [McpServerTool(Name = "roster", Title = "Who is rostered", ReadOnly = true, Idempotent = true)]
    [Description("""
        Who Elvanto has rostered on a service (whatever their reply), by sub-department and position in Elvanto's order, and
        who is on each checklist station (the position named like it, as the screens show it; "" when nobody is). Without a
        service id: the one on show.
        """)]
    public async Task<object> Roster([Description("Elvanto's service id (upcoming_services), or empty for the one on show.")] string? serviceId = null)
    {
        string? id = string.IsNullOrWhiteSpace(serviceId) ? cache.Current?.Id : serviceId;
        RosterService service = cache.Roster.FirstOrDefault(r => r.Id == id)
            ?? throw new McpException(id is null ? "No service is on show." : "That service isn't in the next three weeks, or has no plan.");
        List<string> stations = await db.Stations.AsNoTracking().OrderBy(s => s.Name).Select(s => s.Name).ToListAsync();
        return new
        {
            service.Id, service.Name, service.Start, Type = service.Type?.Name,
            Positions = service.Positions.Select(p => new { p.Group, p.Position, People = p.Names }),
            Stations = stations.Select(s => new { Station = s, Who = ScreenChecklists.Who(service.Positions, s) }),
        };
    }

    [McpServerTool(Name = "checklist", Title = "A service's checklist", ReadOnly = true, Idempotent = true)]
    [Description("""
        A service's checklists, per station: its type's template plus its own extras (minus tasks turned off for it), each task's
        state (open, done, checked) and who did it, and the tasks waiting for the Director's check. Without a service id: the
        one on show.
        """)]
    public async Task<ChecklistView> Checklist([Description("Elvanto's service id (upcoming_services), or empty for the one on show.")] string? serviceId = null)
    {
        Checklists.Checklists.ServiceRef service = (string.IsNullOrWhiteSpace(serviceId) ? Checklists.Checklists.Current(cache) : Checklists.Checklists.Find(cache, serviceId))
            ?? throw new McpException(string.IsNullOrWhiteSpace(serviceId) ? "No service is on show." : "That service isn't in the next three weeks.");
        return await Checklists.Checklists.ResolveAsync(db, service, withSkipped: true, cache);
    }

    [McpServerTool(Name = "checklist_templates", Title = "Checklist templates", ReadOnly = true, Idempotent = true)]
    [Description("Every Elvanto service type seen, with its template's tasks (station, before or after, order, title, hint, guide, due minutes from the start, needs a Director check), and the stations.")]
    public async Task<TemplatesView> Templates()
    {
        List<KnownServiceType> types = await db.ServiceTypes.OrderBy(t => t.Name).ToListAsync();
        List<ChecklistTask> tasks = await db.ChecklistTasks.Where(t => t.ServiceTypeId != null)
            .OrderBy(t => t.Phase == TaskPhases.Before ? 0 : 1).ThenBy(t => t.Order).ThenBy(t => t.CreatedAt).ToListAsync();
        return new TemplatesView(
            [.. types.Select(t => new ServiceTypeView(t.Id, t.Name, Checklists.Checklists.Tree(tasks.Where(k => k.ServiceTypeId == t.Id))))],
            [.. (await db.Stations.OrderBy(s => s.Order).ToListAsync()).Select(s => new StationView(s.Id, s.Name, s.Kind, s.Order, s.Colour))]);
    }

    [McpServerTool(Name = "save_checklist_task", Title = "Add or change a checklist task", Idempotent = false)]
    [Description("""
        Adds a task (no id) to a service type's template (serviceTypeId) or to one service only (serviceId), or changes one (id).
        Title: up to 40 plain ASCII characters, one row on the screen; hint: plain lines shown when it is tapped; guide: an https
        page shown as a QR code; guidePage: instead, a wiki page's address (slug), one marked "may be opened from the desk"
        (the screen shows a signed link to it); dueMinutes: minutes after the start (negative: before it, -30 is "by T-30"); phase: before or after.
        parentId: instead of serviceTypeId or serviceId, a task to add this to as a sub-task (one level only): it takes that
        task's template or service, station and phase, and the task is done once every sub-task is.
        """)]
    public async Task<TaskView> SaveTask(Guid? id, string? serviceTypeId, string? serviceId, Guid stationId, string phase, string title,
        string? hint = null, string? guide = null, int? dueMinutes = null, bool needsCheck = false, string? guidePage = null, Guid? parentId = null)
    {
        Need(Permissions.Tasks);
        Guid? pageId = null;
        if (!string.IsNullOrWhiteSpace(guidePage))
            pageId = await db.WikiPages.Where(p => p.Slug == guidePage.Trim()).Select(p => (Guid?)p.Id).FirstOrDefaultAsync()
                ?? throw new McpException("There's no wiki page at that address.");
        (TaskView? task, string? problem, _) = await Checklists.Checklists.SaveAsync(db,
            new TaskRequest(id, serviceTypeId, serviceId, stationId, phase, title, hint, guide, dueMinutes, needsCheck, pageId, parentId));
        if (task is null)
            throw new McpException(problem!);
        changes.Signal();
        return task;
    }

    [McpServerTool(Name = "copy_checklist_task", Title = "Copy a checklist task to other templates", Idempotent = false)]
    [Description("""
        Copies a template's task (id), with its sub-tasks, to the end of other service types' templates (serviceTypeIds, from
        checklist_templates), at the same station and phase. Each copy is a task of its own: later changes to one don't touch the others.
        """)]
    public async Task<string> CopyTask(Guid id, string[] serviceTypeIds)
    {
        Need(Permissions.Tasks);
        (int copied, string? problem, _) = await Checklists.Checklists.CopyAsync(db, new CopyTaskRequest(id, serviceTypeIds));
        if (problem is not null)
            throw new McpException(problem);
        changes.Signal();
        return $"Copied to {copied} template{(copied == 1 ? "" : "s")}.";
    }

    [McpServerTool(Name = "remove_checklist_task", Title = "Remove a checklist task", Destructive = true)]
    [Description("Removes a task from its template (every service of that type) or from its one service. Ticks keep their copy of its title.")]
    public async Task<string> RemoveTask(Guid id)
    {
        Need(Permissions.Tasks);
        if (await db.ChecklistTasks.Where(t => t.Id == id).ExecuteDeleteAsync() == 0)
            throw new McpException("That task no longer exists.");
        changes.Signal();
        return "Removed.";
    }

    void Need(string permission)
    {
        if (http.HttpContext?.User.HasClaim(Permissions.ClaimType, permission) != true)
            throw new McpException($"This needs the {permission} permission, which the person who connected this app doesn't have.");
    }
}
