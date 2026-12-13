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
/// could do it first. Of the people who do the position (<see cref="Does(string)"/>) who aren't away, on hold, at their monthly most,
/// or already on that service, it picks the one with the lowest cost: how many turns they have in the eight weeks either
/// side, how close the nearest other day is, how many turns they have that month, and a little for doing the same position
/// as last time. A stable per-service tiebreak stops the alphabet deciding.</para>
/// <para>The same day is learned from Elvanto's history (<see cref="SameDayCrews"/>): where the team mostly does every
/// service of a day, as the desk does both Sundays, a day is one turn and being on that day's other service (best of all
/// on the same position) makes someone more likely, not less. Elsewhere it costs most of all.</para>
/// </remarks>
public sealed partial class RosterPlan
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
    /// <summary>Each person's rules, with the pair rules (With, NotWith) also under the other person, pointing back.</summary>
    readonly Dictionary<string, List<Rule>> _personRules = [];
    readonly List<RosterRule> _ruleRows;
    readonly List<RosterLesson> _lessons;

    sealed record Rule(string Kind, string Arg, string? ArgName, bool Hard);

    /// <summary>What the planner weighs, learned from the lessons (<see cref="RosterWeights"/>).</summary>
    public RosterWeights Weights { get; }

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
        IEnumerable<RosterSkip> skips, IEnumerable<RosterAway> away, IEnumerable<RosterPerson> rules, DateTimeOffset now,
        IEnumerable<RosterRule>? personRules = null, IEnumerable<RosterLesson>? lessons = null,
        IEnumerable<RosterTraining>? training = null, IEnumerable<RosterCheckIn>? checkIns = null, IEnumerable<RosterAdvanced>? advanced = null,
        IEnumerable<RosterAdded>? added = null)
    {
        _data = data;
        _added = [.. added ?? []];
        Dictionary<string, string> addedTeam = _added.ToDictionary(a => $"{a.Kind}:{a.ElvantoId}", a => a.Team);
        string? AddedTeam(ElvantoService s) =>
            addedTeam.GetValueOrDefault($"{RosterAddKinds.Service}:{s.Id}") ?? (s.Type is { } t ? addedTeam.GetValueOrDefault($"{RosterAddKinds.Type}:{t.Id}") : null);
        _advanced = [.. (advanced ?? []).Select(a => a.Slot)];
        _training = [.. training ?? []];
        _checkIns = [.. checkIns ?? []];
        _ruleRows = [.. personRules ?? []];
        _lessons = [.. lessons ?? []];
        foreach (RosterRule r in _ruleRows)
        {
            Mine(r.PersonId).Add(new Rule(r.Kind, r.Arg, r.ArgName, r.Hard));
            if (r.Kind is RosterRuleKinds.With or RosterRuleKinds.NotWith)
                Mine(r.Arg).Add(new Rule(r.Kind, r.PersonId, r.PersonName, r.Hard));
        }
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
        _team = data.People.Where(p => p.In(department)).ToDictionary(p => p.Id);

        // Each service's team: the sub-department rostered on it, else its type's usual one.
        // Added ones too, with or without the desk's positions in Elvanto.
        var desk = data.Services
            .Select(s => (Service: s, Positions: s.Positions.Where(p => p.Department == department).DistinctBy(p => p.Id).ToList()))
            .Where(s => s.Positions.Count > 0 || AddedTeam(s.Service) is not null)
            .Select(s => (s.Service, s.Positions, Filled: s.Service.People.Where(a => s.Positions.Any(p => p.Id == a.PositionId)).ToList()))
            .ToList();
        string? TeamOf(IEnumerable<DeskPosition> positions, IEnumerable<DeskAssignment> filled) =>
            filled.Select(a => positions.First(p => p.Id == a.PositionId).Team).GroupBy(t => t)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).FirstOrDefault();
        Dictionary<string, string> typeTeam = desk.Where(d => d.Service.Type is not null && d.Filled.Count > 0)
            .GroupBy(d => d.Service.Type!.Id)
            .ToDictionary(g => g.Key, g => g.Select(d => TeamOf(d.Positions, d.Filled)!).GroupBy(t => t)
                .OrderByDescending(t => t.Count()).ThenBy(t => t.Key, StringComparer.Ordinal).First().Key);
        // A team from Elvanto (who's on it, else its type's usual team) is the desk's own; one only from being added isn't,
        // and doesn't count toward that team's core positions (Wednesdays nobody is on yet would make Sunday's look optional).
        var services = desk
            .Select(d => (d.Service, d.Positions, d.Filled,
                Native: TeamOf(d.Positions, d.Filled) ?? (d.Service.Type is { } t ? typeTeam.GetValueOrDefault(t.Id) : null), Added: AddedTeam(d.Service)))
            .Select(d => (d.Service, d.Positions, d.Filled, Team: d.Native ?? d.Added, Own: d.Native is not null))
            .Where(d => d.Team is not null)
            .ToList();
        foreach (RosterAdded a in _added.Where(a => a.Kind == RosterAddKinds.Type))
            typeTeam.TryAdd(a.ElvantoId, a.Team);

        // Each team's positions (in Elvanto's order), the ones ever filled, and the core ones.
        Dictionary<string, List<DeskPosition>> teamPositions = services.GroupBy(s => s.Team!)
            .ToDictionary(g => g.Key, g => g.SelectMany(s => s.Positions).Where(p => p.Team == g.Key).DistinctBy(p => p.Id).ToList());
        HashSet<string> everFilled = [.. services.SelectMany(s => s.Filled).Select(a => a.PositionId)];
        Dictionary<string, HashSet<string>> core = [];
        foreach (var g in services.GroupBy(s => s.Team!))
        {
            // Over all its recent services, empty ones too: a team no one has been rostered on lately has no core.
            var recent = g.Where(s => s.Own && s.Service.Start <= now && s.Service.Start > now - Recent).ToList();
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
        Weights = RosterWeights.Learn(SameDayCrews, _lessons.Select(l => (l.Why, (IReadOnlyDictionary<string, double>)Parse(l.Suggested), (IReadOnlyDictionary<string, double>)Parse(l.Chosen))));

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
                    cell = new RosterCell(column.Name, pos.Id, isCore, [.. elvanto.Select(a => new RosterName(a.PersonId, a.Name, RosterStates.Elvanto, Warn: past ? null : Warn(a.PersonId, slot, pos),
                        Flag: past ? null : AdvancedFlag(a.PersonId, slot, pos)))],
                        Planned: !past && pick is { PersonId.Length: > 0 } p && elvanto.All(a => a.PersonId != p.PersonId) ? p.PersonName : null);
                else if (!past && !slot.Skipped && pick is { PersonId.Length: > 0 })
                    cell = new RosterCell(column.Name, pos.Id, isCore,
                        [new RosterName(pick.PersonId, pick.PersonName, slot.Service is null ? RosterStates.Planned : RosterStates.ToEnter, pick.Auto, Warn(pick.PersonId, slot, pos),
                            AdvancedFlag(pick.PersonId, slot, pos))]);
                else
                    cell = new RosterCell(column.Name, pos.Id, isCore, [], Nobody: !past && pick is { PersonId.Length: 0 });
                if (!past && !slot.Skipped && isCore && cell.People.Count == 0 && !cell.Nobody) gaps++;
                cells.Add(cell);
            }
            rows.Add(new RosterRow(slot.Key, slot.Date, slot.Start, slot.Name, slot.Team, slot.Service?.Id, past, slot.Service is null, slot.Skipped, cells,
                AdvancedService(slot)));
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
            HashSet<string> does = Does(n.Key);
            List<string> roles = [.. Roles.Where(r => does.Contains(Key(r)))];
            List<On> month = [.. on.Where(o => o.Slot.Date >= first && o.Slot.Date <= last)];
            return new RosterPersonView(n.Key, n.Value, month.Count, month.Select(o => o.Slot.Date).Distinct().Count(),
                on.Where(o => o.Slot.Date < _today).Select(o => (DateOnly?)o.Slot.Date).Max(),
                on.Where(o => o.Slot.Date >= _today).Select(o => (DateOnly?)o.Slot.Date).Min(),
                roles, rule?.MaxPerMonth, rule?.OnHold ?? false,
                [.. _away.Where(a => a.PersonId == n.Key && a.To >= _today).OrderBy(a => a.From).Select(View)],
                [.. _ruleRows.Where(r => r.PersonId == n.Key).OrderBy(r => r.Hard ? 0 : 1).ThenBy(r => r.CreatedAt).Select(View)],
                rule?.Positions is not null,
                [.. Roles.Where(r => IsAdvanced(n.Key, r))]);
        })];

        return new RosterMonthView($"{year:0000}-{month:00}", Department, fetched, null, columns, rows, people, ToEnter(), gaps,
            ElvantoUntil, $"{From.Year:0000}-{From.Month:00}", SameDayCrews, Teams, PositionNames, Roles);
    }

    /// <summary>Every coming service Elvanto has, with the planned people not yet on it there.</summary>
    public List<RosterEnterGroup> ToEnter() =>
        [.. Slots.Where(s => s.Service is not null && !s.Skipped && s.Date >= _today)
            .Select(s => new RosterEnterGroup(s.Service!.Id, s.Name, s.Start, [.. s.Positions
                .Where(p => !s.Service.People.Any(a => a.PositionId == p.Id))
                .Select(p => (p, Pick: _picks.GetValueOrDefault((s.Key, p.Id))))
                .Where(x => x.Pick is { PersonId.Length: > 0 })
                .Select(x => new RosterEntryLine($"{s.Team} {x.p.Name}", x.Pick!.PersonName, x.p.Department, x.p.Team, x.p.Name,
                    x.Pick.PersonId, Warn(x.Pick.PersonId, s, x.p),
                    _team.GetValueOrDefault(x.Pick.PersonId)?.Positions.Any(e => e.Id == x.p.Id) != true))],
                !s.Service.Positions.Any(p => p.Department == Department)))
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

    // The server runs in invariant-globalization mode: English day and month names, and no "en-AU" culture to ask for.
    static readonly System.Globalization.CultureInfo Au = System.Globalization.CultureInfo.InvariantCulture;

    static string When(DateTimeOffset t) => t.ToOffset(ElvantoClient.Local).ToString("dddd d MMMM yyyy, h:mm tt", Au).Replace("AM", "am").Replace("PM", "pm");

    static string Brief(List<RosterEnterGroup> enter, List<RosterConflict> conflicts, List<RosterAwaiting> awaiting, DateTimeOffset fetched)
    {
        System.Text.StringBuilder b = new();
        List<RosterEnterGroup> ready = [.. enter.Select(g => g with { Lines = [.. g.Lines.Where(l => l.Warn is null)] }).Where(g => g.Lines.Count > 0)];
        List<(RosterEnterGroup Group, RosterEntryLine Line)> held = [.. enter.SelectMany(g => g.Lines.Where(l => l.Warn is not null).Select(l => (g, l)))];
        b.AppendLine($"Desk roster to enter in Elvanto (from Production Ministry's Roster page; Elvanto as read at {When(fetched)}).");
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
                if (g.NoPositions)
                    b.AppendLine("   (Elvanto's service has no desk positions yet: add them to it there first, under its volunteers.)");
                foreach (RosterEntryLine l in g.Lines)
                    b.AppendLine($"   - {l.Department} > {l.Team} > {l.PositionName}: {l.Person}" +
                        (l.NotInElvanto ? $" (Elvanto doesn't have them in {l.Team} > {l.PositionName}: if it won't offer them, add them to that position on their Elvanto profile first)" : ""));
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

    /// <summary>Why someone shouldn't be on a cell: away, on hold, or a hard rule it breaks.</summary>
    string? Warn(string personId, Slot slot, DeskPosition pos) =>
        _away.FirstOrDefault(a => a.PersonId == personId && a.From <= slot.Date && slot.Date <= a.To) is { } away
            ? away.Note is { Length: > 0 } why ? $"Away: {why}" : "Away"
            : _rules.GetValueOrDefault(personId)?.OnHold == true ? "On hold"
            : Breaks(personId, slot, pos, Others(personId, slot, pos), hard: true).FirstOrDefault()
            ?? (NeedsDirector(personId, pos) && !HasDirector(slot, personId) ? "In training, and no director on" : null);

    public static RosterAwayView View(RosterAway a) => new(a.Id, a.PersonId, a.PersonName, a.From, a.To, a.Note);

    // --- Choosing someone -------------------------------------------------------------------------------------------------

    public Slot? Find(string key) => Slots.FirstOrDefault(s => s.Key == key);

    /// <summary>Everyone in the department for one cell, best first: the team for the position, then the rest; blocked last.</summary>
    public List<RosterCandidate> Candidates(Slot slot, DeskPosition pos) =>
        [.. _team.Values
            .Select(p => (Person: p, InTeam: Does(p.Id, pos), Cost: Cost(p.Id, slot, pos)))
            .OrderBy(c => c.Cost.Blocked is null ? 0 : 1).ThenBy(c => c.InTeam ? 0 : 1).ThenBy(c => c.Cost.Score)
            .ThenBy(c => c.Person.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new RosterCandidate(c.Person.Id, c.Person.Name, c.Cost.Blocked,
                c.InTeam ? c.Cost.Notes : [$"Doesn't do {pos.Name} (set on their row)", .. c.Cost.Notes], c.InTeam))];

    /// <summary>Why someone can't be on a cell, else what counts against them (lower is better) and the facts behind it.</summary>
    (string? Blocked, List<string> Notes, double Score) Cost(string personId, Slot slot, DeskPosition pos) =>
        Evaluate(personId, slot, pos) is var e ? (e.Blocked, e.Notes, e.Score) : default;

    /// <summary>What the planner weighs for someone on a cell (for a lesson): each feature's value; empty if they can't be on it.</summary>
    public Dictionary<string, double> Features(string personId, Slot slot, DeskPosition pos) =>
        Evaluate(personId, slot, pos) is { Blocked: null } e ? e.Features : [];

    sealed record Eval(string? Blocked, List<string> Notes, Dictionary<string, double> Features, double Score);

    /// <summary>Someone's other turns: everything they're on but this cell.</summary>
    List<On> Others(string personId, Slot slot, DeskPosition pos) =>
        [.. _byPerson.GetValueOrDefault(personId, []).Where(o => !(o.Slot.Key == slot.Key && o.Position.Id == pos.Id))];

    /// <summary>The rules (hard, or weighed) someone would break on a cell, in words.</summary>
    IEnumerable<string> Breaks(string personId, Slot slot, DeskPosition pos, List<On> on, bool hard)
    {
        foreach (Rule r in _personRules.GetValueOrDefault(personId, []).Where(r => r.Hard == hard))
        {
            bool hit = r.Kind switch
            {
                RosterRuleKinds.AvoidPosition => Key(Base(pos.Name)) == Key(Base(r.Arg)),
                RosterRuleKinds.AvoidTeam => Key(slot.Team) == Key(r.Arg),
                RosterRuleKinds.AvoidWeek => int.TryParse(r.Arg, out int w) && WeekOfMonth(slot.Date) == w,
                RosterRuleKinds.NotWith => _byPerson.GetValueOrDefault(r.Arg, []).Any(o => o.Slot.Date == slot.Date),
                RosterRuleKinds.Gap => int.TryParse(r.Arg, out int g) && on.Any(o => o.Slot.Date != slot.Date && Math.Abs(o.Slot.Date.DayNumber - slot.Date.DayNumber) < g * 7),
                _ => false,
            };
            if (hit)
                yield return r.Kind == RosterRuleKinds.NotWith ? $"{(hard ? "Never" : "Rather not")} the same day as {r.ArgName} (on that day)" : Text(r.Kind, r.Arg, r.ArgName, r.Hard);
        }
    }

    Eval Evaluate(string personId, Slot slot, DeskPosition pos)
    {
        List<string> notes = [];
        Dictionary<string, double> f = [];
        Eval No(string why) => new(why, notes, f, 0);
        RosterPerson? rule = _rules.GetValueOrDefault(personId);
        if (rule?.OnHold == true)
            return No("On hold");
        if (_away.FirstOrDefault(a => a.PersonId == personId && a.From <= slot.Date && slot.Date <= a.To) is { } away)
            return No(away.Note is { Length: > 0 } why ? $"Away: {why}" : $"Away {Span(away)}");
        List<On> on = Others(personId, slot, pos);
        if (on.FirstOrDefault(o => o.Slot.Key == slot.Key) is { Position: { } other })
            return No($"On {other.Name} at this service");
        // Turns: days on the desk (a Sunday crew's two services are one turn), else services.
        int Turns(IEnumerable<On> list) => SameDayCrews ? list.Select(o => o.Slot.Date).Distinct().Count() : list.Count();
        List<On> monthOn = [.. on.Where(o => o.Slot.Date.Year == slot.Date.Year && o.Slot.Date.Month == slot.Date.Month)];
        int days = monthOn.Select(o => o.Slot.Date).Distinct().Count();
        if (rule?.MaxPerMonth is { } most && days >= most && monthOn.All(o => o.Slot.Date != slot.Date))
            return No($"On {days} {(days == 1 ? "day" : "days")} this month, their most");
        if (Breaks(personId, slot, pos, on, hard: true).FirstOrDefault() is { } broken)
            return No(broken);
        if (SoloTrainee(personId, pos) && AdvancedService(slot))
            return No("In training, and this service is marked advanced");
        if (NeedsDirector(personId, pos) && !HasDirector(slot, personId))
            return No("In training: on their own only with a director on");
        int month = Turns(monthOn.Where(o => o.Slot.Date != slot.Date));
        List<Rule> mine = _personRules.GetValueOrDefault(personId, []);

        if (on.FirstOrDefault(o => o.Slot.Date == slot.Date) is { Slot: { } same, Position: { } samePos })
        {
            notes.Add($"On {same.Name} that day{(samePos.Name == pos.Name ? $", {samePos.Name}" : "")}");
            f["sameDay"] = 1;
            if (samePos.Name == pos.Name) f["samePosition"] = 1;
        }
        if (on.Where(o => o.Slot.Date != slot.Date).MinBy(o => Math.Abs(o.Slot.Date.DayNumber - slot.Date.DayNumber)) is { Slot: { } near })
        {
            int gap = Math.Abs(near.Date.DayNumber - slot.Date.DayNumber);
            if (gap < 21)
                notes.Add($"On {near.Date:d MMM}, {(gap == 7 ? "a week" : gap == 14 ? "two weeks" : $"{gap} days")} {(near.Date < slot.Date ? "before" : "after")}");
            f["close"] = gap < 7 ? 1 : gap < 14 ? 0.4 : gap < 21 ? 0.13 : 0;
        }
        if (month > 0) notes.Add(month == 1 ? $"1 other {(SameDayCrews ? "day" : "service")} this month" : $"{month} other {(SameDayCrews ? "days" : "services")} this month");
        f["month"] = month;
        f["load"] = Turns(on.Where(o => o.Slot.Date != slot.Date && Math.Abs(o.Slot.Date.DayNumber - slot.Date.DayNumber) <= 56));

        // Habit, from what they've done (Elvanto's history and the plan before today).
        List<On> past = [.. on.Where(o => o.Slot.Date < _today)];
        if (past.Count >= 3)
        {
            double posShare = past.Count(o => Key(Base(o.Position.Name)) == Key(Base(pos.Name))) / (double)past.Count;
            double teamShare = past.Count(o => o.Slot.Team == slot.Team) / (double)past.Count;
            f["unusual"] = 1 - posShare;
            f["otherTeam"] = 1 - teamShare;
            if (posShare >= 0.5) notes.Add($"Usually {Base(pos.Name)}");
        }
        else
        {
            f["unusual"] = 0.5;
            f["otherTeam"] = 0.5;
        }

        // The weighed rules.
        List<string> prefPos = [.. mine.Where(r => r.Kind == RosterRuleKinds.PreferPosition).Select(r => Key(Base(r.Arg)))];
        List<string> prefTeam = [.. mine.Where(r => r.Kind == RosterRuleKinds.PreferTeam).Select(r => Key(r.Arg))];
        double notPreferred = 0;
        if (prefPos.Count > 0)
        {
            if (prefPos.Contains(Key(Base(pos.Name)))) notes.Add($"Prefers {Base(pos.Name)}");
            else notPreferred++;
        }
        if (prefTeam.Count > 0)
        {
            if (prefTeam.Contains(Key(slot.Team))) notes.Add($"Prefers {slot.Team}");
            else notPreferred++;
        }
        if (notPreferred > 0)
        {
            notes.Add("Not what they prefer");
            f["notPreferred"] = notPreferred;
        }
        List<string> avoid = [.. Breaks(personId, slot, pos, on, hard: false)];
        notes.AddRange(avoid);
        if (avoid.Count > 0) f["avoid"] = avoid.Count;
        List<string> with = [.. mine.Where(r => r.Kind == RosterRuleKinds.With && _byPerson.GetValueOrDefault(r.Arg, []).Any(o => o.Slot.Date == slot.Date))
            .Select(r => r.ArgName ?? "").Distinct()];
        if (with.Count > 0)
        {
            notes.Add($"Serves with {string.Join(", ", with)}, on that day");
            f["with"] = -with.Count;
        }
        if (mine.FirstOrDefault(r => r.Kind == RosterRuleKinds.PerMonth) is { } per && int.TryParse(per.Arg, out int n))
        {
            int turns = month + (monthOn.Any(o => o.Slot.Date == slot.Date) && SameDayCrews ? 0 : 1);
            f["target"] = turns > n ? turns - n : turns < n ? -0.5 : 0;
            notes.Add($"About {n} a month");
        }

        if (mine.FirstOrDefault(r => r.Kind == RosterRuleKinds.RegularPosition && Key(Base(r.Arg)) == Key(Base(pos.Name))) is { } regular)
        {
            notes.Add(Text(regular.Kind, regular.Arg, regular.ArgName, regular.Hard));
            f["regular"] = -1;
        }
        if (mine.FirstOrDefault(r => r.Kind == RosterRuleKinds.EveryTime) is { } every)
        {
            // They'd rather be on than rested: none of the spreading counts for them.
            notes.Add(Text(every.Kind, every.Arg, every.ArgName, every.Hard));
            f.Remove("load");
            f.Remove("close");
            f.Remove("month");
        }

        if (AdvancedService(slot))
        {
            if (IsAdvanced(personId, pos)) notes.Add($"Advanced on {Base(pos.Name)}");
            else
            {
                notes.Add($"Not marked advanced on {Base(pos.Name)}, at an advanced service");
                f["notAdvanced"] = 1;
            }
        }

        if (on.Count == 0) notes.Add("Nothing else near");
        // Stable, per service and person: ties don't always go the same way, nor by name.
        double score = Weights.Score(f) + Hash(personId + slot.Key) / 4.0;
        return new Eval(null, notes, f, score);
    }

    // --- Auto-fill ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fills the coming services' core positions, a month at a time from <paramref name="year"/>/<paramref name="month"/> for
    /// <paramref name="months"/> months, where Elvanto has no one and no person has chosen; with <paramref name="redo"/>, its
    /// earlier auto-fill choices are made again too, and without, only those that now break something (an away day, a
    /// hard rule). Returns the picks to save (Auto), the cells whose auto pick should go, and how many it couldn't fill.
    /// </summary>
    public (List<RosterPick> Save, List<(string Slot, string Position)> Remove, int Left) Fill(int year, int month, bool redo, string by, int months = 1)
    {
        List<RosterPick> save = [];
        List<(string, string)> remove = [];
        int left = 0;
        DateOnly first = new(year, month, 1);
        for (int m = 0; m < Math.Clamp(months, 1, 6); m++)
        {
            var (s, r, l) = FillMonth(first.AddMonths(m), redo, by);
            save.AddRange(s);
            remove.AddRange(r);
            left += l;
        }
        return (save, remove, left);
    }

    const double Empty = 1000, Broken = 1_000_000;
    /// <summary>A turn a regular (on a position, or on every time they can) could have had: Always, or weighed.</summary>
    const double MissHard = 400, MissSoft = 40;

    /// <summary>
    /// A month, as a whole: a first fill, hardest position first, then a search that moves one person to another cell's
    /// person, or swaps two (same day, or same position), wherever that lowers the month's total cost, until nothing does.
    /// Only the cells it is filling move; Elvanto's and a person's choices stay as they are and count as they are.
    /// </summary>
    (List<RosterPick>, List<(string, string)>, int) FillMonth(DateOnly first, bool redo, string by)
    {
        DateOnly last = first.AddMonths(1).AddDays(-1);
        List<(Slot Slot, DeskPosition Pos)> targets = [];
        foreach (Slot slot in Slots.Where(s => s.Date >= first && s.Date <= last && !s.Skipped && s.Start > _now))
            foreach (DeskPosition pos in slot.Positions.Where(p => slot.Core.Contains(p.Id) && !IsTrainee(p)))
            {
                if (slot.Service?.People.Any(a => a.PositionId == pos.Id) == true) continue;
                RosterPick? pick = _picks.GetValueOrDefault((slot.Key, pos.Id));
                if (pick is not null && !pick.Auto) continue;
                if (pick is not null && !redo && pick.PersonId.Length > 0 && Evaluate(pick.PersonId, slot, pos).Blocked is null) continue;
                if (pick is { PersonId.Length: > 0 }) Unassign(slot, pos, pick.PersonId);
                targets.Add((slot, pos));
            }
        if (targets.Count == 0)
        {
            List<RosterPick> seats = [];
            List<(string, string)> gone = [];
            PlaceTrainees(first, last, redo, by, seats, gone);
            return (seats, gone, 0);
        }

        string?[] who = new string?[targets.Count];
        List<ElvantoPerson>[] can = [.. targets.Select(t => _team.Values.Where(p => Does(p.Id, t.Pos))
            .OrderBy(p => p.Id, StringComparer.Ordinal).ToList())];
        string Name(string id) => _team.GetValueOrDefault(id)?.Name ?? id;
        HashSet<string>[] canIds = [.. can.Select(c => c.Select(p => p.Id).ToHashSet())];

        // Regulars first: someone who's on a position whenever they can is put there wherever they're free.
        foreach (var (personId, rule) in _personRules.SelectMany(kv => kv.Value.Where(r => r.Kind == RosterRuleKinds.RegularPosition).Select(r => (kv.Key, r))))
            for (int i = 0; i < targets.Count; i++)
                if (who[i] is null && canIds[i].Contains(personId) && Key(Base(targets[i].Pos.Name)) == Key(Base(rule.Arg))
                    && Evaluate(personId, targets[i].Slot, targets[i].Pos).Blocked is null)
                {
                    who[i] = personId;
                    Assign(targets[i].Slot, targets[i].Pos, personId, Name(personId));
                }

        // A first fill: service by service, the position with the fewest people who could do it first.
        foreach (var group in Enumerable.Range(0, targets.Count).GroupBy(i => targets[i].Slot.Key))
            foreach (int i in group.Where(i => who[i] is null).OrderBy(i => can[i].Count(p => Evaluate(p.Id, targets[i].Slot, targets[i].Pos).Blocked is null)))
            {
                var best = can[i].Select(p => (p.Id, E: Evaluate(p.Id, targets[i].Slot, targets[i].Pos)))
                    .Where(c => c.E.Blocked is null).OrderBy(c => c.E.Score).ThenBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
                if (best.Id is null) continue;
                who[i] = best.Id;
                Assign(targets[i].Slot, targets[i].Pos, best.Id, Name(best.Id));
            }

        // The search. A move changes the costs of the people it moves and of those with a rule pairing them.
        double CostOf(int i) => who[i] is { } id ? (Evaluate(id, targets[i].Slot, targets[i].Pos) is { Blocked: null } e ? e.Score : Broken) : Empty;
        HashSet<string> Touched(params string?[] ids)
        {
            HashSet<string> set = [];
            foreach (string id in ids.OfType<string>())
            {
                set.Add(id);
                foreach (Rule r in _personRules.GetValueOrDefault(id, []).Where(r => r.Kind is RosterRuleKinds.With or RosterRuleKinds.NotWith))
                    set.Add(r.Arg);
            }
            return set;
        }
        // Free for a cell, whatever else they're on at that service: not away, on hold, at their most, or against a hard rule.
        bool Free(string id, Slot slot, DeskPosition pos)
        {
            RosterPerson? rule = _rules.GetValueOrDefault(id);
            if (rule?.OnHold == true || _away.Any(a => a.PersonId == id && a.From <= slot.Date && slot.Date <= a.To)) return false;
            List<On> on = [.. _byPerson.GetValueOrDefault(id, []).Where(o => o.Slot.Key != slot.Key)];
            if (rule?.MaxPerMonth is { } most && on.All(o => o.Slot.Date != slot.Date)
                && on.Where(o => o.Slot.Date.Year == slot.Date.Year && o.Slot.Date.Month == slot.Date.Month).Select(o => o.Slot.Date).Distinct().Count() >= most)
                return false;
            return !Breaks(id, slot, pos, on, hard: true).Any();
        }
        // What a regular costs for the turns they could have had and haven't: their position at a service they're free
        // for, or, for someone on every time they can, a day (or service) of the desk they're free for and not on.
        double Missed(string id)
        {
            double miss = 0;
            foreach (Rule r in _personRules.GetValueOrDefault(id, []))
            {
                double each = r.Hard ? MissHard : MissSoft;
                if (r.Kind == RosterRuleKinds.RegularPosition)
                    miss += each * Enumerable.Range(0, targets.Count).Count(i => who[i] != id && canIds[i].Contains(id)
                        && Key(Base(targets[i].Pos.Name)) == Key(Base(r.Arg)) && Free(id, targets[i].Slot, targets[i].Pos));
                else if (r.Kind == RosterRuleKinds.EveryTime)
                    foreach (var turn in Enumerable.Range(0, targets.Count).Where(i => canIds[i].Contains(id))
                                 .GroupBy(i => SameDayCrews ? targets[i].Slot.Date.ToString("O") : targets[i].Slot.Key))
                    {
                        Slot one = targets[turn.First()].Slot;
                        bool onIt = _byPerson.GetValueOrDefault(id, []).Any(o => SameDayCrews ? o.Slot.Date == one.Date : o.Slot.Key == one.Key);
                        if (!onIt && turn.Any(i => Free(id, targets[i].Slot, targets[i].Pos))) miss += each;
                    }
            }
            return miss;
        }
        HashSet<string> regulars = [.. _personRules.Where(kv => kv.Value.Any(r => r.Kind is RosterRuleKinds.RegularPosition or RosterRuleKinds.EveryTime)).Select(kv => kv.Key)];
        double Sum(HashSet<string> people) => Enumerable.Range(0, targets.Count).Where(i => who[i] is { } id && people.Contains(id)).Sum(CostOf)
            + people.Where(regulars.Contains).Sum(Missed);
        void Set(int i, string? id)
        {
            if (who[i] is { } old) Unassign(targets[i].Slot, targets[i].Pos, old);
            who[i] = id;
            if (id is not null) Assign(targets[i].Slot, targets[i].Pos, id, Name(id));
        }
        List<(int, int)> pairs = [.. from a in Enumerable.Range(0, targets.Count)
                                     from b in Enumerable.Range(a + 1, targets.Count - a - 1)
                                     where targets[a].Slot.Date == targets[b].Slot.Date || Key(targets[a].Pos.Name) == Key(targets[b].Pos.Name)
                                     select (a, b)];
        for (int pass = 0; pass < 12; pass++)
        {
            bool better = false;
            for (int i = 0; i < targets.Count; i++)
                foreach (ElvantoPerson p in can[i])
                {
                    string? was = who[i];
                    if (p.Id == was) continue;
                    HashSet<string> touched = Touched(was, p.Id);
                    double before = Sum(touched) + (was is null ? Empty : 0);
                    Set(i, p.Id);
                    if (CostOf(i) < Broken && Sum(touched) < before - 1e-6) { better = true; continue; }
                    Set(i, was);
                }
            foreach ((int a, int b) in pairs)
            {
                if (who[a] is not { } x || who[b] is not { } y || x == y) continue;
                if (!can[a].Any(p => p.Id == y) || !can[b].Any(p => p.Id == x)) continue;
                HashSet<string> touched = Touched(x, y);
                double before = Sum(touched);
                Set(a, null); Set(b, null); Set(a, y); Set(b, x);
                if (CostOf(a) < Broken && CostOf(b) < Broken && Sum(touched) < before - 1e-6) { better = true; continue; }
                Set(a, null); Set(b, null); Set(a, x); Set(b, y);
            }
            if (!better) break;
        }

        List<RosterPick> save = [];
        List<(string, string)> remove = [];
        int left = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            (Slot slot, DeskPosition pos) = targets[i];
            if (who[i] is { } id && CostOf(i) < Broken)
                save.Add(new RosterPick
                {
                    Slot = slot.Key, PositionId = pos.Id, Date = slot.Date, PersonId = id, PersonName = Name(id),
                    Auto = true, UpdatedAt = _now, UpdatedBy = by,
                });
            else
            {
                left++;
                if (_picks.ContainsKey((slot.Key, pos.Id))) remove.Add((slot.Key, pos.Id));
            }
        }
        PlaceTrainees(first, last, redo, by, save, remove);
        return (save, remove, left);
    }

    // --- Advanced operators ----------------------------------------------------------------------------------------------------

    readonly HashSet<string> _advanced;

    /// <summary>Marked as needing advanced operators.</summary>
    public bool AdvancedService(Slot slot) => _advanced.Contains(slot.Key);

    /// <summary>An advanced operator on a position (its station: "Mixer - Trainee" never is).</summary>
    bool IsAdvanced(string personId, DeskPosition pos) => !IsTrainee(pos) && IsAdvanced(personId, pos.Name);

    bool IsAdvanced(string personId, string position) =>
        _rules.GetValueOrDefault(personId)?.Advanced?.Any(a => Key(a) == Key(Base(position))) == true;

    /// <summary>What to flag about someone on a service marked advanced: not advanced on it, or in training.</summary>
    string? AdvancedFlag(string personId, Slot slot, DeskPosition pos) =>
        !AdvancedService(slot) ? null
        : IsTrainee(pos) || SoloTrainee(personId, pos) ? "In training, at a service marked advanced"
        : !IsAdvanced(personId, pos) ? $"Not marked advanced on {Base(pos.Name)}"
        : null;

    // --- Rules and learning ------------------------------------------------------------------------------------------------

    List<Rule> Mine(string personId) => _personRules.TryGetValue(personId, out var list) ? list : _personRules[personId] = [];

    static Dictionary<string, double> Parse(string json)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, double>>(json) ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }

    // --- Added services ------------------------------------------------------------------------------------------------------

    readonly RosterData _data;
    readonly List<RosterAdded> _added;

    /// <summary>
    /// What's added to the roster, and what could be: Elvanto's service types with services coming that aren't on it, and
    /// its coming services that aren't (one-offs), within the roster's horizon.
    /// </summary>
    public RosterServicesView Services()
    {
        DateTimeOffset until = _now.AddDays(HorizonDays);
        HashSet<string> onRoster = [.. Slots.Where(s => s.Service is not null).Select(s => s.Service!.Id)];
        HashSet<string> typesOn = [.. Slots.Where(s => s.Service?.Type is not null).Select(s => s.Service!.Type!.Id)
            .Concat(Slots.Where(s => s.Service is null).Select(s => s.Key.Split('|')[0]))];
        List<ElvantoService> coming = [.. _data.Services.Where(s => s.Start >= _now && s.Start <= until).OrderBy(s => s.Start)];
        DateTimeOffset? Next(RosterAdded a) => coming.FirstOrDefault(s => a.Kind == RosterAddKinds.Service ? s.Id == a.ElvantoId : s.Type?.Id == a.ElvantoId)?.Start;

        List<RosterTypeChoice> types = [.. _data.Services.Where(s => s.Type is not null && !typesOn.Contains(s.Type.Id))
            .GroupBy(s => s.Type!.Id)
            .Select(g =>
            {
                List<ElvantoService> next = [.. g.Where(s => s.Start >= _now && s.Start <= until).OrderBy(s => s.Start)];
                var usual = g.Select(s => s.Start.ToOffset(ElvantoClient.Local)).GroupBy(t => (t.DayOfWeek, t.TimeOfDay))
                    .OrderByDescending(x => x.Count()).First();
                string? said = usual.Count() * 2 >= g.Count() && g.Count() >= 3
                    ? $"{usual.Key.DayOfWeek}s, {usual.First().ToString("h:mm tt", Au).ToLowerInvariant()}" : null;
                return new RosterTypeChoice(g.Key, g.Last().Type!.Name, said, next.Count, next.FirstOrDefault()?.Start);
            })
            .Where(t => t.Coming > 0)
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
        List<RosterServiceChoice> one = [.. coming.Where(s => !onRoster.Contains(s.Id))
            .Select(s => new RosterServiceChoice(s.Id, s.Name, s.Start, s.Type?.Name))];
        return new RosterServicesView(Department, Teams,
            [.. _added.OrderBy(a => a.Kind).ThenBy(a => a.Name).Select(a => new RosterAddedView(a.Kind, a.ElvantoId, a.Name, a.Team, Next(a), a.AddedBy))],
            types, one);
    }

    /// <summary>The desk's teams (Elvanto's sub-departments) and its positions' names (trainees as their position), for rules.</summary>
    public List<string> Teams => [.. _team.Values.SelectMany(p => p.Positions).Where(p => p.Department == Department).Select(p => p.Team)
        .Concat(Slots.Select(s => s.Team)).Distinct().Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The positions people are given, by name whatever the team: the department's in Elvanto, the services', and any a
    /// planner has given someone. In the stations' order. Trainee positions are left out for now: training is to come.
    /// </summary>
    public List<string> Roles => _roles ??= [.. _team.Values.SelectMany(p => p.Positions).Where(p => p.Department == Department).Select(p => p.Name)
        .Concat(Slots.SelectMany(s => s.Positions).Select(p => p.Name))
        .Concat(_rules.Values.SelectMany(r => r.Positions ?? []))
        .Where(n => !Key(n).Contains("trainee"))
        .DistinctBy(Key)
        .OrderBy(n => _stationOrder.IndexOf(Key(Base(n))) is var i and >= 0 ? i : 99).ThenBy(n => n.Contains(" - ") ? 1 : 0)
        .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];
    List<string>? _roles;

    /// <summary>
    /// The positions someone does, as keys: the planners' list where they've set one, else their positions in Elvanto's
    /// department, whatever the team. Being in Elvanto's team for a service doesn't matter: rules cover that.
    /// </summary>
    public HashSet<string> Does(string personId)
    {
        if (_does.TryGetValue(personId, out var set)) return set;
        IEnumerable<string> names = _rules.GetValueOrDefault(personId)?.Positions
            ?? _team.GetValueOrDefault(personId)?.Positions.Where(p => p.Department == Department).Select(p => p.Name) ?? [];
        // On their own in training: on the position itself, where there's a director (Evaluate).
        names = names.Where(n => !Key(n).Contains("trainee"))
            .Concat(_training.Where(t => t.PersonId == personId && t.Stage == RosterStages.Solo).Select(t => t.Position));
        return _does[personId] = [.. names.Select(Key)];
    }
    readonly Dictionary<string, HashSet<string>> _does = [];

    bool Does(string personId, DeskPosition pos) => Does(personId).Contains(Key(pos.Name));

    public List<string> PositionNames => [.. _team.Values.SelectMany(p => p.Positions).Where(p => p.Department == Department)
        .Select(p => Base(p.Name)).DistinctBy(Key)
        .OrderBy(n => _stationOrder.IndexOf(Key(n)) is var i and >= 0 ? i : 99).ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The first Sunday of a month is week 1, the eighth is week 2: whatever the day.</summary>
    public static int WeekOfMonth(DateOnly d) => (d.Day - 1) / 7 + 1;

    static readonly string[] Ordinals = ["", "first", "second", "third", "fourth", "fifth"];

    /// <summary>A rule in words: "Never Mixer", "Would rather not do Sunday PM", "Serves with Grace Holowaty".</summary>
    public static string Text(string kind, string arg, string? argName, bool hard)
    {
        int.TryParse(arg, out int n);
        return kind switch
        {
            RosterRuleKinds.AvoidPosition => hard ? $"Never {arg}" : $"Would rather not do {arg}",
            RosterRuleKinds.PreferPosition => $"Prefers {arg}",
            RosterRuleKinds.AvoidTeam => hard ? $"Never {arg}" : $"Would rather not do {arg}",
            RosterRuleKinds.PreferTeam => $"Prefers {arg}",
            RosterRuleKinds.NotWith => hard ? $"Never the same day as {argName}" : $"Rather not the same day as {argName}",
            RosterRuleKinds.With => $"Serves with {argName}",
            RosterRuleKinds.AvoidWeek => $"{(hard ? "Never" : "Rather not")} in the {(n is >= 1 and <= 5 ? Ordinals[n] : arg)} week of a month",
            RosterRuleKinds.PerMonth => $"About {arg} a month",
            RosterRuleKinds.Gap => hard ? $"At least {arg} weeks apart" : $"Rather {arg} weeks apart",
            RosterRuleKinds.RegularPosition => hard ? $"{arg} every time they're free" : $"{arg} whenever they can",
            RosterRuleKinds.EveryTime => hard ? "On every time they're free" : "On whenever they can",
            _ => kind,
        };
    }

    public static RosterRuleView View(RosterRule r) =>
        new(r.Id, r.PersonId, r.PersonName, r.Kind, r.Arg, r.ArgName, r.Hard, Text(r.Kind, r.Arg, r.ArgName, r.Hard), r.Note, r.Source);

    /// <summary>How the planner weighs people now, and the lessons behind it, newest first.</summary>
    public RosterLearningView Learning() => new(Weights.View(),
        [.. _lessons.OrderByDescending(l => l.CreatedAt).Select(l => new RosterLessonView(l.Id, l.Date,
            Find(l.Slot)?.Positions.FirstOrDefault(p => p.Id == l.PositionId) is { } pos ? $"{Find(l.Slot)!.Team} {pos.Name}" : l.PositionId,
            l.FromName, l.ToName, l.Why, l.CreatedBy, l.CreatedAt))],
        _ruleRows.Count);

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
