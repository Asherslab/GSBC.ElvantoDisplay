using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;

namespace GSBC.ElvantoDisplay.Server.Rosters;

/// <summary>
/// The desk roster: Elvanto's, with the planner's choices for what Elvanto doesn't have yet (docs/desk.md, "Roster
/// planner"). Built fresh for each request from one Elvanto fetch and the plan in the database; pure, so it is tested
/// without either.
/// </summary>
/// <remarks>
/// <para>The desk's department is the Elvanto department with the most positions named like the stations ("Production
/// Ministry"). Each service's team is the sub-department rostered on it ("Sunday AM"), else the one its type usually has.
/// A team's core positions are the ones filled at half or more of its services in the last six months: auto-fill fills
/// those, and leaves trainee and other occasional positions to a person.</para>
/// <para>A service type with a service on the same weekday in at least half the weeks of the last six months is weekly:
/// past Elvanto's last service of the type, the plan expects one each week at its usual time, a year ahead.</para>
/// <para>Auto-fill takes the coming services in date order and, within each, the position with the fewest people who
/// could do it first. Of the people in Elvanto's team for the position who aren't away, on hold, at their monthly most,
/// or already on that service, it picks the one with the lowest cost: how many turns they have in the eight weeks either
/// side, how close the nearest other day is, how many turns they have that month, and a little for doing the same position
/// as last time. A stable per-service tiebreak stops the alphabet deciding.</para>
/// <para>The same day is learned from Elvanto's history (<see cref="SameDayCrews"/>): where the team mostly does every
/// service of a day, as the desk does both Sundays, a day is one turn and being on that day's other service (best of all
/// on the same position) makes someone more likely, not less. Elsewhere it costs most of all.</para>
/// </remarks>
public sealed class RosterPlan
{
    static readonly TimeSpan Recent = TimeSpan.FromDays(182);
    const int HorizonDays = 400;

    /// <summary>A service the roster covers: one Elvanto has, or one expected from its type's weekly pattern.</summary>
    public sealed class Slot
    {
        public required string Key { get; init; }
        public required DateOnly Date { get; init; }
        public required DateTimeOffset Start { get; init; }
        public required string Name { get; init; }
        public required string Team { get; init; }
        public ElvantoService? Service { get; init; }
        public required IReadOnlyList<DeskPosition> Positions { get; init; }
        public required IReadOnlySet<string> Core { get; init; }
        public bool Skipped { get; init; }
    }

    sealed record On(Slot Slot, DeskPosition Position);

    readonly DateTimeOffset _now;
    readonly DateOnly _today;
    readonly Dictionary<(string Slot, string Position), RosterPick> _picks;
    readonly List<RosterAway> _away;
    readonly Dictionary<string, RosterPerson> _rules;
    readonly Dictionary<string, ElvantoPerson> _team;
    readonly Dictionary<(string Slot, string Position), List<(string Id, string Name)>> _on = [];
    readonly Dictionary<string, List<On>> _byPerson = [];
    readonly Dictionary<string, string> _colours;
    readonly List<string> _stationOrder;

    public string Department { get; }
    public IReadOnlyList<Slot> Slots { get; }
    public DateOnly? ElvantoUntil { get; }
    public DateOnly From { get; }

    /// <summary>
    /// Whether the team mostly does every service of a day (half or more of the people on a later service were on that
    /// day's earlier one, over its history). Then a day counts as one turn, and the same day is a reason to choose someone,
    /// not against them.
    /// </summary>
    public bool SameDayCrews { get; }

    public RosterPlan(RosterData data, IReadOnlyList<(string Name, string Colour)> stations, IEnumerable<RosterPick> picks,
        IEnumerable<RosterSkip> skips, IEnumerable<RosterAway> away, IEnumerable<RosterPerson> rules, DateTimeOffset now)
    {
        _now = now;
        _today = Day(now);
        From = Day(data.From);
        _picks = picks.ToDictionary(p => (p.Slot, p.PositionId));
        _away = [.. away];
        _rules = rules.ToDictionary(r => r.PersonId);
        _colours = stations.GroupBy(s => Key(s.Name)).ToDictionary(g => g.Key, g => g.First().Colour);
        _stationOrder = [.. stations.Select(s => Key(s.Name))];

        // The desk's department: the most positions named like the stations.
        HashSet<string> stationKeys = [.. _stationOrder];
        Department = data.Services.SelectMany(s => s.Positions).Concat(data.People.SelectMany(p => p.Positions))
            .GroupBy(p => p.Department)
            .Select(g => (g.Key, Score: g.Select(p => Key(Base(p.Name))).Distinct().Count(stationKeys.Contains)))
            .Where(d => d.Score > 0 && d.Key.Length > 0)
            .OrderByDescending(d => d.Score).ThenBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => d.Key).FirstOrDefault() ?? "";
        string department = Department;
        _team = data.People.Where(p => p.Positions.Any(x => x.Department == department)).ToDictionary(p => p.Id);

        // Each service's team: the sub-department rostered on it, else its type's usual one.
        var desk = data.Services
            .Select(s => (Service: s, Positions: s.Positions.Where(p => p.Department == department).DistinctBy(p => p.Id).ToList()))
            .Where(s => s.Positions.Count > 0)
            .Select(s => (s.Service, s.Positions, Filled: s.Service.People.Where(a => s.Positions.Any(p => p.Id == a.PositionId)).ToList()))
            .ToList();
        string? TeamOf(IEnumerable<DeskPosition> positions, IEnumerable<DeskAssignment> filled) =>
            filled.Select(a => positions.First(p => p.Id == a.PositionId).Team).GroupBy(t => t)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).FirstOrDefault();
        Dictionary<string, string> typeTeam = desk.Where(d => d.Service.Type is not null && d.Filled.Count > 0)
            .GroupBy(d => d.Service.Type!.Id)
            .ToDictionary(g => g.Key, g => g.Select(d => TeamOf(d.Positions, d.Filled)!).GroupBy(t => t)
                .OrderByDescending(t => t.Count()).ThenBy(t => t.Key, StringComparer.Ordinal).First().Key);
        var services = desk
            .Select(d => (d.Service, d.Positions, d.Filled,
                Team: TeamOf(d.Positions, d.Filled) ?? (d.Service.Type is { } t ? typeTeam.GetValueOrDefault(t.Id) : null)))
            .Where(d => d.Team is not null)
            .ToList();

        // Each team's positions (in Elvanto's order), the ones ever filled, and the core ones.
        Dictionary<string, List<DeskPosition>> teamPositions = services.GroupBy(s => s.Team!)
            .ToDictionary(g => g.Key, g => g.SelectMany(s => s.Positions).Where(p => p.Team == g.Key).DistinctBy(p => p.Id).ToList());
        HashSet<string> everFilled = [.. services.SelectMany(s => s.Filled).Select(a => a.PositionId)];
        Dictionary<string, HashSet<string>> core = [];
        foreach (var g in services.GroupBy(s => s.Team!))
        {
            // Over all its recent services, empty ones too: a team no one has been rostered on lately has no core.
            var recent = g.Where(s => s.Service.Start <= now && s.Service.Start > now - Recent).ToList();
            if (recent.Count == 0) recent = [.. g.Where(s => s.Filled.Count > 0)];
            if (recent.Count == 0) continue;
            core[g.Key] = [.. teamPositions[g.Key].Where(p => recent.Count(s => s.Filled.Any(a => a.PositionId == p.Id)) * 2 >= recent.Count).Select(p => p.Id)];
        }

        IReadOnlyList<DeskPosition> PositionsFor(string team, string key) =>
            [.. teamPositions.GetValueOrDefault(team, []).Where(p => everFilled.Contains(p.Id) || core.GetValueOrDefault(team, []).Contains(p.Id) || _picks.ContainsKey((key, p.Id)))];

        // Weekly types: a service on the same weekday in at least half the weeks of the last six months.
        Dictionary<string, (DayOfWeek Day, TimeSpan Time, string Name, string Team)> weekly = [];
        foreach (var g in services.Where(s => s.Service.Type is not null && typeTeam.ContainsKey(s.Service.Type.Id)).GroupBy(s => s.Service.Type!.Id))
        {
            var recent = g.Select(s => s.Service.Start.ToOffset(ElvantoClient.Local)).Where(t => t <= now && t > now - Recent).ToList();
            if (recent.GroupBy(t => t.DayOfWeek).OrderByDescending(d => d.Count()).FirstOrDefault() is not { } best
                || best.Select(t => DateOnly.FromDateTime(t.Date)).Distinct().Count() * 7 * 2 < Recent.TotalDays)
                continue;
            TimeSpan time = best.GroupBy(t => t.TimeOfDay).OrderByDescending(t => t.Count()).ThenBy(t => t.Key).First().Key;
            weekly[g.Key] = (best.Key, time, g.Last().Service.Type!.Name, typeTeam[g.Key]);
        }

        HashSet<string> skipped = [.. skips.Select(s => s.Slot)];
        List<Slot> slots = [];
        HashSet<string> keys = [];
        foreach (var s in services.OrderBy(s => s.Service.Start))
        {
            DateOnly date = Day(s.Service.Start);
            string key = s.Service.Type is { } t && weekly.ContainsKey(t.Id) && !keys.Contains($"{t.Id}|{date:yyyy-MM-dd}")
                ? $"{t.Id}|{date:yyyy-MM-dd}" : $"svc:{s.Service.Id}|{date:yyyy-MM-dd}";
            keys.Add(key);
            slots.Add(new Slot
            {
                Key = key, Date = date, Start = s.Service.Start, Name = s.Service.Name, Team = s.Team!, Service = s.Service,
                Positions = PositionsFor(s.Team!, key), Core = core.GetValueOrDefault(s.Team!, []),
            });
        }
        ElvantoUntil = slots.Count > 0 ? slots.Max(s => s.Date) : null;
        foreach ((string typeId, var w) in weekly)
        {
            // Only past every desk service Elvanto has: a week missing before then is a week without one (Carols instead).
            DateOnly after = ElvantoUntil ?? _today.AddDays(-1);
            DateOnly d = after < _today ? _today : after.AddDays(1);
            while (d.DayOfWeek != w.Day) d = d.AddDays(1);
            for (; d <= _today.AddDays(HorizonDays); d = d.AddDays(7))
            {
                string key = $"{typeId}|{d:yyyy-MM-dd}";
                if (!keys.Add(key)) continue;
                slots.Add(new Slot
                {
                    Key = key, Date = d, Start = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue) + w.Time, ElvantoClient.Local),
                    Name = w.Name, Team = w.Team, Positions = PositionsFor(w.Team, key), Core = core.GetValueOrDefault(w.Team, []),
                    Skipped = skipped.Contains(key),
                });
            }
        }
        Slots = [.. slots.OrderBy(s => s.Start).ThenBy(s => s.Key, StringComparer.Ordinal)];

        // The team's habit: are the people on a later service mostly on that day's earlier one too (a Sunday crew)?
        int later = 0, both = 0;
        foreach (var day in services.Where(s => s.Service.Start <= now && s.Filled.Count > 0).GroupBy(s => Day(s.Service.Start)).Where(d => d.Count() > 1))
        {
            var ordered = day.OrderBy(s => s.Service.Start).ToList();
            HashSet<string> earlier = [.. ordered[0].Filled.Select(a => a.PersonId)];
            foreach (var next in ordered.Skip(1))
            {
                foreach (string id in next.Filled.Select(a => a.PersonId).Distinct())
                {
                    later++;
                    if (earlier.Contains(id)) both++;
                }
                earlier.UnionWith(next.Filled.Select(a => a.PersonId));
            }
        }
        SameDayCrews = later >= 10 && both * 2 >= later;

        // Who is on each position: Elvanto's people, else the plan's.
        foreach (Slot slot in Slots.Where(s => !s.Skipped))
            foreach (DeskPosition pos in slot.Positions)
            {
                List<(string, string)> elvanto = [.. slot.Service?.People.Where(a => a.PositionId == pos.Id).Select(a => (a.PersonId, a.Name)) ?? []];
                if (elvanto.Count > 0)
                    foreach ((string id, string name) in elvanto) Assign(slot, pos, id, name);
                else if (_picks.GetValueOrDefault((slot.Key, pos.Id)) is { PersonId.Length: > 0 } pick)
                    Assign(slot, pos, pick.PersonId, pick.PersonName);
            }
    }

    // --- The month ------------------------------------------------------------------------------------------------------

    public RosterMonthView Month(int year, int month, DateTimeOffset fetched)
    {
        DateOnly first = new(year, month, 1), last = first.AddMonths(1).AddDays(-1);
        List<Slot> slots = [.. Slots.Where(s => s.Date >= first && s.Date <= last)];
        List<DeskPosition> positions = [.. slots.SelectMany(s => s.Positions)];
        List<RosterColumn> columns = [.. positions.Select(p => p.Name).Distinct()
            .OrderBy(n => _stationOrder.IndexOf(Key(Base(n))) is var i and >= 0 ? i : 99)
            .ThenBy(n => Key(Base(n)), StringComparer.Ordinal).ThenBy(n => n.Length).ThenBy(n => n, StringComparer.Ordinal)
            .Select(n => new RosterColumn(n, _colours.GetValueOrDefault(Key(Base(n))),
                slots.Any(s => s.Positions.Any(p => p.Name == n && s.Core.Contains(p.Id)))))];

        int gaps = 0;
        List<RosterRow> rows = [];
        foreach (Slot slot in slots)
        {
            bool past = slot.Date < _today;
            List<RosterCell> cells = [];
            foreach (RosterColumn column in columns)
            {
                if (slot.Positions.FirstOrDefault(p => p.Name == column.Name) is not { } pos)
                {
                    cells.Add(new RosterCell(column.Name, null, false, []));
                    continue;
                }
                RosterPick? pick = _picks.GetValueOrDefault((slot.Key, pos.Id));
                List<DeskAssignment> elvanto = [.. slot.Service?.People.Where(a => a.PositionId == pos.Id) ?? []];
                bool isCore = slot.Core.Contains(pos.Id);
                RosterCell cell;
                if (elvanto.Count > 0)
                    cell = new RosterCell(column.Name, pos.Id, isCore, [.. elvanto.Select(a => new RosterName(a.PersonId, a.Name, RosterStates.Elvanto, Warn: past ? null : Warn(a.PersonId, slot.Date)))],
                        Planned: !past && pick is { PersonId.Length: > 0 } p && elvanto.All(a => a.PersonId != p.PersonId) ? p.PersonName : null);
                else if (!past && !slot.Skipped && pick is { PersonId.Length: > 0 })
                    cell = new RosterCell(column.Name, pos.Id, isCore,
                        [new RosterName(pick.PersonId, pick.PersonName, slot.Service is null ? RosterStates.Planned : RosterStates.ToEnter, pick.Auto, Warn(pick.PersonId, slot.Date))]);
                else
                    cell = new RosterCell(column.Name, pos.Id, isCore, [], Nobody: !past && pick is { PersonId.Length: 0 });
                if (!past && !slot.Skipped && isCore && cell.People.Count == 0 && !cell.Nobody) gaps++;
                cells.Add(cell);
            }
            rows.Add(new RosterRow(slot.Key, slot.Date, slot.Start, slot.Name, slot.Team, slot.Service?.Id, past, slot.Service is null, slot.Skipped, cells));
        }

        // The team: everyone in the department in Elvanto, and anyone else rostered this month.
        Dictionary<string, string> names = _team.Values.ToDictionary(p => p.Id, p => p.Name);
        foreach (Slot slot in slots)
            foreach (var (id, name) in slot.Positions.SelectMany(p => _on.GetValueOrDefault((slot.Key, p.Id), [])))
                names.TryAdd(id, name);
        List<RosterPersonView> people = [.. names.OrderBy(n => n.Value, StringComparer.OrdinalIgnoreCase).Select(n =>
        {
            List<On> on = _byPerson.GetValueOrDefault(n.Key, []);
            RosterPerson? rule = _rules.GetValueOrDefault(n.Key);
            List<string> roles = [.. (_team.GetValueOrDefault(n.Key)?.Positions ?? []).Where(p => p.Department == Department)
                .GroupBy(p => p.Name).OrderBy(g => _stationOrder.IndexOf(Key(Base(g.Key))) is var i and >= 0 ? i : 99).ThenBy(g => g.Key)
                .Select(g => $"{g.Key} ({string.Join(", ", g.Select(p => p.Team).Distinct())})")];
            List<On> month = [.. on.Where(o => o.Slot.Date >= first && o.Slot.Date <= last)];
            return new RosterPersonView(n.Key, n.Value, month.Count, month.Select(o => o.Slot.Date).Distinct().Count(),
                on.Where(o => o.Slot.Date < _today).Select(o => (DateOnly?)o.Slot.Date).Max(),
                on.Where(o => o.Slot.Date >= _today).Select(o => (DateOnly?)o.Slot.Date).Min(),
                roles, rule?.MaxPerMonth, rule?.OnHold ?? false,
                [.. _away.Where(a => a.PersonId == n.Key && a.To >= _today).OrderBy(a => a.From).Select(View)]);
        })];

        return new RosterMonthView($"{year:0000}-{month:00}", Department, fetched, null, columns, rows, people, ToEnter(), gaps,
            ElvantoUntil, $"{From.Year:0000}-{From.Month:00}", SameDayCrews);
    }

    /// <summary>Every coming service Elvanto has, with the planned people not yet on it there.</summary>
    public List<RosterEnterGroup> ToEnter() =>
        [.. Slots.Where(s => s.Service is not null && !s.Skipped && s.Date >= _today)
            .Select(s => new RosterEnterGroup(s.Service!.Id, s.Name, s.Start, [.. s.Positions
                .Where(p => !s.Service.People.Any(a => a.PositionId == p.Id))
                .Select(p => (p, Pick: _picks.GetValueOrDefault((s.Key, p.Id))))
                .Where(x => x.Pick is { PersonId.Length: > 0 })
                .Select(x => new RosterEntryLine($"{s.Team} {x.p.Name}", x.Pick!.PersonName, x.p.Department, x.p.Team, x.p.Name,
                    x.Pick.PersonId, Warn(x.Pick.PersonId, s.Date)))]))
            .Where(g => g.Lines.Count > 0)];

    // --- Handing the plan to Elvanto ----------------------------------------------------------------------------------------

    /// <summary>
    /// What to enter in Elvanto, what not to (Elvanto has someone else; the person is away), and the planned services
    /// Elvanto lacks, with a brief in plain text for whoever enters it: a person, or Claude in Chrome.
    /// </summary>
    public RosterHandoff Handoff(DateTimeOffset fetched)
    {
        List<RosterEnterGroup> enter = ToEnter();
        List<RosterConflict> conflicts = [.. Slots.Where(s => s.Service is not null && !s.Skipped && s.Date >= _today)
            .SelectMany(s => s.Positions.Select(p => (Slot: s, Pos: p, Pick: _picks.GetValueOrDefault((s.Key, p.Id)),
                Elvanto: s.Service!.People.Where(a => a.PositionId == p.Id).ToList())))
            .Where(x => x.Pick is { PersonId.Length: > 0 } && x.Elvanto.Count > 0 && x.Elvanto.All(a => a.PersonId != x.Pick.PersonId))
            .Select(x => new RosterConflict(x.Slot.Service!.Id, x.Slot.Name, x.Slot.Start, $"{x.Slot.Team} {x.Pos.Name}",
                string.Join(", ", x.Elvanto.Select(a => a.Name)), x.Pick!.PersonName))];
        List<RosterAwaiting> awaiting = [.. Slots.Where(s => s.Service is null && !s.Skipped && s.Date >= _today)
            .Select(s => (Slot: s, Planned: s.Positions.Count(p => _picks.GetValueOrDefault((s.Key, p.Id)) is { PersonId.Length: > 0 })))
            .Where(x => x.Planned > 0)
            .Select(x => new RosterAwaiting(x.Slot.Date, x.Slot.Start, x.Slot.Name, x.Slot.Team, x.Planned))];
        return new RosterHandoff(Brief(enter, conflicts, awaiting, fetched), enter, conflicts, awaiting, fetched);
    }

    static readonly System.Globalization.CultureInfo Au = System.Globalization.CultureInfo.GetCultureInfo("en-AU");

    static string When(DateTimeOffset t) => t.ToOffset(ElvantoClient.Local).ToString("dddd d MMMM yyyy, h:mm tt", Au).Replace("AM", "am").Replace("PM", "pm");

    static string Brief(List<RosterEnterGroup> enter, List<RosterConflict> conflicts, List<RosterAwaiting> awaiting, DateTimeOffset fetched)
    {
        System.Text.StringBuilder b = new();
        List<RosterEnterGroup> ready = [.. enter.Select(g => g with { Lines = [.. g.Lines.Where(l => l.Warn is null)] }).Where(g => g.Lines.Count > 0)];
        List<(RosterEnterGroup Group, RosterEntryLine Line)> held = [.. enter.SelectMany(g => g.Lines.Where(l => l.Warn is not null).Select(l => (g, l)))];
        b.AppendLine($"Desk roster to enter in Elvanto (from the Desk's Roster page; Elvanto as read at {When(fetched)}).");
        b.AppendLine();
        if (ready.Count == 0)
            b.AppendLine("Nothing to enter: Elvanto already has every planned person on the services it has.");
        else
        {
            int lines = ready.Sum(g => g.Lines.Count);
            b.AppendLine($"Enter {lines} {(lines == 1 ? "person" : "people")} on {ready.Count} {(ready.Count == 1 ? "service" : "services")} in Elvanto's web app. " +
                "Elvanto's API can't write rosters, so this is done by hand. For each service: open it in Elvanto (Services), go to its " +
                "volunteers, find the position by its department, team and position, and add the person. Change nothing else: leave " +
                "everyone already rostered as they are. If the person isn't offered for that position, or Elvanto asks anything " +
                "unexpected (such as whether to email them), stop and ask rather than guessing.");
            int n = 0;
            foreach (RosterEnterGroup g in ready)
            {
                b.AppendLine();
                b.AppendLine($"{++n}. {g.Name}: {When(g.Start)} (Elvanto service id {g.ServiceId})");
                foreach (RosterEntryLine l in g.Lines)
                    b.AppendLine($"   - {l.Department} > {l.Team} > {l.PositionName}: {l.Person}");
            }
        }
        if (held.Count > 0 || conflicts.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("Don't enter these (tell the planner instead):");
            foreach ((RosterEnterGroup g, RosterEntryLine l) in held)
                b.AppendLine($"   - {g.Name}, {When(g.Start)}: {l.Person} on {l.Position}. {l.Warn}.");
            foreach (RosterConflict c in conflicts)
                b.AppendLine($"   - {c.Name}, {When(c.Start)}: Elvanto has {c.InElvanto} on {c.Position}, where {c.Planned} was planned. Elvanto's stands.");
        }
        if (awaiting.Count > 0)
        {
            b.AppendLine();
            b.AppendLine($"Elvanto doesn't have these planned services yet, so their people can't be entered. Don't create them unless asked:");
            foreach (RosterAwaiting a in awaiting.Take(12))
                b.AppendLine($"   - {a.Name}, {When(a.Start)} ({a.Team}): {a.Planned} planned");
            if (awaiting.Count > 12)
                b.AppendLine($"   - and {awaiting.Count - 12} more, to {When(awaiting[^1].Start)}");
        }
        b.AppendLine();
        b.AppendLine("To check afterwards: Refresh on the Desk's Roster page (or the desk MCP's roster_handoff with fresh): each line " +
            "Elvanto has goes from the list.");
        return b.ToString();
    }

    /// <summary>Why someone shouldn't be on a service that day: away, or on hold.</summary>
    string? Warn(string personId, DateOnly date) =>
        _away.FirstOrDefault(a => a.PersonId == personId && a.From <= date && date <= a.To) is { } away
            ? away.Note is { Length: > 0 } why ? $"Away: {why}" : "Away"
            : _rules.GetValueOrDefault(personId)?.OnHold == true ? "On hold" : null;

    public static RosterAwayView View(RosterAway a) => new(a.Id, a.PersonId, a.PersonName, a.From, a.To, a.Note);

    // --- Choosing someone -------------------------------------------------------------------------------------------------

    public Slot? Find(string key) => Slots.FirstOrDefault(s => s.Key == key);

    /// <summary>Everyone in the department for one cell, best first: the team for the position, then the rest; blocked last.</summary>
    public List<RosterCandidate> Candidates(Slot slot, DeskPosition pos) =>
        [.. _team.Values
            .Select(p => (Person: p, InTeam: p.Positions.Any(x => x.Id == pos.Id), Cost: Cost(p.Id, slot, pos)))
            .OrderBy(c => c.Cost.Blocked is null ? 0 : 1).ThenBy(c => c.InTeam ? 0 : 1).ThenBy(c => c.Cost.Score)
            .ThenBy(c => c.Person.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new RosterCandidate(c.Person.Id, c.Person.Name, c.Cost.Blocked,
                c.InTeam ? c.Cost.Notes : [$"Not in Elvanto's {slot.Team} {pos.Name} team", .. c.Cost.Notes], c.InTeam))];

    /// <summary>Why someone can't be on a cell, else what counts against them (lower is better) and the facts behind it.</summary>
    (string? Blocked, List<string> Notes, double Score) Cost(string personId, Slot slot, DeskPosition pos)
    {
        List<string> notes = [];
        RosterPerson? rule = _rules.GetValueOrDefault(personId);
        if (rule?.OnHold == true)
            return ("On hold", notes, 0);
        if (_away.FirstOrDefault(a => a.PersonId == personId && a.From <= slot.Date && slot.Date <= a.To) is { } away)
            return (away.Note is { Length: > 0 } why ? $"Away: {why}" : $"Away {Span(away)}", notes, 0);
        List<On> on = [.. _byPerson.GetValueOrDefault(personId, []).Where(o => !(o.Slot.Key == slot.Key && o.Position.Id == pos.Id))];
        if (on.FirstOrDefault(o => o.Slot.Key == slot.Key) is { Position: { } other })
            return ($"On {other.Name} at this service", notes, 0);
        // Turns: days on the desk (a Sunday crew's two services are one turn), else services.
        int Turns(IEnumerable<On> list) => SameDayCrews ? list.Select(o => o.Slot.Date).Distinct().Count() : list.Count();
        List<On> monthOn = [.. on.Where(o => o.Slot.Date.Year == slot.Date.Year && o.Slot.Date.Month == slot.Date.Month)];
        int days = monthOn.Select(o => o.Slot.Date).Distinct().Count();
        if (rule?.MaxPerMonth is { } most && days >= most && monthOn.All(o => o.Slot.Date != slot.Date))
            return ($"On {days} {(days == 1 ? "day" : "days")} this month, their most", notes, 0);
        int month = Turns(monthOn.Where(o => o.Slot.Date != slot.Date));

        double score = 0;
        if (on.FirstOrDefault(o => o.Slot.Date == slot.Date) is { Slot: { } same, Position: { } samePos })
        {
            notes.Add($"On {same.Name} that day{(samePos.Name == pos.Name ? $", {samePos.Name}" : "")}");
            score += SameDayCrews ? (samePos.Name == pos.Name ? -40 : -25) : 60;
        }
        if (on.Where(o => o.Slot.Date != slot.Date).MinBy(o => Math.Abs(o.Slot.Date.DayNumber - slot.Date.DayNumber)) is { Slot: { } near })
        {
            int gap = Math.Abs(near.Date.DayNumber - slot.Date.DayNumber);
            if (gap < 21)
                notes.Add($"On {near.Date:d MMM}, {(gap == 7 ? "a week" : gap == 14 ? "two weeks" : $"{gap} days")} {(near.Date < slot.Date ? "before" : "after")}");
            score += gap < 7 ? 30 : gap < 14 ? 12 : gap < 21 ? 4 : 0;
        }
        if (month > 0) notes.Add(month == 1 ? $"1 other {(SameDayCrews ? "day" : "service")} this month" : $"{month} other {(SameDayCrews ? "days" : "services")} this month");
        score += month * 8;
        score += Turns(on.Where(o => o.Slot.Date != slot.Date && Math.Abs(o.Slot.Date.DayNumber - slot.Date.DayNumber) <= 56)) * 6;
        if (on.Where(o => o.Slot.Date < slot.Date).MaxBy(o => o.Slot.Start) is { } previous && previous.Position.Name == pos.Name)
            score += 3;
        if (on.Count == 0) notes.Add("Nothing else near");
        // Stable, per service and person: ties don't always go the same way, nor by name.
        score += Hash(personId + slot.Key) / 4.0;
        return (null, notes, score);
    }

    // --- Auto-fill ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fills the coming services' core positions in a month that have no one in Elvanto and no choice made by a person;
    /// with <paramref name="redo"/>, its earlier auto-fill choices are made again too. Returns the picks to save (Auto) and
    /// the cells whose auto pick should go, and how many cells it couldn't fill.
    /// </summary>
    public (List<RosterPick> Save, List<(string Slot, string Position)> Remove, int Left) Fill(int year, int month, bool redo, string by)
    {
        DateOnly first = new(year, month, 1), last = first.AddMonths(1).AddDays(-1);
        List<(Slot Slot, DeskPosition Pos)> targets = [];
        foreach (Slot slot in Slots.Where(s => s.Date >= first && s.Date <= last && !s.Skipped && s.Start > _now))
            foreach (DeskPosition pos in slot.Positions.Where(p => slot.Core.Contains(p.Id)))
            {
                if (slot.Service?.People.Any(a => a.PositionId == pos.Id) == true) continue;
                RosterPick? pick = _picks.GetValueOrDefault((slot.Key, pos.Id));
                if (pick is not null && (!pick.Auto || !redo)) continue;
                if (pick is not null) Unassign(slot, pos, pick.PersonId);
                targets.Add((slot, pos));
            }

        List<RosterPick> save = [];
        List<(string, string)> remove = [];
        int left = 0;
        foreach (var group in targets.GroupBy(t => t.Slot))
        {
            // The hardest position to fill first: the fewest people who could.
            var order = group.OrderBy(t => _team.Values.Count(p => p.Positions.Any(x => x.Id == t.Pos.Id) && Cost(p.Id, t.Slot, t.Pos).Blocked is null)).ToList();
            foreach ((Slot slot, DeskPosition pos) in order)
            {
                var best = _team.Values.Where(p => p.Positions.Any(x => x.Id == pos.Id))
                    .Select(p => (Person: p, Cost: Cost(p.Id, slot, pos)))
                    .Where(c => c.Cost.Blocked is null)
                    .OrderBy(c => c.Cost.Score).ThenBy(c => c.Person.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                bool had = _picks.ContainsKey((slot.Key, pos.Id));
                if (best.Person is null)
                {
                    left++;
                    if (had) remove.Add((slot.Key, pos.Id));
                    continue;
                }
                Assign(slot, pos, best.Person.Id, best.Person.Name);
                save.Add(new RosterPick
                {
                    Slot = slot.Key, PositionId = pos.Id, Date = slot.Date, PersonId = best.Person.Id, PersonName = best.Person.Name,
                    Auto = true, UpdatedAt = _now, UpdatedBy = by,
                });
            }
        }
        return (save, remove, left);
    }

    // --- Helpers --------------------------------------------------------------------------------------------------------------

    void Assign(Slot slot, DeskPosition pos, string id, string name)
    {
        if (!_on.TryGetValue((slot.Key, pos.Id), out var list)) _on[(slot.Key, pos.Id)] = list = [];
        list.Add((id, name));
        if (!_byPerson.TryGetValue(id, out var mine)) _byPerson[id] = mine = [];
        mine.Add(new On(slot, pos));
    }

    void Unassign(Slot slot, DeskPosition pos, string id)
    {
        _on.GetValueOrDefault((slot.Key, pos.Id))?.RemoveAll(x => x.Id == id);
        _byPerson.GetValueOrDefault(id)?.RemoveAll(o => o.Slot.Key == slot.Key && o.Position.Id == pos.Id);
    }

    static string Span(RosterAway a) => a.From == a.To ? $"{a.From:d MMM}" : $"{a.From:d MMM} to {a.To:d MMM}";

    public static DateOnly Day(DateTimeOffset t) => DateOnly.FromDateTime(t.ToOffset(ElvantoClient.Local).Date);

    /// <summary>Letters and digits only, lower case: "Live Stream" is the Livestream station.</summary>
    public static string Key(string s) => new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    /// <summary>"Mixer - Trainee" is a Mixer position.</summary>
    public static string Base(string name) => name.Split(" - ")[0];

    static double Hash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) h = (h ^ c) * 16777619;
        return h / (double)uint.MaxValue;
    }
}
