using System.Text.Json;
using System.Text.RegularExpressions;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Songs;

/// <summary>
/// The song library's API: reading needs <see cref="Permissions.SongsRead"/>; where ProPresenter is, which libraries are
/// copied and copying again now need <see cref="Permissions.SongsManage"/>. See docs/songs.md.
/// </summary>
public static partial class SongEndpoints
{
    public static void AddSongs(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpClient<IProPresenter, ProPresenterApi>(c => c.Timeout = TimeSpan.FromSeconds(15));
        builder.Services.AddSingleton<SongLibrary>();
        builder.Services.AddSingleton<SongCopy>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SongCopy>());
    }

    public static void MapSongs(this WebApplication app)
    {
        RouteGroupBuilder read = app.MapGroup("/api/songs").RequireAuthorization(Permissions.Policy(Permissions.SongsRead));
        RouteGroupBuilder manage = app.MapGroup("/api/songs").RequireAuthorization(Permissions.Policy(Permissions.SongsManage));

        read.MapGet("", async (string? q, SongLibrary library, DeskDbContext db, CancellationToken ct) =>
        {
            if (q is { Length: > 200 })
                q = q[..200];
            (List<SongSummary> songs, List<string> libraries, int total) = await library.SearchAsync(q, ct);
            DateTimeOffset? copiedAt = await db.SongSettings.AsNoTracking().Select(s => s.CopiedAt).FirstOrDefaultAsync(ct);
            return new SongListView(songs, libraries, total, copiedAt);
        });

        read.MapGet("/{id:guid}", async (Guid id, DeskDbContext db, CancellationToken ct) =>
            await db.Songs.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is { } song
                ? Results.Ok(View(song))
                : Results.Json(new Problem("That song isn't in the song library."), statusCode: StatusCodes.Status404NotFound));

        manage.MapGet("/settings", async (DeskDbContext db, IProPresenter proPresenter, SongCopy copy, CancellationToken ct) =>
            await SettingsAsync(db, proPresenter, copy, ct));

        manage.MapPost("/settings", async (SongSettingsRequest request, DeskDbContext db, IProPresenter proPresenter, SongCopy copy,
            CancellationToken ct) =>
        {
            string host = request.Host.Trim();
            if (!HostPattern().IsMatch(host))
                return Results.Json(new Problem("Give ProPresenter's address as an IP address or a name, such as 192.168.3.221, without http:// or a port."),
                    statusCode: StatusCodes.Status400BadRequest);
            if (request.Port is < 1 or > 65535)
                return Results.Json(new Problem("The port is a number from 1 to 65535: ProPresenter shows it in Preferences, Network."),
                    statusCode: StatusCodes.Status400BadRequest);
            if (request.Libraries.Count > 200 || request.Libraries.Any(l => l.Length is 0 or > 100))
                return Results.Json(new Problem("Those aren't ProPresenter libraries."), statusCode: StatusCodes.Status400BadRequest);

            SongSettings settings = await db.SongSettings.FindAsync([SongSettings.Only], ct) ?? db.SongSettings.Add(new SongSettings()).Entity;
            List<string> libraries = request.Libraries.Distinct().Order(StringComparer.Ordinal).ToList();
            bool changed = settings.Host != host || settings.Port != request.Port || !settings.Libraries.Order(StringComparer.Ordinal).SequenceEqual(libraries);
            (settings.Host, settings.Port, settings.Libraries) = (host, request.Port, libraries);
            await db.SaveChangesAsync(ct);
            if (changed)
                copy.Kick();
            return Results.Ok(await SettingsAsync(db, proPresenter, copy, ct));
        });

        // Copy again now. force: save it even if it removes most of a library's songs (after the copy said it would).
        manage.MapPost("/copy", (SongCopyRequest request, SongCopy copy) =>
        {
            copy.Kick(request.Force);
            return Results.Accepted();
        });

        manage.MapGet("/status", async (DeskDbContext db, SongCopy copy, CancellationToken ct) =>
            copy.Status(await db.SongSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new SongSettings()));
    }

    static SongView View(Song song)
    {
        SongContent content = JsonSerializer.Deserialize<SongContent>(song.Content)!;
        return new SongView(song.Id, song.Name, song.Library, content.Groups, content.Arrangements, content.DefaultArrangement,
            song.UpdatedAt, song.RemovedAt is not null);
    }

    /// <summary>The settings, with ProPresenter's libraries as it lists them now: asked with a short wait, so a closed ProPresenter doesn't hold the page.</summary>
    static async Task<SongSettingsView> SettingsAsync(DeskDbContext db, IProPresenter proPresenter, SongCopy copy, CancellationToken ct)
    {
        SongSettings settings = await db.SongSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new SongSettings();
        Dictionary<string, int> counts = await db.Songs.AsNoTracking().Where(s => s.RemovedAt == null)
            .GroupBy(s => s.LibraryUuid).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        Dictionary<string, string> copiedNames = await db.Songs.AsNoTracking()
            .GroupBy(s => s.LibraryUuid).Select(g => new { g.Key, Name = g.Max(s => s.Library) }).ToDictionaryAsync(x => x.Key, x => x.Name ?? "", ct);

        string? version = null;
        List<SongLibraryView>? libraries = null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            version = await proPresenter.VersionAsync(settings.Host, settings.Port, wait.Token);
            libraries = (await proPresenter.LibrariesAsync(settings.Host, settings.Port, wait.Token))
                .DistinctBy(l => l.Uuid)
                .Select(l => new SongLibraryView(l.Uuid, l.Name, counts.GetValueOrDefault(l.Uuid)))
                .ToList();
            // Chosen, but no longer in ProPresenter: shown so it can be unticked, named as it was when last copied.
            libraries.AddRange(settings.Libraries.Where(u => libraries.All(l => l.Uuid != u))
                .Select(u => new SongLibraryView(u, copiedNames.GetValueOrDefault(u, "A library no longer in ProPresenter"), counts.GetValueOrDefault(u), Missing: true)));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Not answering: the page says so, and shows the chosen libraries by the names they were copied under.
            libraries = null;
        }
        if (libraries is null)
            version = null;

        return new SongSettingsView(settings.Host, settings.Port, version, libraries ?? settings.Libraries
                .Select(u => new SongLibraryView(u, copiedNames.GetValueOrDefault(u, "A library not copied yet"), counts.GetValueOrDefault(u)))
                .ToList(),
            settings.Libraries, copy.Status(settings));
    }

    /// <summary>An IPv4 address or a host name: letters, digits, dots and hyphens. No scheme, path or port.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$")]
    private static partial Regex HostPattern();
}
