using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Rosters;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>The roster planner: the plan itself (no database), and its API over a fake Elvanto.</summary>
public sealed class RosterTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    static readonly TimeSpan Local = ElvantoClient.Local;
    static readonly (string, string)[] Stations = [("Presenter PC", "#2f5fd0"), ("Mixer", "#1f9e6e"), ("Livestream", "#8b5cf6"), ("Director", "#d9d4c7")];
    static readonly ServiceType Morning = new("type-am", "Sunday Morning Service"), Night = new("type-pm", "Sunday Night Service");

    // The desk's department: two teams, the same positions in each. A trainee position filled now and then.
    static DeskPosition P(string team, string name) => new($"{team}/{name}", "Production Ministry", team, name);
    static readonly string[] Core = ["Presenter PC", "Mixer", "Live Stream", "Director"];
    static readonly DeskPosition Song = new("song", "Services", "Stage leadership", "Song Leader");

    static List<DeskPosition> Team(string team) => [.. Core.Select(n => P(team, n)), P(team, "Mixer - Trainee"), P(team, "Ministry Leader")];

    sealed record Who(string Id, string Name, params string[] Positions);

    // Eight people. Ann and Ben do anything; the rest one or two positions. Hal is in another department only.
    static readonly Who[] Everyone =
    [
        new("ann", "Ann Archer", "Presenter PC", "Mixer", "Live Stream", "Director"),
        new("ben", "Ben Brown", "Presenter PC", "Mixer", "Live Stream", "Director"),
        new("cat", "Cat Clark", "Presenter PC"),
        new("dan", "Dan Dodd", "Presenter PC", "Live Stream"),
        new("eve", "Eve Evans", "Mixer"),
        new("fay", "Fay Ford", "Mixer", "Director"),
        new("gus", "Gus Gray", "Live Stream", "Director"),
        new("ivy", "Ivy Irwin", "Mixer - Trainee"),
    ];

    /// <summary>Signed in, sending Origin as a browser does: the server refuses a signed-in POST without it.</summary>
    async Task<HttpClient> SignedInAsync(params string[] permissions)
    {
        HttpClient client = await desk.SignedInAsync(permissions);
        client.DefaultRequestHeaders.Add("Origin", DeskFactory.PublicUrl);
        return client;
    }

    static DateOnly Today => RosterPlan.Day(DateTimeOffset.UtcNow);

    static DateTimeOffset At(DateOnly d, int hour) => new(d.ToDateTime(new TimeOnly(hour, 30)), Local);

    /// <summary>
    /// Sundays from 26 weeks ago to <paramref name="weeksAhead"/> on, morning and night. Past ones fully rostered by
    /// rotating everyone; with <paramref name="crews"/>, the night has the morning's people. Future ones in Elvanto, empty.
    /// </summary>
    static RosterData Data(bool crews, int weeksAhead = 2)
    {
        DateOnly sunday = Today.AddDays(-(int)Today.DayOfWeek);   // this week's Sunday (today, if it is one)
        List<ElvantoService> services = [];
        for (int w = -26; w <= weeksAhead; w++)
        {
            DateOnly d = sunday.AddDays(7 * w);
            bool past = d < Today;
            foreach ((ServiceType type, string team, int hour) in new[] { (Morning, "Sunday AM", 10), (Night, "Sunday PM", 18) })
            {
                List<DeskPosition> positions = [.. Team(team), Song];
                List<DeskAssignment> people = [];
                if (past)
                {
                    // The morning's people, by position, for a crew; else people who weren't on it, where they can be.
                    HashSet<string> morning = [.. services.LastOrDefault(s => s.Type == Morning && RosterPlan.Day(s.Start) == d)?.People.Select(a => a.PersonId) ?? []];
                    foreach ((string pos, int k) in Core.Select((p, i) => (p, i)))
                    {
                        Who[] can = [.. Everyone.Where(e => e.Positions.Contains(pos))];
                        Who who = can[(((w + k) % can.Length) + can.Length) % can.Length];
                        if (team == "Sunday PM" && !crews)
                            who = can.Where(c => !morning.Contains(c.Id) && people.All(a => a.PersonId != c.Id)).Append(who).First();
                        if (people.Any(a => a.PersonId == who.Id)) who = can.First(c => people.All(a => a.PersonId != c.Id));
                        people.Add(new DeskAssignment($"{team}/{pos}", who.Id, who.Name));
                    }
                    if (w % 5 == 0) people.Add(new DeskAssignment($"{team}/Mixer - Trainee", "ivy", "Ivy Irwin"));
                }
                services.Add(new ElvantoService($"{team}-{d:yyyyMMdd}", type.Name, At(d, hour).ToUniversalTime(), type, positions, people));
            }
        }
        List<ElvantoPerson> members = [.. Everyone.Select(e => new ElvantoPerson(e.Id, e.Name,
            [.. new[] { "Sunday AM", "Sunday PM" }.SelectMany(t => e.Positions.Select(n => P(t, n)))]))];
        members.Add(new ElvantoPerson("hal", "Hal Hill", [Song]));
        members.Add(new ElvantoPerson("nia", "Nia New", [P("Sunday AM", "Director")]));   // new to the team: never rostered
        return new RosterData(services, members, At(sunday.AddDays(-7 * 26), 0), DateTimeOffset.UtcNow);
    }

    static RosterPlan Plan(RosterData data, IEnumerable<RosterPick>? picks = null, IEnumerable<RosterAway>? away = null, IEnumerable<RosterPerson>? rules = null,
        IEnumerable<RosterSkip>? skips = null, IEnumerable<RosterRule>? personRules = null, IEnumerable<RosterLesson>? lessons = null,
        IEnumerable<RosterTraining>? training = null, IEnumerable<RosterCheckIn>? checkIns = null, IEnumerable<RosterAdvanced>? advanced = null,
        IEnumerable<RosterAdded>? added = null) =>
        new(data, Stations, picks ?? [], skips ?? [], away ?? [], rules ?? [], DateTimeOffset.UtcNow, personRules, lessons, training, checkIns, advanced, added);

    static RosterRule R(string person, string kind, string arg, bool hard = false, string? argName = null) => new()
    {
        Id = Guid.NewGuid(), PersonId = person, PersonName = Everyone.Single(e => e.Id == person).Name, Kind = kind, Arg = arg,
        ArgName = argName, Hard = hard, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = "t",
    };

    static (int Year, int Month) NextMonth() => (Today.AddMonths(1).Year, Today.AddMonths(1).Month);

    [Fact]
    public void The_desk_department_teams_and_weekly_services_come_from_Elvanto()
    {
        RosterPlan plan = Plan(Data(crews: false));
        Assert.Equal("Production Ministry", plan.Department);
        DateOnly until = plan.ElvantoUntil!.Value;
        // Past Elvanto's last service, both weekly types are expected each Sunday, at their usual time.
        List<RosterPlan.Slot> expected = [.. plan.Slots.Where(s => s.Service is null)];
        Assert.NotEmpty(expected);
        Assert.All(expected, s => Assert.True(s.Date > until && s.Date.DayOfWeek == DayOfWeek.Sunday));
        Assert.All(expected.Where(s => s.Team == "Sunday PM"), s => Assert.True(s.Start.ToOffset(Local).Hour == 18));
        // Core: the four positions filled every week; not the trainee (now and then) nor Ministry Leader (never: not shown).
        RosterPlan.Slot next = expected.First(s => s.Team == "Sunday AM");
        Assert.Equal(4, next.Core.Count);
        Assert.Equal<string>([.. Core, "Mixer - Trainee"], next.Positions.Select(p => p.Name));
    }

    [Fact]
    public void Auto_fill_fills_the_core_positions_fairly_and_keeps_to_away_dates_and_limits()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        DateOnly first = new(year, month, 1);
        RosterAway away = new() { Id = Guid.NewGuid(), PersonId = "ann", PersonName = "Ann Archer", From = first, To = first.AddDays(13) };
        RosterPerson fay = new() { PersonId = "fay", PersonName = "Fay Ford", MaxPerMonth = 1 };
        RosterPlan plan = Plan(data, away: [away], rules: [fay]);

        (List<RosterPick> save, _, int left) = plan.Fill(year, month, redo: false, "Tester");
        Assert.Equal(0, left);
        List<RosterPlan.Slot> slots = [.. plan.Slots.Where(s => s.Date.Year == year && s.Date.Month == month)];
        Assert.Equal(slots.Count * 4, save.Count);
        Assert.All(save, p => Assert.True(p.Auto && !p.PositionId.EndsWith("Trainee")));
        // Everyone on a position they're in Elvanto's team for, once per service, never while away, Fay once at most.
        foreach (RosterPick p in save)
            // A position they do, in either team: who does what goes by name (until a planner sets it, Elvanto's names).
            Assert.Contains(p.PositionId.Split('/')[1], data.People.Single(e => e.Id == p.PersonId).Positions.Select(x => x.Name));
        Assert.All(save.GroupBy(p => p.Slot), g => Assert.True(g.Select(p => p.PersonId).Distinct().Count() == 4));
        Assert.All(save.Where(p => p.PersonId == "ann"), p => Assert.True(p.Date > away.To));
        Assert.True(save.Where(p => p.PersonId == "fay").Select(p => p.Date).Distinct().Count() <= 1);
        // Fair: of those who could do the same positions, no one gets far more than another.
        int Count(string id) => save.Count(p => p.PersonId == id);
        Assert.True(Math.Abs(Count("eve") - Count("ben")) <= slots.Count);
        Assert.True(save.Select(p => p.PersonId).Distinct().Count() >= 6);
    }

    [Fact]
    public void A_team_that_does_both_services_of_a_day_is_rostered_as_a_crew()
    {
        RosterPlan crews = Plan(Data(crews: true)), apart = Plan(Data(crews: false));
        Assert.True(crews.SameDayCrews);
        Assert.False(apart.SameDayCrews);

        (int year, int month) = NextMonth();
        (List<RosterPick> save, _, _) = crews.Fill(year, month, false, "Tester");
        // Night and morning of the same Sunday: mostly the same people, on the same positions.
        int same = 0, total = 0;
        foreach (var day in save.GroupBy(p => p.Date))
        {
            var am = day.Where(p => p.PositionId.StartsWith("Sunday AM")).ToDictionary(p => p.PositionId.Split('/')[1], p => p.PersonId);
            foreach (RosterPick p in day.Where(p => p.PositionId.StartsWith("Sunday PM")))
            {
                total++;
                if (am.GetValueOrDefault(p.PositionId.Split('/')[1]) == p.PersonId) same++;
            }
        }
        Assert.True(total > 0);
        Assert.True((same * 2) >= total);

        (List<RosterPick> spread, _, _) = apart.Fill(year, month, false, "Tester");
        Assert.True(spread.GroupBy(p => (p.Date, p.PersonId)).Count(g => g.Count() > 1) < spread.Count / 4);
    }

    [Fact]
    public void Auto_fill_never_breaks_a_hard_rule_and_leans_to_the_weighed_ones()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        List<RosterRule> rules =
        [
            R("ben", RosterRuleKinds.AvoidPosition, "Mixer", hard: true),
            R("gus", RosterRuleKinds.AvoidTeam, "Sunday PM", hard: true),
            R("ann", RosterRuleKinds.NotWith, "ben", hard: true, argName: "Ben Brown"),
            R("dan", RosterRuleKinds.AvoidWeek, "1", hard: true),
            R("fay", RosterRuleKinds.PreferPosition, "Director"),
            R("ann", RosterRuleKinds.Gap, "2", hard: true),
        ];
        RosterPlan plan = Plan(data, personRules: rules);
        (List<RosterPick> save, _, int left) = plan.Fill(year, month, redo: false, "Tester", months: 2);
        Assert.True(save.Count > 0);
        Assert.DoesNotContain(save, p => p.PersonId == "ben" && p.PositionId.EndsWith("/Mixer"));
        Assert.DoesNotContain(save, p => p.PersonId == "gus" && p.PositionId.StartsWith("Sunday PM"));
        Assert.DoesNotContain(save, p => p.PersonId == "dan" && RosterPlan.WeekOfMonth(p.Date) == 1);
        HashSet<DateOnly> annDays = [.. save.Where(p => p.PersonId == "ann").Select(p => p.Date)];
        Assert.DoesNotContain(save, p => p.PersonId == "ben" && annDays.Contains(p.Date));
        List<DateOnly> annOrdered = [.. annDays.Order()];
        Assert.All(annOrdered.Zip(annOrdered.Skip(1)), d => Assert.True(d.Second.DayNumber - d.First.DayNumber >= 14));
        // Two months: both filled.
        Assert.Equal(2, save.Select(p => (p.Date.Year, p.Date.Month)).Distinct().Count());
        // A preference moves someone: Fay, a Mixer and a Director (left alone, nearly always Director here), preferring
        // Mixer, has more of her turns there. Weighed on its own: the four hard rules above leave this team of eight
        // about one way to fill each month, so a soft rule has nothing to choose between (19 Dec 2026: no change either way).
        save = Plan(data, personRules: [R("fay", RosterRuleKinds.PreferPosition, "Mixer")]).Fill(year, month, redo: false, "Tester", months: 2).Save;
        List<RosterPick> unweighed = Plan(data).Fill(year, month, redo: false, "Tester", months: 2).Save;
        double Share(List<RosterPick> picks) => picks.Count(p => p.PersonId == "fay" && p.PositionId.EndsWith("/Mixer"))
            / (double)Math.Max(1, picks.Count(p => p.PersonId == "fay"));
        Assert.True(Share(save) > Share(unweighed), $"Fay on Mixer: {Share(save):P0} with the preference, {Share(unweighed):P0} without");
    }

    [Fact]
    public void A_regular_is_on_their_position_and_an_every_time_person_on_every_service_they_are_free_for()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        DateOnly away = RosterPlan.Day(data.Services.First().Start).AddDays(7 * 30);   // a Sunday a month or so out
        RosterPlan plan = Plan(data,
            away: [new RosterAway { Id = Guid.NewGuid(), PersonId = "gus", PersonName = "Gus Gray", From = away, To = away }],
            personRules: [R("gus", RosterRuleKinds.RegularPosition, "Director", hard: true), R("ann", RosterRuleKinds.EveryTime, "", hard: true)]);
        (List<RosterPick> save, _, int left) = plan.Fill(year, month, redo: false, "Tester");
        Assert.Equal(0, left);
        foreach (var service in save.GroupBy(p => p.Slot))
        {
            string director = service.Single(p => p.PositionId.EndsWith("/Director")).PersonId;
            if (service.First().Date == away) Assert.NotEqual("gus", director);
            else Assert.Equal("gus", director);
            Assert.Contains(service, p => p.PersonId == "ann");
        }
        RosterPlan.Slot slot = plan.Find(save.First(p => p.Date != away).Slot)!;
        Assert.Contains("Director every time they're free",
            plan.Candidates(slot, slot.Positions.First(p => p.Name == "Director")).First(c => c.PersonId == "gus").Notes);
    }

    [Fact]
    public void Who_does_what_is_the_planners_list_whatever_the_team_and_starts_as_Elvantos()
    {
        RosterData elvanto = Data(crews: false);
        // Zed is in the department in Elvanto with no position at all.
        RosterData data = elvanto with { People = [.. elvanto.People, new ElvantoPerson("zed", "Zed Zane", [], ["Production Ministry"])] };
        (int year, int month) = NextMonth();
        RosterPlan plan = Plan(data, rules:
        [
            new RosterPerson { PersonId = "cat", PersonName = "Cat Clark", Positions = ["Director"] },   // was Presenter PC
            new RosterPerson { PersonId = "zed", PersonName = "Zed Zane", Positions = ["Live Stream"] },
        ]);
        Assert.Equal(["director"], plan.Does("cat"));
        Assert.Contains("nia", plan.Candidates(plan.Slots.First(s => s.Team == "Sunday PM" && s.Date.Month == month),
            plan.Slots.First(s => s.Team == "Sunday PM").Positions.First(p => p.Name == "Director")).Where(c => c.InTeam).Select(c => c.PersonId));
        Assert.DoesNotContain("Mixer - Trainee", plan.Roles);   // training is to come
        Assert.Equal(["Presenter PC", "Mixer", "Live Stream", "Director"], plan.Roles);
        RosterMonthView view = plan.Month(year, month, DateTimeOffset.UtcNow);
        RosterPersonView catView = view.People.Single(p => p.PersonId == "cat"), eveView = view.People.Single(p => p.PersonId == "eve");
        Assert.Equal(["Director"], catView.Positions);
        Assert.True(catView.PositionsSet);
        Assert.Equal(["Mixer"], eveView.Positions);
        Assert.False(eveView.PositionsSet);

        (List<RosterPick> save, _, _) = plan.Fill(year, month, redo: false, "Tester");
        Assert.DoesNotContain(save, p => p.PersonId == "cat" && !p.PositionId.EndsWith("/Director"));
        Assert.DoesNotContain(save, p => p.PersonId == "zed" && !p.PositionId.EndsWith("/Live Stream"));
        // Nia was only in Elvanto's Sunday AM Director team: now Director in any team.
        Assert.DoesNotContain(save, p => p.PersonId == "nia" && !p.PositionId.EndsWith("/Director"));

        // In the hand-off, a name Elvanto lacks in that position says so.
        RosterPlan.Slot slot = plan.Slots.First(s => s.Service is not null && s.Date >= Today && s.Start > DateTimeOffset.UtcNow);
        DeskPosition pos = slot.Positions.First(p => p.Name == "Director");
        RosterPick cat = new() { Slot = slot.Key, PositionId = pos.Id, Date = slot.Date, PersonId = "cat", PersonName = "Cat Clark", UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "t" };
        RosterPlan handed = Plan(data, picks: [cat], rules: [new RosterPerson { PersonId = "cat", PersonName = "Cat Clark", Positions = ["Director"] }]);
        Assert.Contains(handed.ToEnter().SelectMany(g => g.Lines), l => l.PersonId == "cat" && l.NotInElvanto);
        Assert.Contains("Elvanto doesn't have them in", handed.Handoff(DateTimeOffset.UtcNow).Text);
    }

    static RosterTraining Training(string person, string position, string stage, int? perMonth = null) => new()
    {
        Id = Guid.NewGuid(), PersonId = person, PersonName = Everyone.Single(e => e.Id == person).Name, Position = position, Stage = stage, PerMonth = perMonth,
        StartedAt = DateTimeOffset.UtcNow.AddMonths(-1), StageAt = DateTimeOffset.UtcNow.AddMonths(-1), UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "t",
    };

    [Fact]
    public void A_trainee_watching_gets_their_turns_on_the_trainee_seat_beside_someone_on_the_station()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        RosterPlan plan = Plan(data, training: [Training("cat", "Mixer", RosterStages.Watching, perMonth: 2)]);
        (List<RosterPick> save, _, _) = plan.Fill(year, month, redo: false, "Tester");
        List<RosterPick> seats = [.. save.Where(p => p.PersonId == "cat" && p.PositionId.EndsWith("/Mixer - Trainee"))];
        Assert.Equal(2, seats.Count);
        foreach (RosterPick seat in seats)
        {
            RosterPick mentor = save.Single(p => p.Slot == seat.Slot && p.PositionId == seat.PositionId.Replace(" - Trainee", ""));
            Assert.NotEqual("cat", mentor.PersonId);
            Assert.DoesNotContain(save, p => p.Slot == seat.Slot && p.PersonId == "cat" && p != seat);   // nothing else at that service
        }
        Assert.True(Math.Abs(seats[0].Date.DayNumber - seats[1].Date.DayNumber) >= 7);   // spread out
        // Never on the Mixer itself while watching.
        Assert.DoesNotContain(save, p => p.PersonId == "cat" && p.PositionId.EndsWith("/Mixer"));

        RosterTraineeView view = Plan(data, picks: save, training: [Training("cat", "Mixer", RosterStages.Watching, perMonth: 2)]).Training().Trainees.Single();
        Assert.Equal(2, view.Turns.Count(t => t.Upcoming && t.Planned));
        Assert.All(view.Turns.Where(t => t.Upcoming), t => Assert.NotNull(t.Mentor));
    }

    [Fact]
    public void On_their_own_a_trainee_takes_the_position_only_with_a_director_and_never_at_an_advanced_service()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        RosterPlan.Slot first = Plan(data).Slots.First(s => s.Date.Year == year && s.Date.Month == month);
        RosterAdvanced advanced = new() { Slot = first.Key, Date = first.Date, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "t" };
        List<RosterPerson> people =
        [
            new() { PersonId = "ann", PersonName = "Ann Archer", Advanced = ["Presenter PC", "Mixer", "Live Stream", "Director"] },
            new() { PersonId = "ben", PersonName = "Ben Brown", Advanced = ["Presenter PC", "Mixer", "Live Stream", "Director"] },
        ];
        RosterPlan plan = Plan(data, rules: people, training: [Training("cat", "Mixer", RosterStages.Solo), Training("dan", "Mixer", RosterStages.Watching)],
            advanced: [advanced]);
        Assert.Contains("mixer", plan.Does("cat"));
        (List<RosterPick> save, _, _) = plan.Fill(year, month, redo: false, "Tester");
        RosterPlan after = Plan(data, picks: save, rules: people, training: [Training("cat", "Mixer", RosterStages.Solo)], advanced: [advanced]);
        foreach (RosterPick p in save.Where(p => p.PersonId == "cat" && p.PositionId.EndsWith("/Mixer")))
        {
            RosterPlan.Slot slot = after.Find(p.Slot)!;
            Assert.Contains(save, d => d.Slot == p.Slot && d.PositionId.EndsWith("/Director"));
            Assert.NotEqual(first.Key, p.Slot);
        }
        // The advanced service: Ann and Ben on it, no one training, and the two who aren't advanced flagged.
        List<RosterPick> there = [.. save.Where(p => p.Slot == first.Key)];
        Assert.Contains(there, p => p.PersonId == "ann");
        Assert.Contains(there, p => p.PersonId == "ben");
        Assert.DoesNotContain(there, p => p.PositionId.Contains("Trainee") || p.PersonId == "cat");
        RosterRow row = after.Month(year, month, DateTimeOffset.UtcNow).Rows.Single(r => r.Key == first.Key);
        Assert.True(row.Advanced);
        Assert.Equal(2, row.Cells.SelectMany(c => c.People).Count(n => n.Flag is not null));
        Assert.All(row.Cells.SelectMany(c => c.People), n => Assert.Null(n.Warn));   // flagged, not held back
    }

    [Fact]
    public void Training_flags_who_is_ready_and_suggests_who_Elvanto_has_had_training()
    {
        RosterData data = Data(crews: false);
        RosterTraining eve = Training("eve", "Director", RosterStages.Running);
        RosterCheckIn Ready(string role) => new()
        {
            Id = Guid.NewGuid(), PersonId = "eve", PersonName = "Eve Evans", Position = "Director", Date = Today, Stage = RosterStages.Running,
            Verdict = RosterVerdicts.Ready, By = "t", Role = role, Source = "web", At = DateTimeOffset.UtcNow,
        };
        RosterTrainingOverview one = Plan(data, training: [eve], checkIns: [Ready(RosterCheckInRoles.Mentor)]).Training();
        Assert.False(one.Trainees.Single().ReadyToMove);
        RosterTrainingOverview director = Plan(data, training: [eve], checkIns: [Ready(RosterCheckInRoles.Director)]).Training();
        Assert.True(director.Trainees.Single().ReadyToMove);   // a director's word counts on its own
        // Ivy has been on the Mixer's trainee seat in Elvanto: a suggestion.
        RosterTrainingSuggestion ivy = Assert.Single(one.Suggestions, s => s.PersonId == "ivy");
        Assert.Equal("Mixer", ivy.Position);
        Assert.True(ivy.Turns > 0);
    }

    [Fact]
    public void An_added_type_is_rostered_whenever_Elvanto_has_one_and_a_one_off_just_once()
    {
        // Elvanto has Wednesday nights and a working bee, none with the desk's positions: not on the roster.
        RosterData sundays = Data(crews: false, weeksAhead: 6);
        ServiceType wednesday = new("type-wed", "Wednesday Night Service");
        DateOnly sunday = Today.AddDays(-(int)Today.DayOfWeek);
        List<ElvantoService> more = [.. Enumerable.Range(-26, 33).Select(w => sunday.AddDays(7 * w + 3))
            .Select(d => new ElvantoService($"wed-{d:yyyyMMdd}", "Wednesday Night Service", At(d, 19).ToUniversalTime(), wednesday, [], []))];
        DateOnly bee = sunday.AddDays(13);
        more.Add(new ElvantoService("bee", "Working Bee", At(bee, 9).ToUniversalTime(), new ServiceType("type-bee", "Working Bee"), [], []));
        RosterData data = sundays with { Services = [.. sundays.Services, .. more] };

        RosterPlan before = Plan(data);
        Assert.DoesNotContain(before.Slots, s => s.Name is "Wednesday Night Service" or "Working Bee");
        RosterServicesView choices = before.Services();
        Assert.Contains(choices.Types, t => t.TypeId == "type-wed" && t.Usual == "Wednesdays, 7:30 pm" && t.Coming > 0);
        Assert.Contains(choices.Services, s => s.ServiceId == "bee");

        RosterAdded Add(string kind, string id, string name) => new()
            { Id = $"{kind}:{id}", Kind = kind, ElvantoId = id, Name = name, Team = "Sunday PM", AddedAt = DateTimeOffset.UtcNow, AddedBy = "t" };
        RosterPlan after = Plan(data, added: [Add(RosterAddKinds.Type, "type-wed", "Wednesday Night Service"), Add(RosterAddKinds.Service, "bee", "Working Bee")]);
        List<RosterPlan.Slot> weds = [.. after.Slots.Where(s => s.Name == "Wednesday Night Service" && s.Date >= Today)];
        Assert.NotEmpty(weds);
        Assert.All(weds, s => Assert.Equal("Sunday PM", s.Team));
        Assert.Equal(before.Slots.First(s => s.Team == "Sunday PM" && s.Date >= Today).Core, weds[0].Core);   // Sunday nights' core, unchanged
        Assert.Single(after.Slots, s => s.Name == "Working Bee");
        Assert.DoesNotContain(after.Services().Types, t => t.TypeId == "type-wed");

        // Auto-fill fills them, and the hand-off says Elvanto's service needs the positions first.
        (List<RosterPick> save, _, _) = after.Fill(Today.Year, Today.Month, redo: false, "Tester");
        (List<RosterPick> next, _, _) = after.Fill(Today.AddMonths(1).Year, Today.AddMonths(1).Month, redo: false, "Tester");
        List<RosterPick> all = [.. save, .. next];
        Assert.Contains(all, p => weds.Any(w => w.Key == p.Slot));
        RosterHandoff handoff = Plan(data, picks: all, added: [Add(RosterAddKinds.Type, "type-wed", "Wednesday Night Service")]).Handoff(DateTimeOffset.UtcNow);
        Assert.Contains(handoff.ToEnter, g => g.Name == "Wednesday Night Service" && g.NoPositions);
        Assert.Contains("no desk positions yet", handoff.Text);
    }

    [Fact]
    public void A_new_hard_rule_flags_a_planned_name_and_auto_fill_replaces_its_own()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        RosterPlan.Slot slot = Plan(data).Slots.First(s => s.Date.Year == year && s.Date.Month == month && s.Team == "Sunday AM");
        RosterPick auto = new() { Slot = slot.Key, PositionId = "Sunday AM/Mixer", Date = slot.Date, PersonId = "eve", PersonName = "Eve Evans", Auto = true };
        RosterPlan plan = Plan(data, picks: [auto], personRules: [R("eve", RosterRuleKinds.AvoidTeam, "Sunday AM", hard: true)]);
        RosterName name = plan.Month(year, month, DateTimeOffset.UtcNow).Rows.Single(r => r.Key == slot.Key).Cells.Single(c => c.Column == "Mixer").People.Single();
        Assert.Equal("Never Sunday AM", name.Warn);
        (List<RosterPick> save, _, _) = plan.Fill(year, month, redo: false, "Tester");
        RosterPick replaced = save.Single(p => p.Slot == slot.Key && p.PositionId == "Sunday AM/Mixer");
        Assert.NotEqual("eve", replaced.PersonId);
    }

    [Fact]
    public void Lessons_nudge_the_weights_and_the_same_lesson_often_makes_the_planners_choice_win()
    {
        // Auto-fill chose someone with a turn a week before; the planner chose someone with nothing near, "spread it out".
        Dictionary<string, double> suggested = new() { ["close"] = 0.0, ["load"] = 3, ["month"] = 1, ["unusual"] = 0 };
        Dictionary<string, double> chosen = new() { ["close"] = 0.0, ["load"] = 2, ["month"] = 2, ["unusual"] = 0.5 };
        RosterWeights none = RosterWeights.Learn(false, []);
        Assert.Equal(none.Defaults["month"], none["month"]);
        // Chosen costs more at first: 2*6+2*8+0.5*10 = 33 against 3*6+1*8 = 26.
        Assert.True(none.Score(chosen) > none.Score(suggested));
        // One lesson nudges: the gap narrows, but one answer doesn't overturn the defaults.
        RosterWeights once = RosterWeights.Learn(false, [(RosterWhy.Spread, suggested, chosen)]);
        Assert.True(once.Score(chosen) - once.Score(suggested) < none.Score(chosen) - none.Score(suggested));
        Assert.All(RosterWeights.Features, f => Assert.True(Math.Abs(once[f.Name] - once.Defaults[f.Name]) <= 0.15 * Math.Max(Math.Abs(f.Apart), 5) + 1e-9));
        Assert.Equal(none["unusual"], once["unusual"]);   // Spread teaches the spreading features only
        Assert.Equal(1, once.Lessons);
        // Said again and again, it learns: the planner's choice would win.
        RosterWeights spread = RosterWeights.Learn(false, Enumerable.Repeat((RosterWhy.Spread, (IReadOnlyDictionary<string, double>)suggested, (IReadOnlyDictionary<string, double>)chosen), 6));
        Assert.True(spread.Score(chosen) < spread.Score(suggested));
        RosterWeights fit = RosterWeights.Learn(false, [(RosterWhy.Fit, suggested, chosen)]);
        Assert.True(fit["unusual"] < none["unusual"]);
        // Once and the reasons that became rules teach nothing.
        Assert.Equal(0, RosterWeights.Learn(false, [(RosterWhy.Once, suggested, chosen), (RosterWhy.NotTeam, suggested, chosen)]).Lessons);
        // A weight never changes sign nor goes past three times its default.
        RosterWeights many = RosterWeights.Learn(false, Enumerable.Repeat((RosterWhy.Fit, (IReadOnlyDictionary<string, double>)suggested, (IReadOnlyDictionary<string, double>)chosen), 200));
        Assert.All(RosterWeights.Features, f => Assert.InRange(many[f.Name], Math.Min(0, 3 * f.Apart), Math.Max(0, 3 * f.Apart)));
    }

    [Fact]
    public void Redoing_auto_fill_keeps_choices_made_by_a_person()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        RosterPlan.Slot slot = Plan(data).Slots.First(s => s.Date.Year == year && s.Date.Month == month && s.Team == "Sunday AM");
        RosterPick mine = new() { Slot = slot.Key, PositionId = "Sunday AM/Mixer", Date = slot.Date, PersonId = "eve", PersonName = "Eve Evans" };
        RosterPick nobody = new() { Slot = slot.Key, PositionId = "Sunday AM/Director", Date = slot.Date, PersonId = "", PersonName = "" };
        RosterPlan plan = Plan(data, picks: [mine, nobody]);
        (List<RosterPick> save, _, _) = plan.Fill(year, month, redo: true, "Tester");
        Assert.DoesNotContain(save, p => p.Slot == slot.Key && (p.PositionId == mine.PositionId || p.PositionId == nobody.PositionId));
        // Eve, on the Mixer, isn't put on another position of that service.
        Assert.All(save.Where(p => p.Slot == slot.Key), p => Assert.True(p.PersonId != "eve"));
    }

    [Fact]
    public void Candidates_say_why_someone_cannot_or_should_not()
    {
        RosterData data = Data(crews: false);
        (int year, int month) = NextMonth();
        string key = Plan(data).Slots.First(s => s.Date.Year == year && s.Date.Month == month && s.Team == "Sunday AM").Key;
        RosterPlan.Slot slot = Plan(data).Find(key)!;
        RosterAway away = new() { Id = Guid.NewGuid(), PersonId = "ben", PersonName = "Ben Brown", From = slot.Date, To = slot.Date, Note = "Camping" };
        RosterPerson hold = new() { PersonId = "fay", PersonName = "Fay Ford", OnHold = true };
        RosterPick mixer = new() { Slot = slot.Key, PositionId = "Sunday AM/Mixer", Date = slot.Date, PersonId = "ann", PersonName = "Ann Archer" };
        RosterPlan plan = Plan(data, picks: [mixer], away: [away], rules: [hold]);
        slot = plan.Find(key)!;

        List<RosterCandidate> list = plan.Candidates(slot, slot.Positions.Single(p => p.Name == "Director"));
        Assert.Equal("Away: Camping", list.Single(c => c.PersonId == "ben").Blocked);
        Assert.Equal("On hold", list.Single(c => c.PersonId == "fay").Blocked);
        Assert.Equal("On Mixer at this service", list.Single(c => c.PersonId == "ann").Blocked);
        Assert.False(list.Single(c => c.PersonId == "cat").InTeam);
        Assert.DoesNotContain(list, c => c.PersonId == "hal");   // not in the department
        Assert.Contains("Nothing else near", list.Single(c => c.PersonId == "nia").Notes);
        Assert.Contains(list.First().PersonId, new[] { "gus", "nia" });   // the only ones in the team and free
    }

    [Fact]
    public void The_handoff_says_what_to_enter_in_Elvanto_and_what_not_to()
    {
        RosterData data = Data(crews: false);
        RosterPlan first = Plan(data);
        RosterPlan.Slot am = first.Slots.First(s => s.Service is not null && s.Date >= Today && s.Team == "Sunday AM");
        RosterPlan.Slot pm = first.Slots.First(s => s.Service is not null && s.Date == am.Date && s.Team == "Sunday PM");
        RosterPlan.Slot later = first.Slots.First(s => s.Service is null && s.Team == "Sunday AM");
        // Elvanto already has Gus on the night's Director.
        data = data with { Services = [.. data.Services.Select(x => x.Id == pm.Service!.Id ? x with { People = [new DeskAssignment("Sunday PM/Director", "gus", "Gus Gray")] } : x)] };
        RosterPick Pick(RosterPlan.Slot slot, string position, string id, string name) =>
            new() { Slot = slot.Key, PositionId = $"{slot.Team}/{position}", Date = slot.Date, PersonId = id, PersonName = name, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "t" };
        RosterPlan plan = Plan(data,
            [Pick(am, "Mixer", "eve", "Eve Evans"), Pick(am, "Presenter PC", "ben", "Ben Brown"), Pick(pm, "Director", "fay", "Fay Ford"), Pick(later, "Mixer", "eve", "Eve Evans")],
            away: [new RosterAway { Id = Guid.NewGuid(), PersonId = "ben", PersonName = "Ben Brown", From = am.Date, To = am.Date, Note = "Camping", CreatedAt = DateTimeOffset.UtcNow, CreatedBy = "t" }]);

        RosterHandoff h = plan.Handoff(DateTimeOffset.UtcNow);
        RosterEnterGroup group = h.ToEnter.Single();
        Assert.Equal(am.Service!.Id, group.ServiceId);
        Assert.Equal("Away: Camping", group.Lines.Single(l => l.PersonId == "ben").Warn);
        Assert.Equal(new RosterConflict(pm.Service!.Id, pm.Name, pm.Start, "Sunday PM Director", "Gus Gray", "Fay Ford"), h.Conflicts.Single());
        Assert.Equal(later.Key.Split('|')[1], h.Awaiting.First().Date.ToString("yyyy-MM-dd"));

        // The brief: Eve to enter; Ben and Fay not, with why; the later Sunday waiting for Elvanto.
        Assert.Contains("Enter 1 person on 1 service", h.Text);
        Assert.Contains("   - Production Ministry > Sunday AM > Mixer: Eve Evans", h.Text);
        Assert.DoesNotContain("> Presenter PC: Ben Brown", h.Text);
        Assert.Contains("Ben Brown on Sunday AM Presenter PC. Away: Camping.", h.Text);
        Assert.Contains("Elvanto has Gus Gray on Sunday PM Director, where Fay Ford was planned", h.Text);
        Assert.Contains("Elvanto doesn't have these planned services yet", h.Text);
    }

    // --- The API ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Anyone_signed_in_reads_the_month_and_only_planners_change_it()
    {
        desk.Roster.Data = Data(crews: false);
        HttpClient reader = await SignedInAsync();
        HttpClient planner = await SignedInAsync(Permissions.Roster);
        // The month of the next Sunday: Elvanto has it, and the one after.
        string month = $"{Today.AddDays((7 - (int)Today.DayOfWeek) % 7):yyyy-MM}";

        RosterMonthView view = await (await reader.GetAsync($"/api/roster/month?m={month}", TestContext.Current.CancellationToken)).JsonAsync<RosterMonthView>();
        Assert.Null(view.Problem);
        Assert.Equal("Production Ministry", view.Department);
        Assert.Equal<string>(["Presenter PC", "Mixer", "Mixer - Trainee", "Live Stream", "Director"], view.Columns.Select(c => c.Name));
        Assert.Equal("#1f9e6e", view.Columns.Single(c => c.Name == "Mixer").Colour);
        Assert.Equal("#1f9e6e", view.Columns.Single(c => c.Name == "Mixer - Trainee").Colour);
        Assert.Equal("#8b5cf6", view.Columns.Single(c => c.Name == "Live Stream").Colour);
        Assert.DoesNotContain("hal", view.People.Select(p => p.PersonId));

        // The next Sunday in Elvanto, empty: plan its mixer. Elvanto has the service, so it's to be entered there.
        RosterRow row = view.Rows.First(r => !r.Past && r.ServiceId is not null && r.Team == "Sunday AM");
        RosterPickRequest pick = new(row.Key, "Sunday AM/Mixer", "eve");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/api/roster/pick", pick, TestContext.Current.CancellationToken)).StatusCode);
        (await planner.PostAsJsonAsync("/api/roster/pick", pick, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await planner.PostAsJsonAsync("/api/roster/pick", pick with { PersonId = "hal" }, TestContext.Current.CancellationToken)).StatusCode);

        view = await (await reader.GetAsync($"/api/roster/month?m={row.Date:yyyy-MM}", TestContext.Current.CancellationToken)).JsonAsync<RosterMonthView>();
        RosterCell cell = view.Rows.Single(r => r.Key == row.Key).Cells.Single(c => c.Column == "Mixer");
        Assert.Equal(new RosterName("eve", "Eve Evans", RosterStates.ToEnter, false), cell.People.Single());
        Assert.Equal<RosterEntryLine>([new RosterEntryLine("Sunday AM Mixer", "Eve Evans", "Production Ministry", "Sunday AM", "Mixer", "eve")],
            view.ToEnter.Single(g => g.ServiceId == row.ServiceId).Lines);

        // The hand-off: the line by Elvanto's own names, in a brief for whoever enters it.
        RosterHandoff handoff = await (await reader.GetAsync("/api/roster/handoff", TestContext.Current.CancellationToken)).JsonAsync<RosterHandoff>();
        Assert.Contains($"(Elvanto service id {row.ServiceId})", handoff.Text);
        Assert.Contains("   - Production Ministry > Sunday AM > Mixer: Eve Evans", handoff.Text);

        // Once it is entered in Elvanto, it's Elvanto's, and nothing is left to enter.
        RosterData data = desk.Roster.Data;
        desk.Roster.Data = data with
        {
            Services = [.. data.Services.Select(s => s.Id == row.ServiceId ? s with { People = [new DeskAssignment("Sunday AM/Mixer", "eve", "Eve Evans")] } : s)],
        };
        view = await (await reader.GetAsync($"/api/roster/month?m={row.Date:yyyy-MM}", TestContext.Current.CancellationToken)).JsonAsync<RosterMonthView>();
        Assert.Equal(RosterStates.Elvanto, view.Rows.Single(r => r.Key == row.Key).Cells.Single(c => c.Column == "Mixer").People.Single().State);
        Assert.DoesNotContain(view.ToEnter, g => g.ServiceId == row.ServiceId);
        // And Elvanto's own can't be changed here.
        Assert.Equal(HttpStatusCode.Conflict, (await planner.PostAsJsonAsync("/api/roster/pick", pick with { PersonId = "fay" }, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task A_planner_fills_a_month_skips_a_week_and_records_who_is_away()
    {
        desk.Roster.Data = Data(crews: false, weeksAhead: 0);
        HttpClient planner = await SignedInAsync(Permissions.Roster);
        (int year, int month) = NextMonth();
        string m = $"{year:0000}-{month:00}";
        CancellationToken ct = TestContext.Current.CancellationToken;

        RosterMonthView view = await (await planner.GetAsync($"/api/roster/month?m={m}", ct)).JsonAsync<RosterMonthView>();
        RosterRow first = view.Rows.First(r => r.Expected);
        // A week with no service: not filled, and not a gap.
        (await planner.PostAsJsonAsync("/api/roster/skip", new RosterSkipRequest(first.Key, true), ct)).EnsureSuccessStatusCode();
        // Gus is away all month.
        RosterAwayView away = await (await planner.PostAsJsonAsync("/api/roster/away",
            new RosterAwayRequest("gus", new DateOnly(year, month, 1), new DateOnly(year, month, 1).AddMonths(1).AddDays(-1), "Overseas"), ct)).JsonAsync<RosterAwayView>();

        RosterFillResult filled = await (await planner.PostAsJsonAsync("/api/roster/fill", new RosterFillRequest(m, false), ct)).JsonAsync<RosterFillResult>();
        Assert.Equal(0, filled.Left);
        Assert.Equal((view.Rows.Count - 1) * 4, filled.Filled);

        view = await (await planner.GetAsync($"/api/roster/month?m={m}", ct)).JsonAsync<RosterMonthView>();
        Assert.Equal(0, view.Gaps);
        Assert.True(view.Rows.Single(r => r.Key == first.Key).Skipped);
        Assert.All(view.Rows.Single(r => r.Key == first.Key).Cells, c => Assert.True(c.People.Count == 0));
        Assert.All(view.Rows.Where(r => !r.Skipped).SelectMany(r => r.Cells).Where(c => c.Core), c => Assert.True(c.People.Single().State == RosterStates.Planned && c.People.Single().Auto));
        Assert.DoesNotContain(view.Rows.SelectMany(r => r.Cells).SelectMany(c => c.People), p => p.PersonId == "gus");
        Assert.Equal(away, view.People.Single(p => p.PersonId == "gus").Away.Single());

        // Filling again changes nothing; candidates for a cell put the away last.
        Assert.Equal(0, (await (await planner.PostAsJsonAsync("/api/roster/fill", new RosterFillRequest(m, false), ct)).JsonAsync<RosterFillResult>()).Filled);
        RosterRow row = view.Rows.First(r => !r.Skipped);
        List<RosterCandidate> list = await (await planner.GetAsync($"/api/roster/candidates?key={Uri.EscapeDataString(row.Key)}&position={Uri.EscapeDataString(row.Team + "/Director")}", ct))
            .JsonAsync<List<RosterCandidate>>();
        Assert.Equal("gus", list.Last(c => c.InTeam).PersonId);
        Assert.Equal("Away: Overseas", list.Single(c => c.PersonId == "gus").Blocked);

        (await planner.PostAsJsonAsync("/api/roster/away/remove", new RosterAwayIdRequest(away.Id), ct)).EnsureSuccessStatusCode();
        (await planner.PostAsJsonAsync("/api/roster/person", new RosterPersonRequest("gus", 2, false), ct)).EnsureSuccessStatusCode();
        view = await (await planner.GetAsync($"/api/roster/month?m={m}", ct)).JsonAsync<RosterMonthView>();
        RosterPersonView gus = view.People.Single(p => p.PersonId == "gus");
        Assert.Empty(gus.Away);
        Assert.Equal(2, gus.MaxPerMonth);
    }

    [Fact]
    public async Task The_screens_roster_gives_each_position_its_station_glass()
    {
        var cache = desk.Services.GetRequiredService<RunSheetCache>();
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(2);
        cache.Current = new RunSheet("svc-glass", "Morning", start, [], "", "", DateTimeOffset.UtcNow);
        cache.Roster = [new RosterService("svc-glass", "Morning", start,
            [new("Sunday AM", "Live Stream", ["Isaac Stanley"]), new("Sunday AM", "Mixer - Trainee", ["Danny Tran"]), new("Stage leadership", "Song Leader", ["Tim Haycock"])])];
        HttpClient client = await SignedInAsync();
        JsonElement json = await (await client.GetAsync("/roster", TestContext.Current.CancellationToken)).JsonAsync<JsonElement>();
        Assert.Equal<string?>(["#8b5cf6", "#1f9e6e", ""],
            json.GetProperty("services")[0].GetProperty("positions").EnumerateArray().Select(p => p.GetProperty("c").GetString()));
    }

    [Fact]
    public async Task Replacing_an_auto_pick_asks_why_and_the_answer_becomes_a_rule_or_a_lesson()
    {
        desk.Roster.Data = Data(crews: false, weeksAhead: 0);
        HttpClient planner = await SignedInAsync(Permissions.Roster);
        HttpClient reader = await SignedInAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;
        // The month after next: the other API tests plan next month, in the same database.
        string m = $"{Today.AddMonths(2):yyyy-MM}";
        (await planner.PostAsJsonAsync("/api/roster/fill", new RosterFillRequest(m, false), ct)).EnsureSuccessStatusCode();
        RosterMonthView view = await (await reader.GetAsync($"/api/roster/month?m={m}", ct)).JsonAsync<RosterMonthView>();
        RosterRow row = view.Rows.First(r => r.Team == "Sunday AM");
        RosterName mixer = row.Cells.Single(c => c.Column == "Mixer").People.Single();
        Assert.True(mixer.Auto);
        string other = new[] { "ann", "ben", "eve", "fay" }.First(id => id != mixer.PersonId && row.Cells.All(c => c.People.All(p => p.PersonId != id)));

        // "They'd rather not do mornings": a weighed rule for the one auto-fill chose.
        RosterPickResult result = await (await planner.PostAsJsonAsync("/api/roster/pick",
            new RosterPickRequest(row.Key, "Sunday AM/Mixer", other, RosterWhy.NotTeam), ct)).JsonAsync<RosterPickResult>();
        Assert.Equal($"{mixer.Name}: Would rather not do Sunday AM", result.Learned);
        view = await (await reader.GetAsync($"/api/roster/month?m={m}", ct)).JsonAsync<RosterMonthView>();
        RosterRuleView rule = view.People.Single(p => p.PersonId == mixer.PersonId).Rules!.Single();
        Assert.Equal((RosterRuleKinds.AvoidTeam, "Sunday AM", false, "swap"), (rule.Kind, rule.Arg, rule.Hard, rule.Source));

        // "A better fit": a lesson, which the learning view shows.
        RosterRow next = view.Rows.Where(r => r.Team == "Sunday AM").Skip(1).First();
        RosterName director = next.Cells.Single(c => c.Column == "Director").People.Single();
        // Anyone not already on that service (a fixed few ran out when all of them were rostered that week).
        string instead = view.People.Select(p => p.PersonId).First(id => id != director.PersonId && next.Cells.All(c => c.People.All(p => p.PersonId != id)));
        (await planner.PostAsJsonAsync("/api/roster/pick", new RosterPickRequest(next.Key, "Sunday AM/Director", instead, RosterWhy.Fit), ct)).EnsureSuccessStatusCode();
        RosterLearningView learning = await (await reader.GetAsync("/api/roster/learning", ct)).JsonAsync<RosterLearningView>();
        Assert.Equal(2, learning.Lessons.Count);
        Assert.Equal(RosterWhy.Fit, learning.Lessons[0].Why);
        Assert.Equal("Sunday AM Director", learning.Lessons[0].Position);
        Assert.Equal(1, learning.Rules);

        // A rule by hand, checked; and removing it and a lesson.
        Assert.Equal(HttpStatusCode.BadRequest, (await planner.PostAsJsonAsync("/api/roster/rule", new RosterRuleRequest("eve", RosterRuleKinds.AvoidPosition, "Organ", true), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/api/roster/rule", new RosterRuleRequest("eve", RosterRuleKinds.PerMonth, "2", false), ct)).StatusCode);
        RosterRuleView perMonth = await (await planner.PostAsJsonAsync("/api/roster/rule", new RosterRuleRequest("eve", RosterRuleKinds.PerMonth, "2", true), ct)).JsonAsync<RosterRuleView>();
        Assert.Equal(("About 2 a month", false), (perMonth.Text, perMonth.Hard));   // only ever weighed
        RosterRuleView never = await (await planner.PostAsJsonAsync("/api/roster/rule", new RosterRuleRequest("eve", RosterRuleKinds.AvoidPosition, "mixer - trainee", true), ct)).JsonAsync<RosterRuleView>();
        Assert.Equal("Never Mixer", never.Text);
        (await planner.PostAsJsonAsync("/api/roster/rule/remove", new RosterRuleIdRequest(never.Id), ct)).EnsureSuccessStatusCode();
        (await planner.PostAsJsonAsync("/api/roster/lesson/remove", new RosterLessonIdRequest(learning.Lessons[0].Id), ct)).EnsureSuccessStatusCode();
        learning = await (await reader.GetAsync("/api/roster/learning", ct)).JsonAsync<RosterLearningView>();
        Assert.Single(learning.Lessons);
        Assert.Equal(2, learning.Rules);
    }

    [Fact]
    public async Task A_planner_sets_who_does_what_and_can_go_back_to_Elvantos()
    {
        desk.Roster.Data = Data(crews: false, weeksAhead: 0);
        HttpClient planner = await SignedInAsync(Permissions.Roster);
        HttpClient reader = await SignedInAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;
        RosterPersonView gus = await (await planner.PostAsJsonAsync("/api/roster/person/positions",
            new RosterPositionsRequest("gus", ["director", "Mixer"]), ct)).JsonAsync<RosterPersonView>();
        Assert.Equal(["Mixer", "Director"], gus.Positions);
        Assert.True(gus.PositionsSet);
        Assert.Equal(HttpStatusCode.BadRequest, (await planner.PostAsJsonAsync("/api/roster/person/positions", new RosterPositionsRequest("gus", ["Organ"]), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await planner.PostAsJsonAsync("/api/roster/person/positions", new RosterPositionsRequest("gus", ["Mixer - Trainee"]), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await planner.PostAsJsonAsync("/api/roster/person/positions", new RosterPositionsRequest("hal", ["Mixer"]), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/api/roster/person/positions", new RosterPositionsRequest("gus", null), ct)).StatusCode);
        gus = await (await planner.PostAsJsonAsync("/api/roster/person/positions", new RosterPositionsRequest("gus", null), ct)).JsonAsync<RosterPersonView>();
        Assert.Equal(["Live Stream", "Director"], gus.Positions);
        Assert.False(gus.PositionsSet);
    }

    [Fact]
    public async Task Elvanto_failing_is_said_in_words()
    {
        HttpClient reader = await SignedInAsync();
        desk.Roster.Fail = new InvalidOperationException("Elvanto: Invalid API Key.");
        try
        {
            RosterMonthView view = await (await reader.GetAsync("/api/roster/month?m=2026-13", TestContext.Current.CancellationToken)).JsonAsync<RosterMonthView>();
            Assert.Equal($"{Today:yyyy-MM}", view.Month);   // not a month: this one
            Assert.Equal("Couldn't read Elvanto: Elvanto: Invalid API Key.", view.Problem);
            Assert.Empty(view.Rows);
        }
        finally
        {
            desk.Roster.Fail = null;
        }
    }
}
