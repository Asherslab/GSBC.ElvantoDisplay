using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Net.Http.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server;
using GSBC.ElvantoDisplay.Server.Checklists;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Rosters;
using Microsoft.Extensions.DependencyInjection;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>Checklist templates, one service's changes, and ticking and checking, through the web UI's API.</summary>
public sealed class ChecklistTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    static readonly Guid Mixer = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000002");
    // A type of its own per test: the tests share one database.
    readonly ServiceType Sunday = new("type-" + Guid.NewGuid().ToString("N")[..8], "Sunday Mornings");

    /// <summary>Elvanto's view, as a test sets it: the service on show (Sunday) and one next week (also Sunday).</summary>
    async Task<(string Today, string NextWeek)> ServicesAsync()
    {
        string today = "svc-" + Guid.NewGuid().ToString("N")[..8], next = "svc-" + Guid.NewGuid().ToString("N")[..8];
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(3);
        var cache = desk.Services.GetRequiredService<RunSheetCache>();
        cache.Current = new RunSheet(today, "Morning Service", start, [], "", "", DateTimeOffset.UtcNow, Sunday);
        cache.Roster = [new RosterService(today, "Morning Service", start, [new RosterPosition("Sunday AM", "Mixer", ["Asher Parry"])], Sunday),
            new RosterService(next, "Morning Service", start.AddDays(7), [], Sunday)];
        using IServiceScope scope = desk.Services.CreateScope();
        await Checklists.RememberTypesAsync(scope.ServiceProvider.GetRequiredService<DeskDbContext>(), [Sunday], CancellationToken.None);
        return (today, next);
    }

    [Fact]
    public void A_station_is_matched_to_the_roster_position_named_like_it()
    {
        List<RosterPosition> roster =
        [
            new("Sunday AM", "Live Stream", ["Graham Inman", "Simon Grunwald"]),
            new("Sunday AM", "Presenter PC", ["Joshua Holowaty"]),
            new("Orchestra", "Grand Piano", ["Abi Zaarour"]),
        ];
        Assert.Equal("Graham Inman, Simon Grunwald", ScreenChecklists.Who(roster, "Livestream"));
        Assert.Equal("Joshua Holowaty", ScreenChecklists.Who(roster, "presenter pc"));
        Assert.Equal("", ScreenChecklists.Who(roster, "Mixer"));
    }

    [Fact]
    public async Task A_template_task_is_on_every_service_of_its_type_unless_turned_off_and_extras_on_one()
    {
        (string today, string next) = await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks);

        TaskView mics = await (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Mics on ‘charge’", "Check all four.\nSpare batteries in the drawer.", null, -30, false))).JsonAsync<TaskView>();
        Assert.Equal("Mics on 'charge'", mics.Title);
        TaskView carols = await (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, null, next, Mixer, TaskPhases.Before, "Carols: choir mics", null, null, null, false))).JsonAsync<TaskView>();
        Assert.True(carols.Extra);

        ChecklistView todayView = await (await editor.GetAsync($"/api/checklists/services/{today}")).JsonAsync<ChecklistView>();
        TaskView onToday = Assert.Single(todayView.Stations.Single(s => s.StationId == Mixer).Tasks);
        Assert.Equal((mics.Id, "Sunday Mornings"), (onToday.Id, todayView.TypeName));
        Assert.Equal(todayView.Start.AddMinutes(-30), onToday.Due);

        ChecklistView nextView = await (await editor.GetAsync($"/api/checklists/services/{next}")).JsonAsync<ChecklistView>();
        Assert.Equal([mics.Id, carols.Id], nextView.Stations.Single(s => s.StationId == Mixer).Tasks.Select(t => t.Id));

        // Turned off for next week only: still on today, kept (marked skipped) in the services page's view of next week.
        (await Post(editor, "/api/checklists/services/skip", new SkipRequest(next, mics.Id, true))).EnsureSuccessStatusCode();
        nextView = await (await editor.GetAsync($"/api/checklists/services/{next}")).JsonAsync<ChecklistView>();
        Assert.True(nextView.Stations.Single(s => s.StationId == Mixer).Tasks.Single(t => t.Id == mics.Id).Skipped);
        ChecklistView live = await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>();
        Assert.Contains(live.Stations.Single(s => s.StationId == Mixer).Tasks, t => t.Id == mics.Id);

        UpcomingServiceView listed = (await (await editor.GetAsync("/api/checklists/services")).JsonAsync<List<UpcomingServiceView>>()).Single(s => s.Id == next);
        Assert.Equal((1, 1), (listed.Extras, listed.Skipped));

        TemplatesView templates = await (await editor.GetAsync("/api/checklists/templates")).JsonAsync<TemplatesView>();
        Assert.Contains(templates.Types.Single(t => t.Id == Sunday.Id).Tasks, t => t.Id == mics.Id);
        Assert.DoesNotContain(templates.Types.SelectMany(t => t.Tasks), t => t.Id == carols.Id);
    }

    [Theory]
    [InlineData("Café lights", "can't show")]
    [InlineData("A title much too long to fit on one row of the screen", "40 characters")]
    [InlineData("   ", "Give the task a title")]
    public async Task A_title_the_screens_cant_show_is_refused(string title, string problem)
    {
        await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks);
        HttpResponseMessage r = await Post(editor, "/api/checklists/tasks", new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, title, null, null, null, false));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains(problem, (await r.JsonAsync<Problem>()).Message);
    }

    [Fact]
    public async Task A_flagged_task_goes_done_then_checked_or_back_to_the_station()
    {
        (string today, _) = await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks);
        TaskView desk1 = await (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Desk scene loaded", null, null, null, true))).JsonAsync<TaskView>();

        // The station ticks it (as a screen will): done, and waiting for the Director.
        await StationTicksAsync(today, desk1.Id);
        HttpClient director = await desk.SignedInAsync(Permissions.Direct);
        ChecklistView view = await (await director.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>();
        Assert.Equal((TaskStates.Done, "Mixer"), (State(view, desk1.Id).State, State(view, desk1.Id).DoneBy));
        Assert.Contains(view.ToCheck, t => t.Id == desk1.Id);

        // Reopened: open again, saying who sent it back.
        (await Post(director, "/api/checklists/check", new CheckRequest(today, desk1.Id, Reopen: true))).EnsureSuccessStatusCode();
        view = await (await director.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>();
        Assert.Equal((TaskStates.Open, "Tester"), (State(view, desk1.Id).State, State(view, desk1.Id).ReopenedBy));
        Assert.Equal(HttpStatusCode.Conflict, (await Post(director, "/api/checklists/check", new CheckRequest(today, desk1.Id, false))).StatusCode);

        // Done again and checked.
        await StationTicksAsync(today, desk1.Id);
        (await Post(director, "/api/checklists/check", new CheckRequest(today, desk1.Id, Reopen: false))).EnsureSuccessStatusCode();
        view = await (await director.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>();
        Assert.Equal(TaskStates.Checked, State(view, desk1.Id).State);
        Assert.DoesNotContain(view.ToCheck, t => t.Id == desk1.Id);

        // The Director ticking a flagged task themselves: done and checked at once. Un-ticking clears both.
        (await Post(director, "/api/checklists/tick", new TickRequest(today, desk1.Id, false))).EnsureSuccessStatusCode();
        (await Post(director, "/api/checklists/tick", new TickRequest(today, desk1.Id, true))).EnsureSuccessStatusCode();
        view = await (await director.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>();
        Assert.Equal((TaskStates.Checked, "Tester", "Tester"), (State(view, desk1.Id).State, State(view, desk1.Id).DoneBy, State(view, desk1.Id).CheckedBy));
    }

    [Fact]
    public async Task Changing_templates_and_ticking_need_their_permissions()
    {
        (string today, _) = await ServicesAsync();
        HttpClient nobody = await desk.SignedInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(nobody, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Anything", null, null, null, false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(nobody, "/api/checklists/tick", new TickRequest(today, Guid.NewGuid(), true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nobody.GetAsync("/api/checklists/templates")).StatusCode);
    }

    static readonly Guid Director = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000004");
    static readonly Guid Presenter = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000001");

    [Fact]
    public async Task A_station_screen_gets_its_checklist_ticks_it_and_the_director_checks_it()
    {
        (string today, _) = await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks, Permissions.Fleet);
        TaskView scene = await (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Desk scene loaded", "Scene 4: Sunday.", null, -20, true))).JsonAsync<TaskView>();
        TaskView slides = await (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Presenter, TaskPhases.Before, "Slides open", null, null, null, false))).JsonAsync<TaskView>();
        string mixer = await EnrolAndApprove(editor, "aa:bb:cc:00:10:01", "Mixer screen " + Sunday.Id, Mixer);
        string director = await EnrolAndApprove(editor, "aa:bb:cc:00:10:02", "Director screen " + Sunday.Id, Director);

        // Its own tasks only, and the version /events carries.
        JsonElement list = await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        JsonElement task = Assert.Single(list.GetProperty("tasks").EnumerateArray());
        Assert.Equal(("checklist", "Desk scene loaded", "o", "b"), (list.GetProperty("kind").GetString(), task.GetProperty("t").GetString(),
            task.GetProperty("st").GetString(), task.GetProperty("ph").GetString()));
        Assert.Equal(list.GetProperty("start").GetInt64() - 20 * 60, task.GetProperty("due").GetInt64());
        Assert.Equal(0, task.GetProperty("at").GetInt64());  // open: not done yet
        Assert.Equal("Asher Parry", list.GetProperty("who").GetString());  // rostered on "Mixer" in Elvanto
        Assert.Equal(list.GetProperty("version").GetString(), await EventsVersionAsync(mixer));

        // Ticked (queued offline five minutes ago): done, as the Mixer, at that time; the version moves on.
        long at = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = scene.Id, done = true, at })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = slides.Id, done = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Screen(mixer, HttpMethod.Post, "/device/check", new { service = today, task = scene.Id, reopen = false })).StatusCode);
        JsonElement after = await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        Assert.NotEqual(list.GetProperty("version").GetString(), after.GetProperty("version").GetString());
        Assert.Equal(("d", "Mixer", at), (after.GetProperty("tasks")[0].GetProperty("st").GetString(), after.GetProperty("tasks")[0].GetProperty("by").GetString(),
            after.GetProperty("tasks")[0].GetProperty("at").GetInt64()));
        ChecklistView web = await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>();
        Assert.Equal(at, State(web, scene.Id).DoneAt!.Value.ToUnixTimeSeconds());
        Assert.Equal("Asher Parry", web.Stations.Single(s => s.StationId == Mixer).Who);  // the Live page shows it too

        // The Director's screen: every other station's progress, and the task to check, which it checks.
        JsonElement overview = await (await Screen(director, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        Assert.Equal("overview", overview.GetProperty("kind").GetString());
        Assert.Equal("Desk scene loaded", Assert.Single(overview.GetProperty("check").EnumerateArray()).GetProperty("t").GetString());
        JsonElement presenter = overview.GetProperty("stations").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Presenter PC");
        JsonElement open = Assert.Single(presenter.GetProperty("tasks").EnumerateArray());
        Assert.Equal(("Slides open", "o"), (open.GetProperty("t").GetString(), open.GetProperty("st").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(director, HttpMethod.Post, "/device/check", new { service = today, task = scene.Id, reopen = false })).StatusCode);
        // The station never sees the check: still "d" on the Mixer.
        Assert.Equal("d", (await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>()).GetProperty("tasks")[0].GetProperty("st").GetString());
        Assert.Equal(TaskStates.Checked, State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), scene.Id).State);

        // The Director's screen ticks another station's task.
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(director, HttpMethod.Post, "/device/tick", new { service = today, task = slides.Id, done = true })).StatusCode);
        Assert.Equal("Director", State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), slides.Id).DoneBy);
    }

    [Fact]
    public async Task A_station_screen_directs_when_its_person_is_on_director_too_or_when_it_chooses()
    {
        (string today, string next) = await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks, Permissions.Fleet);
        await Post(editor, "/api/checklists/tasks", new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Desk scene loaded", null, null, null, false));
        string mixer = await EnrolAndApprove(editor, "aa:bb:cc:00:30:01", "Mixer and direct " + Sunday.Id, Mixer);
        string director = await EnrolAndApprove(editor, "aa:bb:cc:00:30:02", "Director only " + Sunday.Id, Director);
        async Task<JsonElement> List(string token) => await (await Screen(token, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        Task<HttpResponseMessage> Choose(string token, string service, bool on) => Screen(token, HttpMethod.Post, "/device/director", new { service, on });

        // Someone else directs: its own station, and nobody is asked...
        JsonElement own = await List(mixer);
        Assert.Equal(("checklist", "Mixer"), (own.GetProperty("kind").GetString(), own.GetProperty("station").GetString()));
        Assert.False(own.TryGetProperty("dir", out _));
        Assert.Equal(HttpStatusCode.Conflict, (await Choose(mixer, today, true)).StatusCode);

        // ...but the one rostered on it may direct from a station: offered, by display name (case and spacing aside).
        using (IServiceScope scope = desk.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Person>>();
            var asher = new Person { UserName = $"p{Guid.NewGuid():N}", DisplayName = "asher  PARRY", JoinedAt = DateTimeOffset.UtcNow };
            await users.CreateAsync(asher);
            var role = new Role { Id = Guid.NewGuid(), Name = $"r{Guid.NewGuid():N}"[..20], Permissions = [Permissions.DirectFromStation] };
            db.DeskRoles.Add(role);
            db.PersonRoles.Add(new PersonRole { PersonId = asher.Id, RoleId = role.Id });
            await db.SaveChangesAsync();
        }
        own = await List(mixer);
        Assert.Equal(("checklist", "Mixer", "no"), (own.GetProperty("kind").GetString(), own.GetProperty("home").GetString(), own.GetProperty("dir").GetString()));
        Assert.False((await List(director)).TryGetProperty("dir", out _));   // the Director's own screen has no switch

        // The roster has the Mixer's person on Director too: the Director's overview, by itself.
        var cache = desk.Services.GetRequiredService<RunSheetCache>();
        RosterService service = cache.Roster[0];
        cache.Roster = [service with { Positions = [.. service.Positions, new RosterPosition("Sunday AM", "Director", ["Asher Parry"])] }, .. cache.Roster.Skip(1)];
        JsonElement auto = await List(mixer);
        Assert.Equal(("overview", "Director", "Mixer", "auto"), (auto.GetProperty("kind").GetString(), auto.GetProperty("station").GetString(),
            auto.GetProperty("home").GetString(), auto.GetProperty("dir").GetString()));
        Assert.Contains(auto.GetProperty("stations").EnumerateArray(), st => st.GetProperty("name").GetString() == "Mixer");   // its own tasks, as a card
        Assert.NotEqual(own.GetProperty("version").GetString(), await EventsVersionAsync(mixer));   // the stream moves it on at once

        // Back to its station for this service, then directing again by choice.
        Assert.Equal(HttpStatusCode.NoContent, (await Choose(mixer, today, false)).StatusCode);
        Assert.Equal(("checklist", "off"), ((await List(mixer)).GetProperty("kind").GetString(), (await List(mixer)).GetProperty("dir").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await Choose(mixer, today, true)).StatusCode);
        Assert.Equal(("overview", "on"), ((await List(mixer)).GetProperty("kind").GetString(), (await List(mixer)).GetProperty("dir").GetString()));

        // Directing, it checks as the Director does.
        Guid scene = (await List(mixer)).GetProperty("stations").EnumerateArray().Single(st => st.GetProperty("name").GetString() == "Mixer")
            .GetProperty("tasks")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = scene, done = true })).StatusCode);
        Assert.Equal("Director", State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), scene).DoneBy);

        // Only the service on show, and never the Director's own screen.
        Assert.Equal(HttpStatusCode.Conflict, (await Choose(mixer, next, true)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Choose(director, today, true)).StatusCode);

        // The next service goes by its roster again: the choice was for this one. Nobody's on its Mixer, so nobody's asked.
        cache.Current = cache.Current! with { Id = next };
        cache.Roster = [.. cache.Roster.Select(r => r with { Id = r.Id == today ? "gone" : r.Id })];
        JsonElement later = await List(mixer);
        Assert.Equal("checklist", later.GetProperty("kind").GetString());
        Assert.False(later.TryGetProperty("dir", out _));
    }

    [Fact]
    public async Task A_screens_stream_says_who_it_is_and_a_rename_or_new_station_goes_out_at_once()
    {
        await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks, Permissions.Fleet);
        string name = "Renamed " + Sunday.Id;
        string token = await EnrolAndApprove(editor, "aa:bb:cc:00:31:01", name, Mixer);
        var events = new HttpRequestMessage(HttpMethod.Get, "/events");
        events.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage stream = await desk.Client().SendAsync(events, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
        async Task<string> Me()
        {
            for (;;)
            {
                string line = (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!;
                if (line.StartsWith("data: ")) return JsonDocument.Parse(line["data: ".Length..]).RootElement.GetProperty("me").GetString()!;
            }
        }
        Assert.Equal($"{name} (Mixer)", await Me());

        Guid id = (await (await editor.GetAsync("/api/fleet")).JsonAsync<FleetView>()).Devices.Single(d => d.Name == name).Id;
        (await Post(editor, "/api/fleet/update", new UpdateDeviceRequest(id, name + " 2", Director))).EnsureSuccessStatusCode();
        Assert.Equal($"{name} 2 (Director)", await Me());   // within 5 s, not at the 15 s keepalive
    }

    [Fact]
    public async Task A_template_task_is_copied_with_its_sub_tasks_to_the_end_of_another_types_template()
    {
        await ServicesAsync();
        ServiceType evening = new("type-" + Guid.NewGuid().ToString("N")[..8], "Sunday Evenings");
        using (IServiceScope scope = desk.Services.CreateScope())
            await Checklists.RememberTypesAsync(scope.ServiceProvider.GetRequiredService<DeskDbContext>(), [evening], CancellationToken.None);
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks);
        TaskView sermon = await (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, Sunday.Id, null, Presenter, TaskPhases.Before,
            "Setup Sermon", "The notes.", null, -10, true))).JsonAsync<TaskView>();
        foreach (string title in new[] { "Check email", "Print notes" })
            (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, null, null, Presenter, TaskPhases.Before, title, null, null, null, false, null, sermon.Id))).EnsureSuccessStatusCode();
        (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, evening.Id, null, Presenter, TaskPhases.Before, "Already there", null, null, null, false))).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(editor, "/api/checklists/tasks/copy", new CopyTaskRequest(sermon.Id, [Sunday.Id]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(editor, "/api/checklists/tasks/copy", new CopyTaskRequest(sermon.Id, ["type-nope"]))).StatusCode);
        (await Post(editor, "/api/checklists/tasks/copy", new CopyTaskRequest(sermon.Id, [evening.Id]))).EnsureSuccessStatusCode();

        TemplatesView templates = await (await editor.GetAsync("/api/checklists/templates")).JsonAsync<TemplatesView>();
        List<TaskView> there = [.. templates.Types.Single(t => t.Id == evening.Id).Tasks];
        Assert.Equal(["Already there", "Setup Sermon"], there.Select(t => t.Title));
        TaskView copy = there[1];
        Assert.NotEqual(sermon.Id, copy.Id);
        Assert.Equal((Presenter, TaskPhases.Before, "The notes.", -10, true), (copy.StationId, copy.Phase, copy.Hint, copy.DueMinutes, copy.NeedsCheck));
        Assert.Equal(["Check email", "Print notes"], copy.Subtasks!.Select(x => x.Title));
        // The original is untouched, and a sub-task can't be copied alone.
        Assert.Equal(2, templates.Types.Single(t => t.Id == Sunday.Id).Tasks.Single(t => t.Id == sermon.Id).Subtasks!.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(editor, "/api/checklists/tasks/copy", new CopyTaskRequest(copy.Subtasks![0].Id, [Sunday.Id]))).StatusCode);
    }

    [Fact]
    public async Task A_task_with_sub_tasks_is_done_when_its_last_one_is_and_reopens_when_one_is_undone()
    {
        (string today, _) = await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks, Permissions.Fleet, Permissions.Direct);
        TaskView slides = await (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before,
            "Set up sermon slides", null, null, -15, false))).JsonAsync<TaskView>();
        // Sub-tasks: their own hint and due time; the parent's template, station and phase, whatever is sent.
        TaskView graphic = await (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, null, null, Presenter, TaskPhases.After,
            "Check the sermon graphic", "On the shared drive.", null, -30, true, null, slides.Id))).JsonAsync<TaskView>();
        TaskView notes = await (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, null, null, Mixer, TaskPhases.Before,
            "Print the sermon notes", null, null, null, false, null, slides.Id))).JsonAsync<TaskView>();
        Assert.Equal((Mixer, TaskPhases.Before, slides.Id), (graphic.StationId, graphic.Phase, graphic.ParentId));
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(editor, "/api/checklists/tasks", new TaskRequest(null, null, null, Mixer, TaskPhases.Before,
            "Too deep", null, null, null, false, null, graphic.Id))).StatusCode);
        ServiceTypeView template = (await (await editor.GetAsync("/api/checklists/templates")).JsonAsync<TemplatesView>()).Types.Single(t => t.Id == Sunday.Id);
        TaskView top = Assert.Single(template.Tasks);
        Assert.Equal([graphic.Id, notes.Id], top.Subtasks!.Select(x => x.Id));

        // The task itself can't be ticked while a sub-task is open, from the web or a screen.
        Assert.Equal(HttpStatusCode.Conflict, (await Post(editor, "/api/checklists/tick", new TickRequest(today, slides.Id, true))).StatusCode);

        // The screen gets them inside the task, ticks one: the task stays open.
        string mixer = await EnrolAndApprove(editor, "aa:bb:cc:00:10:21", "Mixer screen s" + Sunday.Id, Mixer);
        JsonElement task = Assert.Single((await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>()).GetProperty("tasks").EnumerateArray());
        Assert.Equal(["Check the sermon graphic", "Print the sermon notes"], task.GetProperty("sub").EnumerateArray().Select(x => x.GetProperty("t").GetString()));
        Assert.Equal("On the shared drive.", task.GetProperty("sub")[0].GetProperty("h").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = graphic.Id, done = true })).StatusCode);
        TaskView live = State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), slides.Id);
        Assert.Equal((TaskStates.Open, TaskStates.Done, "Mixer"), (live.State, live.Subtasks![0].State, live.Subtasks[0].DoneBy));
        Assert.Equal(HttpStatusCode.Conflict, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = slides.Id, done = true })).StatusCode);
        // Done and flagged: the Director's to check, like any task.
        Assert.Contains((await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>()).ToCheck, t => t.Id == graphic.Id);

        // The last one, from Live: the task is done. The Director reopening one reopens it.
        (await Post(editor, "/api/checklists/tick", new TickRequest(today, notes.Id, true))).EnsureSuccessStatusCode();
        Assert.Equal(TaskStates.Done, State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), slides.Id).State);
        (await Post(editor, "/api/checklists/check", new CheckRequest(today, graphic.Id, true))).EnsureSuccessStatusCode();
        live = State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), slides.Id);
        Assert.Equal((TaskStates.Open, TaskStates.Open), (live.State, live.Subtasks![0].State));

        // Ticked again, the last open sub-task ticks the task; unticking the task is allowed.
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = graphic.Id, done = true })).StatusCode);
        Assert.Equal(TaskStates.Done, State(await (await editor.GetAsync("/api/checklists/live")).JsonAsync<ChecklistView>(), slides.Id).State);
        (await Post(editor, "/api/checklists/tick", new TickRequest(today, slides.Id, false))).EnsureSuccessStatusCode();

        // Turned off for the service, the task takes its sub-tasks with it; removed, so does the template.
        (await Post(editor, "/api/checklists/services/skip", new SkipRequest(today, slides.Id, true))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await Screen(mixer, HttpMethod.Post, "/device/tick", new { service = today, task = notes.Id, done = false })).StatusCode);
        (await Post(editor, "/api/checklists/tasks/remove", new TaskIdRequest(slides.Id))).EnsureSuccessStatusCode();
        Assert.Empty((await (await editor.GetAsync("/api/checklists/templates")).JsonAsync<TemplatesView>()).Types.Single(t => t.Id == Sunday.Id).Tasks);
        using IServiceScope scope = desk.Services.CreateScope();
        Assert.False(scope.ServiceProvider.GetRequiredService<DeskDbContext>().ChecklistTasks.Any(t => t.Id == graphic.Id));
    }

    [Fact]
    public async Task A_trainee_on_the_service_gets_a_check_in_from_their_station_and_the_director()
    {
        (string today, _) = await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks, Permissions.Fleet);
        string mixer = await EnrolAndApprove(editor, "aa:bb:cc:00:10:11", "Mixer screen t" + Sunday.Id, Mixer);
        string director = await EnrolAndApprove(editor, "aa:bb:cc:00:10:12", "Director screen t" + Sunday.Id, Director);
        // Elvanto has Tess on the Mixer's trainee seat at today's service; she's watching, here.
        DeskPosition seat = new("am/mixer-trainee", "Production Ministry", "Sunday AM", "Mixer - Trainee"), main = new("am/mixer", "Production Ministry", "Sunday AM", "Mixer");
        string tess = "tess-" + Sunday.Id;
        var start = desk.Services.GetRequiredService<RunSheetCache>().Current!.Start;
        desk.Roster.Data = new RosterData(
            [new ElvantoService(today, "Morning Service", start, Sunday, [main, seat],
                [new DeskAssignment(main.Id, "asher", "Asher Parry"), new DeskAssignment(seat.Id, tess, "Tess Trainee")])],
            [new ElvantoPerson(tess, "Tess Trainee", [seat])], start.AddMonths(-6), DateTimeOffset.UtcNow);
        using (IServiceScope scope = desk.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            db.RosterTrainings.Add(new RosterTraining
            {
                Id = Guid.NewGuid(), PersonId = tess, PersonName = "Tess Trainee", Position = "Mixer", Stage = RosterStages.Watching,
                StartedAt = DateTimeOffset.UtcNow, StageAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "t",
            });
            await db.SaveChangesAsync();
        }

        JsonElement list = await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        JsonElement trainee = Assert.Single(list.GetProperty("train").EnumerateArray());
        Assert.Equal((tess, "Tess Trainee", "Mixer", "watching", ""), (trainee.GetProperty("p").GetString(), trainee.GetProperty("n").GetString(),
            trainee.GetProperty("s").GetString(), trainee.GetProperty("st").GetString(), trainee.GetProperty("v").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(mixer, HttpMethod.Post, "/device/checkin",
            new { service = today, person = tess, station = "Mixer", verdict = RosterVerdicts.GettingThere })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Screen(mixer, HttpMethod.Post, "/device/checkin",
            new { service = today, person = tess, station = "Presenter PC", verdict = RosterVerdicts.Ready })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Screen(mixer, HttpMethod.Post, "/device/checkin",
            new { service = today, person = tess, station = "Mixer", verdict = "great" })).StatusCode);
        list = await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        Assert.Equal(RosterVerdicts.GettingThere, list.GetProperty("train")[0].GetProperty("v").GetString());

        // The Director's screen sees her too, without the Mixer's check-in, and gives its own.
        JsonElement overview = await (await Screen(director, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        Assert.Equal("", Assert.Single(overview.GetProperty("train").EnumerateArray()).GetProperty("v").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(director, HttpMethod.Post, "/device/checkin",
            new { service = today, person = tess, station = "Mixer", verdict = RosterVerdicts.Ready })).StatusCode);
        using (IServiceScope scope = desk.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            List<RosterCheckIn> checkIns = [.. db.RosterCheckIns.Where(c => c.PersonId == tess).OrderBy(c => c.At)];
            Assert.Equal([(RosterCheckInRoles.Mentor, RosterVerdicts.GettingThere), (RosterCheckInRoles.Director, RosterVerdicts.Ready)],
                checkIns.Select(c => (c.Role, c.Verdict)));
            Assert.Equal("Asher Parry (Mixer screen)", checkIns[0].By);
        }
    }

    [Fact]
    public async Task Every_screen_with_a_station_has_a_checklist_and_one_without_has_none()
    {
        await ServicesAsync();
        HttpClient admin = await desk.SignedInAsync(Permissions.Fleet);
        string livestream = await EnrolAndApprove(admin, "aa:bb:cc:00:10:03", "Livestream screen " + Sunday.Id, new Guid("2f1c0b8e-6a4d-4c7e-9b1a-000000000003"));
        string foyer = await EnrolAndApprove(admin, "aa:bb:cc:00:10:04", "Foyer screen " + Sunday.Id, null);

        JsonElement list = await (await Screen(livestream, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>();
        Assert.Equal(("Livestream", "checklist"), (list.GetProperty("station").GetString(), list.GetProperty("kind").GetString()));
        Assert.StartsWith("#", list.GetProperty("colour").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Screen(foyer, HttpMethod.Get, "/device/checklist")).StatusCode);
        Assert.Equal("", await EventsVersionAsync(foyer));
    }

    [Fact]
    public async Task A_wiki_page_as_a_guide_reaches_the_screen_as_a_signed_link_only_while_it_may_be_opened_from_the_desk()
    {
        await ServicesAsync();
        HttpClient editor = await desk.SignedInAsync(Permissions.Tasks, Permissions.Fleet, Permissions.WikiRead, Permissions.WikiEdit);
        string slug = "guide-" + Sunday.Id;
        WikiPageView page = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, slug, "Scene guide", "Scene 4.", false))).JsonAsync<WikiPageView>();

        // Not open to the desk: refused as a guide.
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Desk scene", null, null, null, false, page.Id))).StatusCode);
        page = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(page.Id, slug, page.Title, page.Body, true, page.UpdatedAt))).JsonAsync<WikiPageView>();
        TaskView task = await (await Post(editor, "/api/checklists/tasks",
            new TaskRequest(null, Sunday.Id, null, Mixer, TaskPhases.Before, "Desk scene", null, null, null, false, page.Id))).JsonAsync<TaskView>();
        Assert.Equal(page.Id, task.GuidePageId);

        string mixer = await EnrolAndApprove(editor, "aa:bb:cc:00:10:05", "Mixer guide " + Sunday.Id, Mixer);
        string guide = (await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>())
            .GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == task.Id).GetProperty("g").GetString()!;
        Assert.Contains("/g/", guide);
        Assert.Equal(HttpStatusCode.OK, (await desk.Client().GetAsync(new Uri(guide).AbsolutePath)).StatusCode);

        // Closed to the desk: the screen shows no code.
        (await Post(editor, "/api/wiki/pages", new WikiPageRequest(page.Id, slug, page.Title, page.Body, false, page.UpdatedAt))).EnsureSuccessStatusCode();
        Assert.Equal("", (await (await Screen(mixer, HttpMethod.Get, "/device/checklist")).JsonAsync<JsonElement>())
            .GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == task.Id).GetProperty("g").GetString());
    }

    Task<HttpResponseMessage> Screen(string token, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return desk.Client().SendAsync(request);
    }

    async Task<string> EventsVersionAsync(string token)
    {
        var events = new HttpRequestMessage(HttpMethod.Get, "/events");
        events.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage stream = await desk.Client().SendAsync(events, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
        string line = (await reader.ReadLineAsync())!;
        return JsonDocument.Parse(line["data: ".Length..]).RootElement.GetProperty("cl").GetString()!;
    }

    async Task<string> EnrolAndApprove(HttpClient admin, string mac, string name, Guid? station)
    {
        HttpClient screen = desk.Client();
        JsonElement code = await (await screen.PostAsJsonAsync("/device/code", new { mac, firmware = "1.4.2" })).JsonAsync<JsonElement>();
        (await Post(admin, "/api/fleet/approve", new ApproveDeviceRequest(code.GetProperty("user_code").GetString()!, name[..Math.Min(40, name.Length)], station))).EnsureSuccessStatusCode();
        JsonElement token = await (await screen.PostAsJsonAsync("/device/token", new { device_code = code.GetProperty("device_code").GetString() })).JsonAsync<JsonElement>();
        return token.GetProperty("access_token").GetString()!;
    }

    static TaskView State(ChecklistView view, Guid id) => view.Stations.SelectMany(s => s.Tasks).Single(t => t.Id == id);

    async Task StationTicksAsync(string serviceId, Guid taskId)
    {
        using IServiceScope scope = desk.Services.CreateScope();
        DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
        await Checklists.TickAsync(db, serviceId, (await db.ChecklistTasks.FindAsync(taskId))!, true, "Mixer", director: false);
    }

    static Task<HttpResponseMessage> Post(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }
}
