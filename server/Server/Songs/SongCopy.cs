using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Songs;

/// <summary>What a song's row keeps besides its name: its groups and arrangements, as stored in <see cref="Song.Content"/>.</summary>
public sealed record SongContent(List<SongGroupView> Groups, List<SongArrangementView> Arrangements, string? DefaultArrangement);

/// <summary>
/// Copies the songs in the chosen ProPresenter libraries into the database, every <see cref="Interval"/> and whenever the
/// choice changes or someone asks (docs/songs.md). ProPresenter's API doesn't say when a presentation changed, so every
/// copy reads every presentation (about a minute for 700 songs, one at a time), and only rows that differ are written.
/// <para>
/// <b>Only a complete read is saved.</b> A song not read is taken as gone from ProPresenter and marked removed, so one call
/// failing (ProPresenter closed halfway, a timeout) saves nothing at all rather than the songs it did get.
/// </para>
/// <para>
/// <b>And a read that would remove most of a chosen library's songs waits for a person</b> (<see cref="RemovalLimit"/>):
/// ProPresenter showing a different set of libraries (a fresh install, ProPresenter 22 with another workspace open, whose
/// libraries can share a name and uuid) must not empty the song library. Unticking a library is deliberate and not counted.
/// </para>
/// </summary>
public sealed class SongCopy(IProPresenter proPresenter, IServiceScopeFactory scopes, SongLibrary library, ILogger<SongCopy> log)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    /// <summary>A read removing more than this share of the live songs in still-chosen libraries (and more than a few) waits.</summary>
    const double RemovalLimit = 0.5;
    const int RemovalFloor = 10;

    readonly SemaphoreSlim _kick = new(0);
    readonly SemaphoreSlim _one = new(1, 1);
    volatile bool _force, _waiting;

    // The copy under way, and the last one's changes, for the settings page.
    volatile bool _running;
    int _done, _total;
    (int Songs, int Added, int Changed, int Removed) _last;

    /// <summary>Starts a copy now (a running one finishes first). <paramref name="force"/>: save it even if it removes most songs.</summary>
    public void Kick(bool force = false)
    {
        if (force)
            _force = true;
        if (_kick.CurrentCount == 0)
            _kick.Release();
    }

    public SongCopyStatus Status(SongSettings settings) => new(_running, _done, _total, settings.CopiedAt, settings.TriedAt, settings.Problem,
        _last.Songs, _last.Added, _last.Changed, _last.Removed, _waiting && settings.Problem is not null);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        for (;;)
        {
            try
            {
                await CopyAsync(ct);
            }
            // Never let it out: a background service that throws stops the whole server.
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(e, "copying songs from ProPresenter failed");
            }
            try
            {
                await _kick.WaitAsync(Interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One copy, start to finish. Public for the tests; the server runs it from <see cref="ExecuteAsync"/>.</summary>
    public async Task CopyAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        bool force = _force;
        _force = false;
        _running = true;
        _done = _total = 0;
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            SongSettings settings = await db.SongSettings.FindAsync([SongSettings.Only], ct) ?? db.SongSettings.Add(new SongSettings()).Entity;
            settings.TriedAt = DateTimeOffset.UtcNow;

            (List<Read>? read, HashSet<string> present, string? problem) = await ReadAsync(settings, ct);
            if (read is null)
            {
                _waiting = false;
                settings.Problem = problem;
                await db.SaveChangesAsync(ct);
                log.LogInformation("not copying songs: {Problem}", problem);
                return;
            }

            settings.Problem = await SaveAsync(db, settings, read, present, force, ct);
            // Nothing chosen and nothing to remove isn't a copy: the page keeps saying none has been made.
            if (settings.Problem is null && (settings.Libraries.Count > 0 || _last.Removed > 0))
                settings.CopiedAt = settings.TriedAt;
            await db.SaveChangesAsync(ct);
            await library.LoadAsync(db, ct);
        }
        finally
        {
            _running = false;
            _one.Release();
        }
    }

    sealed record Read(string LibraryUuid, string Library, string Uuid, string Name, SongContent Content);

    /// <summary>
    /// Every song in the chosen libraries ProPresenter lists, and the chosen libraries it lists; or null and why, if any part
    /// couldn't be read. Nothing chosen reads nothing, without asking ProPresenter.
    /// </summary>
    async Task<(List<Read>?, HashSet<string>, string?)> ReadAsync(SongSettings settings, CancellationToken ct)
    {
        List<Read> songs = [];
        HashSet<string> present = [];
        if (settings.Libraries.Count == 0)
            return (songs, present, null);

        string where = $"{settings.Host}:{settings.Port}";
        try
        {
            List<ProPresenterApi.Library> libraries = await proPresenter.LibrariesAsync(settings.Host, settings.Port, ct);
            List<(ProPresenterApi.Library Library, List<ProPresenterApi.Item> Items)> chosen = [];
            // By name: ProPresenter 21 gives its libraries new uuids every time it starts.
            foreach (ProPresenterApi.Library l in libraries.Where(l => settings.Libraries.Contains(l.Name)).DistinctBy(l => l.Name))
            {
                present.Add(l.Name);
                chosen.Add((l, (await proPresenter.LibraryAsync(settings.Host, settings.Port, l.Uuid, ct)).DistinctBy(i => i.Uuid).ToList()));
            }
            _total = chosen.Sum(c => c.Items.Count);
            foreach ((ProPresenterApi.Library l, List<ProPresenterApi.Item> items) in chosen)
                foreach (ProPresenterApi.Item item in items)
                {
                    ProPresenterApi.Presentation p = await proPresenter.PresentationAsync(settings.Host, settings.Port, item.Uuid, ct);
                    songs.Add(new Read(l.Uuid, l.Name, item.Uuid, Name(p, item), ToContent(p)));
                    Interlocked.Increment(ref _done);
                }
            return (songs, present, null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            string what = e is HttpRequestException or TaskCanceledException
                ? $"ProPresenter didn't answer at {where}. Check that it's open, its network API is on (Preferences, Network) and the address and port are right."
                : $"ProPresenter at {where} sent something unexpected ({e.Message}).";
            return (null, present, what + (_done > 0 ? $" It stopped after {_done} of {_total} songs, so nothing was changed." : " Nothing was changed."));
        }
    }

    /// <summary>Writes the read: new and changed songs, and songs no longer read marked removed. A problem leaves the rows alone.</summary>
    async Task<string?> SaveAsync(DeskDbContext db, SongSettings settings, List<Read> read, HashSet<string> present, bool force, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<Song> rows = await db.Songs.ToListAsync(ct);
        var byKey = rows.ToDictionary(r => (r.Library, r.Uuid));
        var seen = read.Select(r => (r.Library, r.Uuid)).ToHashSet();

        // Gone from a library that's still chosen, whether ProPresenter still lists it or not: counted against the limit. A
        // library ProPresenter stops listing (restarted with another library folder, its libraries renamed or moved, a fresh
        // install) mustn't empty the song library. Only unticking a library is deliberate, and its songs go without asking.
        HashSet<string> chosen = [.. settings.Libraries];
        List<Song> gone = rows.Where(r => r.RemovedAt is null && !seen.Contains((r.Library, r.Uuid))).ToList();
        int live = rows.Count(r => r.RemovedAt is null && chosen.Contains(r.Library));
        int goneFromChosen = gone.Count(r => chosen.Contains(r.Library));
        _waiting = !force && goneFromChosen > RemovalFloor && goneFromChosen > live * RemovalLimit;
        if (_waiting)
        {
            List<string> missing = rows.Where(r => r.RemovedAt is null && chosen.Contains(r.Library) && !present.Contains(r.Library))
                .Select(r => r.Library).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList();
            string why = missing.Count > 0
                ? $"ProPresenter no longer lists {Names.List(missing)}. If it was renamed or moved, tick it again under its new name; "
                    + "if it really was removed in ProPresenter, confirm below."
                : "If they really were removed in ProPresenter, confirm below. Otherwise check ProPresenter has the right libraries open.";
            return $"This copy would remove {goneFromChosen} of the {live} songs in the chosen libraries, so it wasn't saved. " + why;
        }

        int added = 0, changed = 0;
        foreach (Read r in read)
        {
            string content = JsonSerializer.Serialize(r.Content);
            string hash = Hash(r.Name, r.Library, content);
            if (byKey.TryGetValue((r.Library, r.Uuid), out Song? row))
            {
                row.LibraryUuid = r.LibraryUuid;   // today's; not part of the song
                if (row.Hash != hash)
                {
                    (row.Name, row.Library, row.Content, row.Hash, row.UpdatedAt) = (r.Name, r.Library, content, hash, now);
                    changed++;
                }
                if (row.RemovedAt is not null)
                {
                    row.RemovedAt = null;
                    added++;
                }
            }
            else
            {
                db.Songs.Add(new Song
                {
                    Id = Guid.NewGuid(), Uuid = r.Uuid, Name = r.Name, Library = r.Library, LibraryUuid = r.LibraryUuid,
                    Content = content, Hash = hash, UpdatedAt = now,
                });
                added++;
            }
        }
        foreach (Song row in gone)
            row.RemovedAt = now;

        _last = (read.Count, added, changed, gone.Count);
        log.LogInformation("copied {Count} songs from ProPresenter: {Added} added, {Changed} changed, {Removed} removed",
            read.Count, added, changed, gone.Count);
        return null;
    }

    /// <summary>The presentation's own name: a library item's can carry an arrangement ("10,000 Reasons - [ Default ]").</summary>
    static string Name(ProPresenterApi.Presentation p, ProPresenterApi.Item item) =>
        (string.IsNullOrWhiteSpace(p.Id?.Name) ? item.Name : p.Id.Name).Trim();

    public static SongContent ToContent(ProPresenterApi.Presentation p)
    {
        string own = p.Id?.Uuid ?? "";
        List<SongGroupView> groups = (p.Groups ?? [])
            .Select(g => new SongGroupView(g.Uuid, (g.Name ?? "").Trim(), Hex(g.Color),
                // A disabled slide isn't shown in a service; a blank one has no words.
                (g.Slides ?? []).Where(s => s.Enabled != false).Select(s => Tidy(s.Text)).Where(s => s.Length > 0).ToList()))
            .ToList();
        // ProPresenter 22's "Master" is its made-up "every group once", carrying the presentation's own uuid.
        List<SongArrangementView> arrangements = (p.Arrangements ?? [])
            .Where(a => a.Id.Uuid != own)
            .Select(a => new SongArrangementView(a.Id.Uuid, a.Id.Name.Trim(), a.Groups ?? []))
            .ToList();
        string? current = arrangements.Any(a => a.Uuid == p.CurrentArrangement) ? p.CurrentArrangement : null;
        return new SongContent(groups, arrangements, current);
    }

    /// <summary>A slide's words with its lines' trailing spaces and blank lines at either end gone; line breaks kept.</summary>
    static string Tidy(string? text) =>
        string.Join('\n', (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd())).Trim('\n', ' ');

    static string? Hex(ProPresenterApi.Colour? c) => c is null ? null : $"#{Channel(c.Red):x2}{Channel(c.Green):x2}{Channel(c.Blue):x2}";

    static int Channel(double v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 255, MidpointRounding.AwayFromZero);

    static string Hash(string name, string library, string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{name}\n{library}\n{content}")));
}
