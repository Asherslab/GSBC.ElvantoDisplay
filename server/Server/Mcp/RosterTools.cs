using System.ComponentModel;
using System.Globalization;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Rosters;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace GSBC.ElvantoDisplay.Server.Mcp;

/// <summary>
/// The roster planner over MCP (docs/desk.md, "Roster planner"): the month, the hand-off and the rules for anyone signed
/// in; recording who is away and the rules with <see cref="Permissions.Roster"/>, as on the web UI. Choosing people and
/// auto-fill stay on the Roster page, where the choices can be seen.
/// </summary>
[McpServerToolType]
internal sealed class RosterTools(DeskDbContext db, IHttpContextAccessor http, IRosterSource source)
{
    [McpServerTool(Name = "desk_roster_month", Title = "The desk roster for a month", ReadOnly = true, Idempotent = true)]
    [Description("""
        The desk roster for a month (default: this one): each desk service with who is on each position, and where each name
        stands: "elvanto" (rostered in Elvanto), "to-enter" (planned here, Elvanto has the service but not them on it yet) or
        "planned" (planned here; Elvanto doesn't have the service yet, it's expected from its weekly pattern). Also the team
        with their days or services that month, limits and away dates, and every coming service's lines still to enter in
        Elvanto. Elvanto's API can't be written to: entering them is done by a person in Elvanto.
        """)]
    public async Task<object> Month([Description("The month as 2027-01; empty for this one.")] string? month = null)
    {
        (int year, int m) = Parse(month);
        (RosterPlan plan, RosterData data) = await RosterEndpoints.LoadAsync(source, db, false, CancellationToken.None);
        RosterMonthView v = plan.Month(year, m, data.Fetched);
        return new
        {
            v.Month, v.Department, v.ElvantoUntil, v.Gaps, CountsDays = v.SameDayCrews,
            Services = v.Rows.Select(r => new
            {
                r.Date, Start = r.Start, r.Name, r.Team, InElvanto = r.ServiceId is not null, NoService = r.Skipped,
                Positions = r.Cells.Where(c => c.PositionId is not null).Select(c => new
                {
                    Position = c.Column,
                    People = c.People.Select(p => new { p.Name, p.State, p.Warn }),
                    Open = !r.Past && c.Core && c.People.Count == 0 && !c.Nobody,
                    c.Planned,
                }),
            }),
            v.Roles,
            Team = v.People.Select(p => new { p.Name, p.ThisMonth, p.Days, p.Next, p.MaxPerMonth, p.OnHold, p.Positions, PositionsFromElvanto = !p.PositionsSet,
                Away = p.Away.Select(a => new { a.From, a.To, a.Note }), Rules = (p.Rules ?? []).Select(r => r.Text) }),
            ToEnterInElvanto = v.ToEnter,
        };
    }

    [McpServerTool(Name = "roster_handoff", Title = "The desk roster to enter in Elvanto", ReadOnly = true, Idempotent = true)]
    [Description("""
        What of the planned desk roster still has to be entered in Elvanto, which can't be written to through its API: for
        each coming service Elvanto has, the people to add, by Elvanto's department, team and position names. Also what not
        to enter (Elvanto has someone else there, or the person is now away), and the planned services Elvanto doesn't have
        yet. text: all of it as a brief for whoever enters it in Elvanto's web app, such as Claude in Chrome. fresh: read
        Elvanto again first (at most every 20 s), to check entries just made: an entered line drops out.
        """)]
    public async Task<RosterHandoff> Handoff(bool fresh = false)
    {
        (RosterPlan plan, RosterData data) = await RosterEndpoints.LoadAsync(source, db, fresh, CancellationToken.None);
        return plan.Handoff(data.Fetched);
    }

    [McpServerTool(Name = "record_away", Title = "Record someone away from the desk", Idempotent = false)]
    [Description("""
        Records that someone in the desk's Elvanto department is away from one date to another (both included, yyyy-MM-dd), so
        the planner never rosters them then. Name: as desk_roster_month's team lists it. Planned services already in those
        dates stay: they show a warning on the Roster page.
        """)]
    public async Task<object> Away(string name, DateOnly from, DateOnly to, string? note = null)
    {
        Need(Permissions.Roster);
        if (to < from) throw new McpException("The last day is before the first.");
        ElvantoPerson person = One(await source.GetAsync(false), name);
        RosterAway away = new()
        {
            Id = Guid.NewGuid(), PersonId = person.Id, PersonName = person.Name, From = from, To = to,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = Checklists.Checklists.Who(http.HttpContext!.User),
        };
        db.RosterAways.Add(away);
        await db.SaveChangesAsync();
        return RosterPlan.View(away);
    }

    [McpServerTool(Name = "roster_rules", Title = "The desk roster's rules", ReadOnly = true, Idempotent = true)]
    [Description("""
        The planners' rules about people for the desk roster's auto-fill, each in words with its id, kind and whether it
        is hard (never broken) or weighed; and the teams and positions a rule can name. Without a name: everyone's.
        """)]
    public async Task<object> Rules([Description("A person's name, or empty for everyone.")] string? name = null)
    {
        (RosterPlan plan, _) = await RosterEndpoints.LoadAsync(source, db, false, CancellationToken.None);
        List<RosterRule> rules = await db.RosterRules.AsNoTracking().OrderBy(r => r.PersonName).ThenBy(r => r.CreatedAt).ToListAsync();
        return new
        {
            Rules = rules.Where(r => string.IsNullOrWhiteSpace(name) || r.PersonName.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(r => new { r.Id, Person = r.PersonName, r.Kind, r.Arg, r.ArgName, r.Hard, Rule = RosterPlan.Text(r.Kind, r.Arg, r.ArgName, r.Hard), r.Note, r.Source }),
            plan.Teams, Positions = plan.PositionNames, Kinds = RosterRuleKinds.All,
        };
    }

    [McpServerTool(Name = "save_roster_rule", Title = "Add a desk roster rule", Idempotent = true)]
    [Description("""
        Adds a rule about someone in the desk's Elvanto department, for auto-fill. Turn what the planner says into one:
        kind avoid-position / prefer-position (arg: a position, "Mixer"), avoid-team / prefer-team (arg: a team, "Sunday
        PM"), not-with / with (arg: the other person's name; with is for a family or a lift: the same days where it can be),
        avoid-week (arg: 1 to 5, the week of the month: "not the first Sunday" is 1), per-month (arg: about how many days a
        month), gap (arg: at least how many weeks between turns), regular-position (arg: a position; on it at every service
        they're free for: "I'm always on Director unless I say otherwise"), every-time (arg: empty; on the desk every time
        they're free, with no spreading their turns out). hard: never broken (only the avoid kinds, not-with and gap can
        be), or for regular-position and every-time, auto-fill gives them every turn it can; otherwise weighed against
        everything else, which suits "would rather", "prefers", "usually". Saying the
        same rule again replaces it. Ask the planner when it isn't clear which is meant, or whether it is hard.
        """)]
    public async Task<RosterRuleView> SaveRule(string name, string kind, string arg = "", bool hard = false, string? note = null)
    {
        Need(Permissions.Roster);
        (RosterPlan plan, RosterData data) = await RosterEndpoints.LoadAsync(source, db, false, CancellationToken.None);
        ElvantoPerson person = One(data, name);
        if (kind is RosterRuleKinds.With or RosterRuleKinds.NotWith)
            arg = One(data, arg).Id;
        (RosterRule? rule, string? problem) = RosterEndpoints.MakeRule(new RosterRuleRequest(person.Id, kind, arg, hard, note), plan, data,
            Checklists.Checklists.Who(http.HttpContext!.User), "mcp");
        if (rule is null) throw new McpException(problem!);
        db.RosterRules.RemoveRange(db.RosterRules.Where(x => x.PersonId == rule.PersonId && x.Kind == rule.Kind
            && (x.Arg == rule.Arg || rule.Kind == RosterRuleKinds.PerMonth || rule.Kind == RosterRuleKinds.Gap)));
        db.RosterRules.Add(rule);
        await db.SaveChangesAsync();
        return RosterPlan.View(rule);
    }

    [McpServerTool(Name = "remove_roster_rule", Title = "Remove a desk roster rule", Destructive = true)]
    [Description("Removes a rule (its id, from roster_rules). Auto-fill stops keeping to it the next time it fills.")]
    public async Task<string> RemoveRule(Guid id)
    {
        Need(Permissions.Roster);
        return await db.RosterRules.Where(r => r.Id == id).ExecuteDeleteAsync() > 0 ? "Removed." : throw new McpException("There's no rule with that id.");
    }

    [McpServerTool(Name = "set_roster_positions", Title = "Set the positions someone does on the desk", Idempotent = true)]
    [Description("""
        Sets which desk positions someone does, by name and whatever the team ("Director", "Mixer", "Mixer - Trainee"):
        auto-fill and the Roster page's candidates go by this list, not by Elvanto's teams (rules cover AM or PM). The list
        given replaces theirs; positions null goes back to what Elvanto has them in. desk_roster_month gives the team's
        current positions; a name that isn't a position is refused with the list of them.
        """)]
    public async Task<RosterPersonView> SetPositions(string name, string[]? positions)
    {
        Need(Permissions.Roster);
        ElvantoPerson person = One(await source.GetAsync(false), name);
        (RosterPersonView? view, string? problem) = await RosterEndpoints.SetPositionsAsync(new RosterPositionsRequest(person.Id, positions),
            source, db, CancellationToken.None);
        return view ?? throw new McpException(problem ?? "Not saved.");
    }

    static ElvantoPerson One(RosterData data, string name)
    {
        List<ElvantoPerson> found = [.. data.People.Where(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))];
        return found.Count == 1 ? found[0]
            : throw new McpException(found.Count == 0 ? $"No one called {name} is in a department in Elvanto." : $"More than one {name}: use the web UI.");
    }

    static (int, int) Parse(string? month)
    {
        if (string.IsNullOrWhiteSpace(month))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow.ToOffset(ElvantoClient.Local);
            return (now.Year, now.Month);
        }
        return DateOnly.TryParseExact(month.Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d)
            ? (d.Year, d.Month) : throw new McpException("Send the month as 2027-01.");
    }

    void Need(string permission)
    {
        if (http.HttpContext?.User.HasClaim(Permissions.ClaimType, permission) != true)
            throw new McpException($"This needs the {permission} permission, which the person who connected this app doesn't have.");
    }
}
