using System.ComponentModel;
using System.Globalization;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Rosters;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace GSBC.ElvantoDisplay.Server.Mcp;

/// <summary>
/// The roster planner over MCP (docs/desk.md, "Roster planner"): the month for anyone signed in; recording who is away
/// with <see cref="Permissions.Roster"/>, as on the web UI. Choosing people and auto-fill stay on the Roster page, where
/// the choices can be seen.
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
            Team = v.People.Select(p => new { p.Name, p.ThisMonth, p.Days, p.Next, p.MaxPerMonth, p.OnHold, p.Positions, Away = p.Away.Select(a => new { a.From, a.To, a.Note }) }),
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
        RosterData data = await source.GetAsync(false);
        List<ElvantoPerson> found = [.. data.People.Where(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))];
        if (found.Count != 1)
            throw new McpException(found.Count == 0 ? $"No one called {name} is in a department in Elvanto." : $"More than one {name}: use the web UI.");
        RosterAway away = new()
        {
            Id = Guid.NewGuid(), PersonId = found[0].Id, PersonName = found[0].Name, From = from, To = to,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = Checklists.Checklists.Who(http.HttpContext!.User),
        };
        db.RosterAways.Add(away);
        await db.SaveChangesAsync();
        return RosterPlan.View(away);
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
