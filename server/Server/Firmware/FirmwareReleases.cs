using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Devices;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Firmware;

/// <summary>A firmware release as GitHub lists it. <c>Sha256</c>: GitHub's digest of the asset, when it gives one.</summary>
public sealed record Release(string Version, bool Prerelease, DateTimeOffset PublishedAt, string AssetUrl, long Size, string? Sha256);

/// <summary>Where releases come from: GitHub, or a test's own list.</summary>
public interface IReleaseSource
{
    Task<List<Release>> ListAsync(CancellationToken ct);

    Task<byte[]> DownloadAsync(Release release, CancellationToken ct);
}

/// <summary>
/// The repository's releases with a firmware.bin (release.yml makes them). Anonymous, unless <c>GITHUB_TOKEN</c> is set: one
/// list an hour, plus one per webhook, is far inside GitHub's 60 an hour for the church's address.
/// </summary>
public sealed class GitHubReleases(HttpClient http, IConfiguration config) : IReleaseSource
{
    public const string Repository = "Asherslab/GSBC.ElvantoDisplay";
    const long MaxSize = 8 * 1024 * 1024;   // the app partition is 6.5 MB

    public async Task<List<Release>> ListAsync(CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases?per_page=30");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (config["GITHUB_TOKEN"] is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} listing releases");
        List<GitHubRelease> releases = await response.Content.ReadFromJsonAsync<List<GitHubRelease>>(ct) ?? [];
        return [.. releases
            .Where(r => !r.Draft && r.PublishedAt is not null)
            .Select(r => (r, asset: r.Assets.FirstOrDefault(a => a.Name == "firmware.bin")))
            .Where(x => x.asset is not null && x.asset.Size is > 0 and <= MaxSize)
            .Select(x => new Release(x.r.TagName.TrimStart('v'), x.r.Prerelease, x.r.PublishedAt!.Value, x.asset!.Url, x.asset.Size,
                x.asset.Digest is { } d && d.StartsWith("sha256:", StringComparison.Ordinal) ? d["sha256:".Length..].ToLowerInvariant() : null))];
    }

    public async Task<byte[]> DownloadAsync(Release release, CancellationToken ct)
    {
        using HttpResponseMessage response = await http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxSize)
            throw new InvalidOperationException($"{release.Version}'s firmware.bin is too big");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("assets")] List<GitHubAsset> Assets);

    sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("browser_download_url")] string Url,
        [property: JsonPropertyName("digest")] string? Digest);
}

/// <summary>An image the server holds, without its bytes.</summary>
public sealed record ImageInfo(string Version, bool Prerelease, DateTimeOffset PublishedAt, string Sha256, int Size);

/// <summary>What the server offers one screen: an image to install, or why not (<c>Reason</c>).</summary>
public sealed record Offer(ImageInfo? Image, string Reason);

/// <summary>
/// The server decides what each screen runs (docs/desk.md, "Updates"). It reads the releases every hour, or at once when
/// woken (the fleet page's "check now", GitHub's webhook), keeps the images a screen may want in the database, and serves
/// them itself, so a screen talks to one host only and updates work with the internet down. A screen's channel (the fleet
/// page's, else its own) picks the latest stable or the newest beta; a hold puts the whole fleet on one version instead.
/// Nothing is offered during a service unless the update was asked for.
/// </summary>
public sealed class FirmwareReleases(IServiceScopeFactory scopes, IReleaseSource source, FleetSignal signal, ILogger<FirmwareReleases> log)
    : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromHours(1);
    readonly SemaphoreSlim _polling = new(1, 1);
    TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile Snapshot _now = new([], [], null, null, null);

    /// <summary>What the server knows: GitHub's list (as last read), the images it holds, the hold, and the last check.</summary>
    public sealed record Snapshot(IReadOnlyList<Release> Releases, IReadOnlyList<ImageInfo> Images, string? Hold, DateTimeOffset? CheckedAt, string? Problem);

    public Snapshot Now => _now;

    /// <summary>Check GitHub now rather than on the hour.</summary>
    public void Wake() => Interlocked.Exchange(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await ReloadAsync(_now.Releases, _now.CheckedAt, _now.Problem, ct);
        while (!ct.IsCancellationRequested)
        {
            Task woken = Volatile.Read(ref _wake).Task;
            await PollAsync(ct);
            await Task.WhenAny(woken, Task.Delay(Every, ct));
        }
    }

    /// <summary>Reads the releases, fetches any image now wanted, drops the ones no longer wanted.</summary>
    public async Task PollAsync(CancellationToken ct)
    {
        await _polling.WaitAsync(ct);
        try
        {
            List<Release> releases;
            try
            {
                releases = await source.ListAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "couldn't read the firmware releases");
                await ReloadAsync(_now.Releases, _now.CheckedAt, $"Couldn't read the releases from GitHub: {e.Message}", ct);
                return;
            }

            using IServiceScope scope = scopes.CreateScope();
            DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            string? hold = (await db.FleetSettings.FindAsync([FleetSettings.Only], ct))?.HoldVersion;
            HashSet<string> held = [.. await db.FirmwareImages.Select(f => f.Version).ToListAsync(ct)];
            HashSet<string> wanted = [], failed = [];
            string? problem = null;

            // Each channel gets the newest release whose image checks out: one that doesn't is passed over for the one before.
            async Task<bool> HaveAsync(Release r)
            {
                if (held.Contains(r.Version)) return true;
                if (failed.Contains(r.Version)) return false;
                try
                {
                    byte[] bytes = await source.DownloadAsync(r, ct);
                    string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (bytes.Length != r.Size || (r.Sha256 is { } expected && expected != sha))
                        throw new InvalidDataException("the file isn't what GitHub described (size or SHA-256)");
                    db.FirmwareImages.Add(new FirmwareImage
                    {
                        Version = r.Version, Prerelease = r.Prerelease, PublishedAt = r.PublishedAt, Sha256 = sha, Bytes = bytes,
                        FetchedAt = DateTimeOffset.UtcNow,
                    });
                    await db.SaveChangesAsync(ct);
                    held.Add(r.Version);
                    log.LogInformation("firmware {Version} fetched ({Size} bytes, {Sha})", r.Version, bytes.Length, sha);
                    return true;
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogWarning(e, "couldn't fetch firmware {Version}", r.Version);
                    problem ??= $"Couldn't fetch {r.Version}: {e.Message}";
                    failed.Add(r.Version);
                    db.ChangeTracker.Clear();
                    return false;
                }
            }

            foreach (IEnumerable<Release> channel in new[] { releases.Where(r => !r.Prerelease), releases })
                foreach (Release r in channel.OrderByDescending(r => r.PublishedAt).Take(3))
                    if (await HaveAsync(r)) { wanted.Add(r.Version); break; }
            if (hold is not null)
            {
                wanted.Add(hold);   // kept even once GitHub has deleted it
                if (releases.FirstOrDefault(r => r.Version == hold) is { } h)
                    await HaveAsync(h);
            }
            // A deleted release (the workflow keeps five pre-releases) or one superseded goes, unless the fleet is held on it.
            int dropped = await db.FirmwareImages.Where(f => !wanted.Contains(f.Version)).ExecuteDeleteAsync(ct);
            if (dropped > 0)
                log.LogInformation("dropped {Count} firmware images no screen wants any more", dropped);
            await ReloadAsync(releases, DateTimeOffset.UtcNow, problem, ct);
        }
        finally
        {
            _polling.Release();
        }
    }

    /// <summary>Re-reads the hold and the images held, and wakes everything that shows or acts on them.</summary>
    async Task ReloadAsync(IReadOnlyList<Release> releases, DateTimeOffset? checkedAt, string? problem, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
        string? hold = (await db.FleetSettings.AsNoTracking().FirstOrDefaultAsync(ct))?.HoldVersion;
        List<ImageInfo> images = await db.FirmwareImages.AsNoTracking()
            .Select(f => new ImageInfo(f.Version, f.Prerelease, f.PublishedAt, f.Sha256, f.Bytes.Length)).ToListAsync(ct);
        _now = new Snapshot(releases, images, hold, checkedAt, problem);
        signal.Signal();
    }

    /// <summary>Sets or clears the hold, then fetches the held version if need be.</summary>
    public async Task HoldAsync(DeskDbContext db, string? version, CancellationToken ct)
    {
        FleetSettings settings = await db.FleetSettings.FindAsync([FleetSettings.Only], ct) ?? db.FleetSettings.Add(new FleetSettings()).Entity;
        settings.HoldVersion = version;
        await db.SaveChangesAsync(ct);
        await ReloadAsync(_now.Releases, _now.CheckedAt, _now.Problem, ct);
        Wake();
    }

    /// <summary>The release a screen on this channel should run, if the server holds it.</summary>
    public ImageInfo? Target(string channel)
    {
        Snapshot s = _now;
        if (channel == "off") return null;
        if (s.Hold is { } hold) return s.Images.FirstOrDefault(i => i.Version == hold);
        return channel == "beta" ? s.Images.MaxBy(i => i.PublishedAt) : s.Images.Where(i => !i.Prerelease).MaxBy(i => i.PublishedAt);
    }

    /// <summary>
    /// Whether a screen running <paramref name="running"/> should install its target now. Asked for (<paramref name="force"/>)
    /// it goes even during a service, and replaces a local build (flashed as 999.x so that nothing else does).
    /// </summary>
    public Offer Decide(string channel, string? running, bool force, bool live)
    {
        if (channel == "off") return new(null, "Updates are off");
        ImageInfo? target = Target(channel);
        if (target is null)
            return new(null, _now.Hold is { } hold ? $"Held on {hold}, which the server hasn't fetched yet" : "The server has no release yet");
        if (target.Version == running) return new(null, $"Up to date ({running})");
        if (!force && running?.StartsWith("999.", StringComparison.Ordinal) == true) return new(null, "A local build: only an update asked for replaces it");
        if (!force && live) return new(null, "Not during a service");
        return new(target, "");
    }

    /// <summary>A screen's channel: the fleet page's, else the one it reported, else stable.</summary>
    public static string ChannelOf(Device d) => d.Channel ?? d.State?.Channel ?? "stable";

    /// <summary>The version in a screen's User-Agent ("GSBC.ElvantoDisplay/1.2.3"), or null.</summary>
    public static string? RunningVersion(HttpRequest request)
    {
        string agent = request.Headers.UserAgent.ToString();
        int slash = agent.IndexOf("GSBC.ElvantoDisplay/", StringComparison.Ordinal);
        if (slash < 0) return null;
        string v = agent[(slash + "GSBC.ElvantoDisplay/".Length)..].Split(' ')[0];
        return v.Length is > 0 and <= 40 ? v : null;
    }
}

public static class FirmwareEndpoints
{
    public static void AddFirmware(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpClient<IReleaseSource, GitHubReleases>(c =>
        {
            c.Timeout = TimeSpan.FromMinutes(2);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("GSBC.ElvantoDisplay-server");
        });
        builder.Services.AddSingleton<FirmwareReleases>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<FirmwareReleases>());
    }

    /// <summary>The fleet's firmware as the fleet page (and the MCP tools) show it.</summary>
    internal static FirmwareView View(FirmwareReleases releases, RunSheetCache cache, Progress progress)
    {
        FirmwareReleases.Snapshot s = releases.Now;
        HashSet<string> ready = [.. s.Images.Select(i => i.Version)];
        return new FirmwareView(
            s.Releases.Where(r => !r.Prerelease).MaxBy(r => r.PublishedAt)?.Version,
            s.Releases.MaxBy(r => r.PublishedAt)?.Version,
            s.Hold,
            [.. s.Releases.OrderByDescending(r => r.PublishedAt).Select(r => new ReleaseView(r.Version, r.Prerelease, r.PublishedAt, ready.Contains(r.Version)))],
            s.CheckedAt, s.Problem, ServiceWindow.Live(cache.Current, progress, DateTimeOffset.UtcNow));
    }

    /// <summary>Holds every screen on a version (null or blank: each follows its channel again). The problem, or null.</summary>
    public static async Task<string?> HoldAsync(DeskDbContext db, FirmwareReleases releases, string? requested, CancellationToken ct)
    {
        string? version = string.IsNullOrWhiteSpace(requested) ? null : requested.Trim();
        if (version is not null && !releases.Now.Releases.Any(r => r.Version == version) && !releases.Now.Images.Any(i => i.Version == version))
            return "There's no release with that version.";
        await releases.HoldAsync(db, version, ct);
        return null;
    }

    public static void MapFirmware(this WebApplication app)
    {
        // The image itself, named by its SHA-256: the same name is always the same bytes, so it is cached for good (by
        // Cloudflare too). Public, like the GitHub release it came from. Ranges, so a screen resumes a broken download.
        app.MapGet("/firmware/{file}", async (string file, DeskDbContext db, HttpContext http) =>
        {
            string sha = file.EndsWith(".bin", StringComparison.Ordinal) ? file[..^4] : "";
            if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower))
                return Results.NotFound();
            byte[]? bytes = await db.FirmwareImages.Where(f => f.Sha256 == sha).Select(f => f.Bytes).FirstOrDefaultAsync();
            if (bytes is null)
                return Results.NotFound();
            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.File(bytes, "application/octet-stream", enableRangeProcessing: true);
        });

        // A screen asking what to install: {"version", "sha256", "size", "url"}, or {"version": null, "reason"}. force=1 when
        // someone asked for it (the fleet page's "update now", or the developer menu).
        app.MapGet("/device/update", async (bool? force, HttpContext http, DeskDbContext db, FirmwareReleases releases,
            RunSheetCache cache, Progress progress) =>
        {
            if (DeviceAuthentication.DeviceId(http.User) is not { } id || await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id) is not { } device)
                return Results.Unauthorized();
            Offer offer = releases.Decide(FirmwareReleases.ChannelOf(device), FirmwareReleases.RunningVersion(http.Request), force == true,
                ServiceWindow.Live(cache.Current, progress, DateTimeOffset.UtcNow));
            return offer.Image is { } i
                ? Results.Json(new { version = i.Version, sha256 = i.Sha256, size = i.Size, url = $"/firmware/{i.Sha256}.bin" })
                : Results.Json(new { version = (string?)null, reason = offer.Reason });
        }).RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());

        RouteGroupBuilder fleet = app.MapGroup("/api/fleet/firmware").RequireAuthorization(Permissions.Policy(Permissions.Fleet));

        fleet.MapGet("", (FirmwareReleases releases, RunSheetCache cache, Progress progress) => Results.Ok(View(releases, cache, progress)));

        fleet.MapPost("/hold", async (HoldRequest request, DeskDbContext db, FirmwareReleases releases, ILogger<FirmwareReleases> log, HttpContext http) =>
        {
            if (await HoldAsync(db, releases, request.Version, http.RequestAborted) is { } problem)
                return Results.Json(new Problem(problem), statusCode: StatusCodes.Status400BadRequest);
            string? version = string.IsNullOrWhiteSpace(request.Version) ? null : request.Version.Trim();
            log.LogInformation("fleet {Hold} by {Person}", version is null ? "released from its hold" : $"held on {version}", http.User.Identity?.Name);
            return Results.Ok();
        });

        // GitHub's webhook for the repository's release events: it only means "check now". The server then reads the releases
        // from the API as it would on the hour, so nothing in the payload is trusted (bar which event it was), and a forged or
        // replayed call can cause at most a few extra checks. GitHub's list lags a new release by a few seconds, and its file
        // may still be uploading, so a published release is checked for again after 10 s, 30 s, 1, 2 and 5 minutes (each a
        // no-op once it's there). A release is five events (created, prereleased, edited, published, deleted: release.yml
        // replaces the branch's previous one); only publishing and deleting one start a check, to keep within GitHub's 60
        // anonymous requests an hour. 404 until GITHUB_WEBHOOK_SECRET is set.
        app.MapPost("/webhooks/github", async (HttpContext http, IConfiguration config, FirmwareReleases releases, ILogger<FirmwareReleases> log) =>
        {
            if (config["GITHUB_WEBHOOK_SECRET"] is not { Length: > 0 } secret)
                return Results.NotFound();
            using MemoryStream body = new();
            await http.Request.Body.CopyToAsync(body, http.RequestAborted);
            if (body.Length > 1024 * 1024)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            string signature = http.Request.Headers["X-Hub-Signature-256"].ToString();
            byte[] expected = HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret), body.ToArray());
            byte[]? given = signature.StartsWith("sha256=", StringComparison.Ordinal) && signature.Length == 7 + 64
                && signature[7..].All(char.IsAsciiHexDigit) ? Convert.FromHexString(signature[7..]) : null;
            if (given is null || !CryptographicOperations.FixedTimeEquals(expected, given))
            {
                log.LogWarning("a GitHub webhook call with a bad signature");
                return Results.Unauthorized();
            }
            if (http.Request.Headers["X-GitHub-Event"] != "release")
                return Results.NoContent();
            string? action = null;
            try { action = JsonDocument.Parse(body.ToArray()).RootElement.GetProperty("action").GetString(); }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
            if (action is "deleted" or "unpublished")
                releases.Wake();
            else if (action is "published")
            {
                releases.Wake();
                _ = Task.Run(async () =>
                {
                    foreach (int seconds in (int[])[10, 20, 30, 60, 180])   // 10 s, 30 s, 1, 2 and 5 minutes on
                    {
                        await Task.Delay(TimeSpan.FromSeconds(seconds));
                        releases.Wake();
                    }
                });
            }
            return Results.NoContent();
        });

        fleet.MapPost("/check", (FirmwareReleases releases) =>
        {
            releases.Wake();
            return Results.Ok();
        });
    }
}
