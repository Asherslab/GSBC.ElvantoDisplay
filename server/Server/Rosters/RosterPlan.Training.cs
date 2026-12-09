using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;

namespace GSBC.ElvantoDisplay.Server.Rosters;

/// <summary>
/// Training (docs/desk.md, "Training"). Someone training on a station watches beside a trained person, then runs it while
/// one oversees: both in Elvanto's "- Trainee" position for the station, an extra seat, so the station is still covered.
/// Then they go on alone (the position itself), only at a service with a director on. Trained, the position is theirs.
/// </summary>
/// <remarks>
/// Auto-fill gives each trainee watching or running about their pace of turns a month (two unless set), after it has filled
/// the month: at services where someone else is on the station to sit with, they're free, and Elvanto has a trainee seat
/// for it. Of those, it prefers the mentor they had last, turns a fortnight or more apart, and sooner over later.
/// </remarks>
public sealed partial class RosterPlan
{
    readonly List<RosterTraining> _training;
    readonly List<RosterCheckIn> _checkIns;

    const int DefaultPace = 2;

    /// <summary>A "- Trainee" position ("Mixer - Trainee").</summary>
    public static bool IsTrainee(DeskPosition p) => IsTrainee(p.Name);

    public static bool IsTrainee(string name) => Key(name).Contains("trainee");

    /// <summary>The station a position is for, as a key: "Mixer - Trainee" is the mixer's.</summary>
    static string StationKey(DeskPosition p) => Key(Base(p.Name));

    RosterTraining? TrainingOn(string personId, string stationKey) =>
        _training.FirstOrDefault(t => t.PersonId == personId && Key(t.Position) == stationKey);

    /// <summary>On their own in training on this position, rather than trained on it.</summary>
    /// <remarks>Training on Director itself, there's no other director to watch: they just go on.</remarks>
    bool SoloTrainee(string personId, DeskPosition pos) =>
        !IsTrainee(pos) && TrainingOn(personId, StationKey(pos)) is { Stage: RosterStages.Solo };

    bool NeedsDirector(string personId, DeskPosition pos) => SoloTrainee(personId, pos) && Key(pos.Name) != "director";

    /// <summary>Someone (not <paramref name="besides"/>) is on a Director position at the service.</summary>
    bool HasDirector(Slot slot, string besides) =>
        slot.Positions.Where(p => Key(p.Name) == "director")
            .Any(p => _on.GetValueOrDefault((slot.Key, p.Id), []).Any(x => x.Id != besides));

    /// <summary>The station's trainee seat at a service, and the position itself.</summary>
    static (DeskPosition? Seat, DeskPosition? Station) Seats(Slot slot, string stationKey) =>
        (slot.Positions.FirstOrDefault(p => IsTrainee(p) && StationKey(p) == stationKey),
         slot.Positions.FirstOrDefault(p => !IsTrainee(p) && Key(p.Name) == stationKey));

    /// <summary>Who is on the station at a service, other than the trainee: their mentor.</summary>
    (string Id, string Name)? Mentor(Slot slot, DeskPosition? station, string trainee) =>
        station is null ? null : _on.GetValueOrDefault((slot.Key, station.Id), []).Where(x => x.Id != trainee).Select(x => ((string, string)?)x).FirstOrDefault();

    /// <summary>A trainee can take a seat: not away, on hold, at their most, on the service already, or against a hard rule.</summary>
    bool FreeForSeat(string id, Slot slot, DeskPosition seat)
    {
        RosterPerson? rule = _rules.GetValueOrDefault(id);
        if (rule?.OnHold == true || _away.Any(a => a.PersonId == id && a.From <= slot.Date && slot.Date <= a.To)) return false;
        List<On> on = Others(id, slot, seat);
        if (on.Any(o => o.Slot.Key == slot.Key)) return false;
        if (rule?.MaxPerMonth is { } most && on.All(o => o.Slot.Date != slot.Date)
            && on.Where(o => o.Slot.Date.Year == slot.Date.Year && o.Slot.Date.Month == slot.Date.Month).Select(o => o.Slot.Date).Distinct().Count() >= most)
            return false;
        return !Breaks(id, slot, seat, on, hard: true).Any();
    }

    /// <summary>
    /// Gives trainees their turns in a month's coming services, after the month is filled (see the class remarks). Its
    /// own earlier trainee picks stay unless <paramref name="redo"/> or they no longer work (no one to sit with, or the
    /// trainee can't); <paramref name="save"/> and <paramref name="remove"/> get what changes.
    /// </summary>
    void PlaceTrainees(DateOnly first, DateOnly last, bool redo, string by, List<RosterPick> save, List<(string, string)> remove)
    {
        List<Slot> month = [.. Slots.Where(s => s.Date >= first && s.Date <= last && !s.Skipped && s.Start > _now)];
        HashSet<(string, string)> dropped = [];

        // Its own seats from before: kept, or let go.
        foreach (Slot slot in month)
            foreach (DeskPosition seat in slot.Positions.Where(IsTrainee))
                if (_picks.GetValueOrDefault((slot.Key, seat.Id)) is { Auto: true, PersonId.Length: > 0 } pick)
                {
                    bool keep = !redo && !AdvancedService(slot) && TrainingOn(pick.PersonId, StationKey(seat)) is { Stage: RosterStages.Watching or RosterStages.Running }
                        && Mentor(slot, Seats(slot, StationKey(seat)).Station, pick.PersonId) is not null;
                    Unassign(slot, seat, pick.PersonId);
                    if (keep && FreeForSeat(pick.PersonId, slot, seat))
                        Assign(slot, seat, pick.PersonId, pick.PersonName);
                    else
                        dropped.Add((slot.Key, seat.Id));
                }

        foreach (RosterTraining t in _training.Where(t => t.Stage is RosterStages.Watching or RosterStages.Running).OrderBy(t => t.StartedAt))
        {
            string station = Key(t.Position);
            int Turns() => month.Count(s => Seats(s, station).Seat is { } seat && _on.GetValueOrDefault((s.Key, seat.Id), []).Any(x => x.Id == t.PersonId));
            int want = (t.PerMonth ?? DefaultPace) - Turns();
            while (want-- > 0)
            {
                // Their turns, past and planned, for spacing; their last mentor, for keeping the same one.
                List<DateOnly> theirs = [.. Slots.Where(s => Seats(s, station).Seat is { } seat && _on.GetValueOrDefault((s.Key, seat.Id), []).Any(x => x.Id == t.PersonId)).Select(s => s.Date)];
                string? lastMentor = Slots.Where(s => s.Date < first && Seats(s, station).Seat is { } seat && _on.GetValueOrDefault((s.Key, seat.Id), []).Any(x => x.Id == t.PersonId))
                    .OrderByDescending(s => s.Start).Select(s => Mentor(s, Seats(s, station).Station, t.PersonId)?.Id).FirstOrDefault();
                var best = month
                    .Select(s => (Slot: s, Seats: Seats(s, station)))
                    .Where(x => x.Seats.Seat is { } seat && _on.GetValueOrDefault((x.Slot.Key, seat.Id), []).Count == 0
                        && x.Slot.Service?.People.Any(a => a.PositionId == seat.Id) != true
                        && _picks.GetValueOrDefault((x.Slot.Key, seat.Id)) is null or { Auto: true }
                        && Mentor(x.Slot, x.Seats.Station, t.PersonId) is not null
                        && !AdvancedService(x.Slot)
                        && FreeForSeat(t.PersonId, x.Slot, seat))
                    .Select(x =>
                    {
                        int near = theirs.Count == 0 ? 99 : theirs.Min(d => Math.Abs(d.DayNumber - x.Slot.Date.DayNumber));
                        double cost = (near < 7 ? 60 : near < 14 ? 20 : 0)
                            + (lastMentor is not null && Mentor(x.Slot, x.Seats.Station, t.PersonId)?.Id != lastMentor ? 8 : 0)
                            + (x.Slot.Date.DayNumber - first.DayNumber) * 0.2
                            + Hash(t.PersonId + x.Slot.Key) / 8.0;
                        return (x.Slot, Seat: x.Seats.Seat!, Cost: cost);
                    })
                    .OrderBy(x => x.Cost).FirstOrDefault();
                if (best.Slot is null) break;
                Assign(best.Slot, best.Seat, t.PersonId, t.PersonName);
                dropped.Remove((best.Slot.Key, best.Seat.Id));
                save.Add(new RosterPick
                {
                    Slot = best.Slot.Key, PositionId = best.Seat.Id, Date = best.Slot.Date, PersonId = t.PersonId, PersonName = t.PersonName,
                    Auto = true, UpdatedAt = _now, UpdatedBy = by,
                });
            }
        }
        remove.AddRange(dropped);
    }

    /// <summary>The positions someone does as their own (not in training), by name: the planners' list, else Elvanto's.</summary>
    public List<string> OwnPositions(string personId)
    {
        HashSet<string> own = [.. (_rules.GetValueOrDefault(personId)?.Positions
            ?? _team.GetValueOrDefault(personId)?.Positions.Where(p => p.Department == Department).Select(p => p.Name) ?? []).Select(Key)];
        return [.. Roles.Where(r => own.Contains(Key(r)))];
    }

    // --- The training view ------------------------------------------------------------------------------------------------

    /// <summary>Training, for the Training page and Claude (<see cref="RosterTrainingOverview"/>).</summary>
    public RosterTrainingOverview Training()
    {
        List<RosterTraineeView> trainees = [.. _training
            .OrderBy(t => _stationOrder.IndexOf(Key(t.Position)) is var i and >= 0 ? i : 99).ThenBy(t => t.PersonName, StringComparer.OrdinalIgnoreCase)
            .Select(TraineeView)];

        // Elvanto's history: people on a trainee seat lately who aren't in training on it here, or trained on it.
        List<RosterTrainingSuggestion> suggestions = [.. Slots.Where(s => s.Date < _today)
            .SelectMany(s => s.Positions.Where(IsTrainee).SelectMany(p => _on.GetValueOrDefault((s.Key, p.Id), []).Select(x => (x.Id, x.Name, Station: Base(p.Name), s.Date))))
            .GroupBy(x => (x.Id, Station: Key(x.Station)))
            .Where(g => TrainingOn(g.Key.Id, g.Key.Station) is null && !Does(g.Key.Id).Contains(g.Key.Station))
            .Select(g => new RosterTrainingSuggestion(g.Key.Id, g.First().Name, Roles.FirstOrDefault(r => Key(r) == g.Key.Station) ?? g.First().Station,
                g.Select(x => x.Date).Distinct().Count(), g.Max(x => x.Date)))
            .OrderByDescending(x => x.Last)];

        // A station's teams with no trainee seat: a trainee can't be put on their services.
        Dictionary<string, IReadOnlyList<string>> noSeat = [];
        foreach (string role in Roles)
        {
            string station = Key(role);
            List<string> teams = [.. Slots.GroupBy(s => s.Team).Where(g => g.All(s => Seats(s, station).Seat is null)).Select(g => g.Key).Order()];
            if (teams.Count > 0) noSeat[role] = teams;
        }

        return new RosterTrainingOverview(trainees, suggestions, Roles,
            [.. _team.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => new RosterPersonRef(p.Id, p.Name))], noSeat);
    }

    RosterTraineeView TraineeView(RosterTraining t)
    {
        string station = Key(t.Position);
        DateOnly started = Day(t.StartedAt), since = Day(t.StageAt);
        List<RosterTrainingTurn> turns = [];
        foreach (Slot s in Slots.OrderBy(s => s.Start))
        {
            var (seat, main) = Seats(s, station);
            bool onSeat = seat is not null && _on.GetValueOrDefault((s.Key, seat.Id), []).Any(x => x.Id == t.PersonId);
            bool solo = !onSeat && main is not null && s.Date >= started && _on.GetValueOrDefault((s.Key, main.Id), []).Any(x => x.Id == t.PersonId);
            if (!onSeat && !solo) continue;
            DeskPosition pos = onSeat ? seat! : main!;
            bool inElvanto = s.Service?.People.Any(a => a.PositionId == pos.Id && a.PersonId == t.PersonId) == true;
            string? mentor = onSeat ? Mentor(s, main, t.PersonId)?.Name : null;
            if (solo)
                mentor = s.Positions.Where(p => Key(p.Name) == "director")
                    .SelectMany(p => _on.GetValueOrDefault((s.Key, p.Id), [])).Select(x => x.Name).FirstOrDefault() is { } d ? $"{d} directing" : null;
            turns.Add(new RosterTrainingTurn(s.Date, s.Name, pos.Name, mentor, solo, !inElvanto, s.Date >= _today));
        }

        List<RosterCheckIn> mine = [.. _checkIns.Where(c => c.PersonId == t.PersonId && Key(c.Position) == station).OrderByDescending(c => c.Date).ThenByDescending(c => c.At)];
        List<string> flags = [];
        DateOnly? lastTurn = turns.Where(x => !x.Upcoming).Select(x => (DateOnly?)x.Date).Max();
        bool coming = turns.Any(x => x.Upcoming);
        if (lastTurn is { } lt && !coming && _today.DayNumber - lt.DayNumber >= 42)
            flags.Add($"No turn in {(_today.DayNumber - lt.DayNumber) / 7} weeks");
        else if (lastTurn is null && !coming)
            flags.Add("No turns yet: Fill gives them some");
        if (t.Stage is RosterStages.Watching or RosterStages.Running && Slots.All(s => Seats(s, station).Seat is null))
            flags.Add($"Elvanto has no \"{t.Position} - Trainee\" position: add it there, so they can be put on");
        // Ready to move on: two "ready" since this stage, or the director's, with nothing against since.
        List<RosterCheckIn> thisStage = [.. mine.Where(c => c.At >= t.StageAt)];
        bool directorReady = thisStage.FirstOrDefault(c => c.Role == RosterCheckInRoles.Director) is { Verdict: RosterVerdicts.Ready };
        int ready = thisStage.Count(c => c.Verdict == RosterVerdicts.Ready);
        bool against = thisStage.FirstOrDefault() is { Verdict: RosterVerdicts.MoreTime };
        bool readyToMove = !against && (ready >= 2 || directorReady);
        if (readyToMove)
            flags.Add(t.Stage == RosterStages.Solo ? "Ready to be marked trained?" : $"Ready for the next step? {ready} \"ready\" since {since:d MMM}");

        return new RosterTraineeView(t.Id, t.PersonId, t.PersonName, t.Position, t.Stage, t.PerMonth ?? DefaultPace, started, since, t.Note,
            turns, [.. mine.Select(c => new RosterCheckInView(c.Id, c.Date, c.Verdict, c.Note, c.By, c.Role, c.Source, c.At))], flags, readyToMove);
    }

    /// <summary>
    /// The trainees on an Elvanto service, for the screens' check-ins: on a station's trainee seat, or (training, on
    /// their own) on the position itself. From Elvanto's roster: by the service, it has them. Station: the position's name.
    /// </summary>
    public static List<TraineeOn> TraineesOn(ElvantoService service, IEnumerable<RosterTraining> training)
    {
        List<RosterTraining> all = [.. training];
        List<TraineeOn> found = [];
        foreach (DeskAssignment a in service.People)
        {
            if (service.Positions.FirstOrDefault(p => p.Id == a.PositionId) is not { } pos) continue;
            string station = Base(pos.Name);
            RosterTraining? t = all.FirstOrDefault(x => x.PersonId == a.PersonId && Key(x.Position) == Key(station));
            if (IsTrainee(pos))
                found.Add(new(a.PersonId, a.Name, t?.Position ?? station, t?.Stage ?? RosterStages.Watching));
            else if (t is { Stage: RosterStages.Solo })
                found.Add(new(a.PersonId, a.Name, t.Position, t.Stage));
        }
        return [.. found.DistinctBy(x => (x.PersonId, Key(x.Station)))];
    }
}

/// <summary>A trainee on a service: on a station's trainee seat, or on their own on it.</summary>
public sealed record TraineeOn(string PersonId, string Name, string Station, string Stage);
