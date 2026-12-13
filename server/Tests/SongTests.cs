using System.Net;
using System.Net.Http.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Songs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using P = GSBC.ElvantoDisplay.Server.Songs.ProPresenterApi;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>The song library: copying ProPresenter's chosen libraries, the rules that keep a bad read from emptying it, and search.</summary>
public sealed class SongTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    const string Congregational = "2081071B-C565-4648-9874-E4E70791AE68";
    const string Choir = "C334377B-C3C3-45AC-BF71-BF67C0851596";
    const string Scripture = "A221D949-12F8-489B-8ED7-6DDD02298CFD";

    static P.Presentation Song(string uuid, string name, params (string Name, string[] Slides)[] groups)
    {
        List<P.Group> gs = groups.Select((g, i) => new P.Group($"{uuid}-g{i}", g.Name, new P.Colour(0.8, 0, 0.3), g.Slides.Select(s => new P.Slide(s)).ToList())).ToList();
        return new P.Presentation(new P.Item(uuid, name), gs, [], null);
    }

    /// <summary>ProPresenter with three libraries; only the ones a test chooses are copied.</summary>
    void Library(int congregational = 3)
    {
        FakeProPresenter pp = desk.ProPresenter;
        pp.FailOn = null;
        lock (pp.Calls) pp.Calls.Clear();
        pp.Libraries.Clear();
        pp.Libraries.AddRange([new P.Library(Congregational, "Congregational"), new P.Library(Choir, "Choir"), new P.Library(Scripture, "Scripture Readings")]);
        pp.Items.Clear();
        P.Presentation reasons = Song("R", "10,000 Reasons",
            ("Chorus", ["Bless the Lord, \nOh my soul."]), ("Verse 1", ["The sun comes up,\nit's a new day dawning,\nit's time to sing Your song again"]),
            ("Hidden", []));
        // An arrangement singing the chorus twice, ProPresenter 22's made-up "Master", and a disabled slide.
        reasons = reasons with
        {
            Arrangements = [new P.Arrangement(new P.Item("A1", "Default"), ["R-g0", "R-g1", "R-g0"]), new P.Arrangement(new P.Item("R", "Master"), ["R-g0", "R-g1"])],
            CurrentArrangement = "A1",
            Groups = [.. reasons.Groups!.Take(2), new P.Group("R-g9", "Tag", null, [new P.Slide("Not sung", Enabled: false)])],
        };
        List<P.Presentation> songs = [reasons, Song("H", "He’s Able", ("Verse", ["He’s able, He’s able,\nI know He’s able"]))];
        for (int i = 0; i < congregational - 2; i++)
            songs.Add(Song($"C{i}", $"Song {i}", ("Verse", [$"Line number {i}"])));
        pp.Items[Congregational] = songs;
        pp.Items[Choir] = [Song("D", "Deep and Wide", ("Verse", ["There's a fountain flowing deep and wide"]))];
        pp.Items[Scripture] = [Song("J", "John 3:16", ("Reading", ["For God so loved the world"]))];
    }

    /// <summary>Ticks libraries, given by their uuid in the fake ProPresenter now; the settings keep their names.</summary>
    async Task ChooseAsync(params string[] libraries)
    {
        using IServiceScope scope = desk.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
        SongSettings s = await db.SongSettings.FindAsync(SongSettings.Only) ?? db.SongSettings.Add(new SongSettings()).Entity;
        s.Libraries = [.. libraries.Select(u => desk.ProPresenter.Libraries.Single(l => l.Uuid == u).Name)];
        await db.SaveChangesAsync();
    }

    Task CopyAsync() => desk.Services.GetRequiredService<SongCopy>().CopyAsync(CancellationToken.None);

    async Task<List<Song>> RowsAsync()
    {
        using IServiceScope scope = desk.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeskDbContext>().Songs.AsNoTracking().ToListAsync();
    }

    async Task<SongSettings> SettingsAsync()
    {
        using IServiceScope scope = desk.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeskDbContext>().SongSettings.AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task Only_chosen_libraries_are_copied_and_found_by_name_or_words()
    {
        Library();
        await ChooseAsync();
        await CopyAsync();
        Assert.DoesNotContain(desk.ProPresenter.Calls, c => c.StartsWith("presentation"));   // nothing chosen: nothing read

        await ChooseAsync(Congregational, Choir);
        await CopyAsync();
        List<Song> rows = await RowsAsync();
        Assert.Equal(4, rows.Count(r => r.RemovedAt is null));
        Assert.DoesNotContain(rows, r => r.Library == "Scripture Readings");
        Assert.Contains(rows, r => r.Name == "10,000 Reasons");   // the presentation's name, not "… - [ Default ]"
        Assert.All(desk.ProPresenter.Calls, c => Assert.Matches("^(version|libraries|library |presentation )", c));

        HttpClient reader = await desk.SignedInAsync(Permissions.SongsRead);
        async Task<SongListView> Find(string q) => await (await reader.GetAsync($"/api/songs?q={Uri.EscapeDataString(q)}")).JsonAsync<SongListView>();

        SongListView all = await Find("");
        Assert.Equal(4, all.Total);
        Assert.Equal(["Choir", "Congregational"], all.Libraries);
        Assert.Equal("Deep and Wide", (await Find("fountain flowing")).Songs.Single().Name);
        Assert.Equal("There's a fountain flowing deep and wide", (await Find("fount")).Songs.Single().Preview);
        Assert.Empty((await Find("ountain")).Songs);   // the start of a word only
        Assert.Equal("He’s Able", (await Find("he's able")).Songs.Single().Name);
        Assert.Equal("He’s Able", (await Find("hes")).Songs.Single().Name);
        Assert.Equal("10,000 Reasons", (await Find("10000")).Songs.Single().Name);
        Assert.Equal("10,000 Reasons", (await Find("10,000 reasons")).Songs.Single().Name);
        // Name matches first, then songs with the words in them.
        Assert.Equal(["Song 0", "10,000 Reasons"], (await Find("song")).Songs.Select(s => s.Name));

        Guid id = rows.Single(r => r.Name == "10,000 Reasons").Id;
        SongView song = await (await reader.GetAsync($"/api/songs/{id}")).JsonAsync<SongView>();
        Assert.Equal(["Default"], song.Arrangements.Select(a => a.Name));   // "Master" is ProPresenter's, not a real one
        Assert.Equal("A1", song.DefaultArrangement);
        Assert.Equal(["R-g0", "R-g1", "R-g0"], song.Arrangements[0].Groups);
        Assert.Equal("#cc004d", song.Groups[0].Colour);
        Assert.Equal("Bless the Lord,\nOh my soul.", song.Groups[0].Slides.Single());   // trailing spaces gone, line breaks kept
        Assert.Empty(song.Groups.Single(g => g.Name == "Tag").Slides);   // a disabled slide isn't sung
    }

    [Fact]
    public async Task A_read_that_fails_halfway_changes_nothing()
    {
        Library();
        await ChooseAsync(Congregational, Choir);
        await CopyAsync();
        int live = (await RowsAsync()).Count(r => r.RemovedAt is null);

        desk.ProPresenter.FailOn = "H";
        await CopyAsync();
        Assert.Equal(live, (await RowsAsync()).Count(r => r.RemovedAt is null));
        SongSettings s = await SettingsAsync();
        Assert.Contains("didn't answer", s.Problem);
        Assert.Contains("stopped after", s.Problem);
        Assert.Contains("nothing was changed", s.Problem);

        desk.ProPresenter.FailOn = null;
        await CopyAsync();
        Assert.Null((await SettingsAsync()).Problem);
    }

    [Fact]
    public async Task Songs_gone_from_ProPresenter_or_an_unticked_library_are_removed_and_come_back_as_the_same_rows()
    {
        Library();
        await ChooseAsync(Congregational, Choir);
        await CopyAsync();
        Guid deep = (await RowsAsync()).Single(r => r.Uuid == "D").Id;

        desk.ProPresenter.Items[Congregational].RemoveAll(p => p.Id.Uuid == "H");
        await CopyAsync();
        Assert.NotNull((await RowsAsync()).Single(r => r.Uuid == "H").RemovedAt);

        await ChooseAsync(Congregational);   // Choir unticked
        await CopyAsync();
        Assert.NotNull((await RowsAsync()).Single(r => r.Uuid == "D").RemovedAt);
        HttpClient reader = await desk.SignedInAsync(Permissions.SongsRead);
        Assert.DoesNotContain((await (await reader.GetAsync("/api/songs")).JsonAsync<SongListView>()).Songs, s => s.Id == deep);
        Assert.True((await (await reader.GetAsync($"/api/songs/{deep}")).JsonAsync<SongView>()).Removed);   // a saved link still opens

        await ChooseAsync(Congregational, Choir);
        await CopyAsync();
        Song back = (await RowsAsync()).Single(r => r.Uuid == "D");
        Assert.Equal(deep, back.Id);
        Assert.Null(back.RemovedAt);
    }

    [Fact]
    public async Task A_read_removing_most_of_a_chosen_library_waits_for_a_person()
    {
        Library(congregational: 20);
        await ChooseAsync(Congregational);
        await CopyAsync();
        Assert.Equal(20, (await RowsAsync()).Count(r => r.RemovedAt is null && r.LibraryUuid == Congregational));

        // ProPresenter now shows the library nearly empty (another workspace open, say): not saved.
        desk.ProPresenter.Items[Congregational].RemoveRange(2, 18);
        await CopyAsync();
        Assert.Equal(20, (await RowsAsync()).Count(r => r.RemovedAt is null && r.LibraryUuid == Congregational));
        HttpClient manager = await desk.SignedInAsync(Permissions.SongsRead, Permissions.SongsManage);
        SongCopyStatus waiting = await (await manager.GetAsync("/api/songs/status")).JsonAsync<SongCopyStatus>();
        Assert.True(waiting.Waiting);
        Assert.Contains("would remove 18 of the 20", waiting.Problem);

        // Confirmed: saved.
        desk.Services.GetRequiredService<SongCopy>().Kick(force: true);
        for (int i = 0; i < 100 && (await RowsAsync()).Count(r => r.RemovedAt is null && r.LibraryUuid == Congregational) != 2; i++)
            await Task.Delay(50);
        Assert.Equal(2, (await RowsAsync()).Count(r => r.RemovedAt is null && r.LibraryUuid == Congregational));
        Assert.False((await (await manager.GetAsync("/api/songs/status")).JsonAsync<SongCopyStatus>()).Waiting);
    }

    [Fact]
    public async Task ProPresenter_restarting_with_new_library_uuids_keeps_every_song()
    {
        Library();
        await ChooseAsync(Congregational, Choir);
        await CopyAsync();
        Dictionary<string, Guid> ids = (await RowsAsync()).Where(r => r.RemovedAt is null).ToDictionary(r => r.Uuid, r => r.Id);
        Assert.Equal(4, ids.Count);

        // ProPresenter 21 makes up new library uuids every time it starts; the presentations keep theirs.
        FakeProPresenter pp = desk.ProPresenter;
        foreach ((string old, string fresh) in new[] { (Congregational, "11111111-0000-0000-0000-000000000001"), (Choir, "11111111-0000-0000-0000-000000000002") })
        {
            int i = pp.Libraries.FindIndex(l => l.Uuid == old);
            pp.Libraries[i] = pp.Libraries[i] with { Uuid = fresh };
            pp.Items[fresh] = pp.Items[old];
            pp.Items.Remove(old);
        }
        await CopyAsync();

        List<Song> rows = (await RowsAsync()).Where(r => r.RemovedAt is null).ToList();
        Assert.Null((await SettingsAsync()).Problem);
        Assert.Equal(ids, rows.ToDictionary(r => r.Uuid, r => r.Id));   // every song still there, as the same rows: saved links still open
        Assert.Equal("11111111-0000-0000-0000-000000000002", rows.Single(r => r.Uuid == "D").LibraryUuid);
    }

    [Fact]
    public async Task ProPresenter_no_longer_listing_a_chosen_library_waits_for_a_person()
    {
        Library(congregational: 20);
        await ChooseAsync(Congregational, Choir);
        await CopyAsync();

        // ProPresenter answers but lists other libraries (restarted with another library folder, say): not saved.
        desk.ProPresenter.Libraries.RemoveAll(l => l.Uuid is Congregational or Choir);
        await CopyAsync();
        Assert.Equal(21, (await RowsAsync()).Count(r => r.RemovedAt is null));
        SongSettings s = await SettingsAsync();
        Assert.Contains("would remove 21 of the 21", s.Problem);
        Assert.Contains("no longer lists Choir and Congregational", s.Problem);

        // Unticking them is deliberate: their songs go.
        await ChooseAsync();
        await CopyAsync();
        Assert.Equal(0, (await RowsAsync()).Count(r => r.RemovedAt is null));
    }

    [Fact]
    public async Task Reading_and_choosing_need_their_permissions_and_the_settings_are_checked()
    {
        Library();
        HttpClient nobody = await desk.SignedInAsync();
        HttpClient reader = await desk.SignedInAsync(Permissions.SongsRead);
        HttpClient manager = await desk.SignedInAsync(Permissions.SongsRead, Permissions.SongsManage);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/songs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/songs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/songs/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(reader, "/api/songs/copy", new SongCopyRequest())).StatusCode);

        SongSettingsView view = await (await manager.GetAsync("/api/songs/settings")).JsonAsync<SongSettingsView>();
        Assert.Equal("ProPresenter 21.4", view.Version);
        Assert.Equal(3, view.Libraries.Count);

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(manager, "/api/songs/settings", new SongSettingsRequest("http://192.168.3.221", 49486, []))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(manager, "/api/songs/settings", new SongSettingsRequest("192.168.3.221", 0, []))).StatusCode);
        SongSettingsView saved = await (await Post(manager, "/api/songs/settings", new SongSettingsRequest(" 192.168.3.50 ", 50001, ["Choir"]))).JsonAsync<SongSettingsView>();
        Assert.Equal(("192.168.3.50", 50001), (saved.Host, saved.Port));
        Assert.Equal(["Choir"], saved.Chosen);

        // The save starts a copy of the chosen library.
        for (int i = 0; i < 100 && !(await RowsAsync()).Any(r => r.Uuid == "D" && r.RemovedAt is null); i++)
            await Task.Delay(50);
        Assert.Contains(await RowsAsync(), r => r.Uuid == "D" && r.RemovedAt is null);
        await Post(manager, "/api/songs/settings", new SongSettingsRequest("192.168.3.221", 49486, []));
    }

    static Task<HttpResponseMessage> Post(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }
}
