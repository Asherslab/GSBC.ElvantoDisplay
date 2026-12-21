using System.Diagnostics;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Spectrum;

/// <summary>
/// The RF Explorer's live spectrum (docs/spectrum.md): watching needs <see cref="Permissions.SpectrumView"/>, changing the range
/// it sweeps <see cref="Permissions.SpectrumTune"/>.
///
///   GET  /api/spectrum         its <see cref="SpectrumStatus"/>
///   GET  /api/spectrum/stream  server-sent events: a "status" event (the status's JSON) and a "channels" event (the mics'
///                              channels) on connecting and whenever either changes, and a data line for each sweep, at most
///                              10 a second: its readings' bytes in base64, each the reading in half-dB below 0 dBm, for the
///                              range in the last status. A ping comment every 15 s.
///   GET  /api/spectrum/channels  the mics' channels, by frequency
///   POST /api/spectrum/range   <see cref="SpectrumTuneRequest"/>: the new status, or a <see cref="Problem"/>
///   POST /api/spectrum/channels, PUT and DELETE /api/spectrum/channels/{id}   add, change and remove a mic's channel
///                              (<see cref="MicChannelRequest"/>), with the tune permission: everyone watching sees them
/// </summary>
public static class SpectrumEndpoints
{
    static readonly TimeSpan Fastest = TimeSpan.FromMilliseconds(100);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void AddSpectrum(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<RfExplorer>();
        builder.Services.AddSingleton<ChannelsChanged>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RfExplorer>());
    }

    public static void MapSpectrum(this WebApplication app)
    {
        RouteGroupBuilder view = app.MapGroup("/api/spectrum").RequireAuthorization(Permissions.Policy(Permissions.SpectrumView));
        RouteGroupBuilder tune = app.MapGroup("/api/spectrum").RequireAuthorization(Permissions.Policy(Permissions.SpectrumTune));

        view.MapGet("", (RfExplorer rf) => rf.Now.Status);

        view.MapGet("/channels", (DeskDbContext db, CancellationToken ct) => ChannelsAsync(db, ct));

        view.MapGet("/stream", async (HttpContext http, RfExplorer rf, ChannelsChanged channelsChanged, DeskDbContext db) =>
        {
            var ct = http.RequestAborted;
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            int status = -1, channels = -1;
            long sweep = -1;
            var sinceWrite = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested)
            {
                var next = rf.Next;   // before reading, so a change in between still wakes us
                var nextChannels = channelsChanged.Next;
                var now = rf.Now;
                int channelsNow = channelsChanged.Version;
                string text = "";
                if (now.StatusVersion != status)
                    text += $"event: status\ndata: {JsonSerializer.Serialize(now.Status, Json)}\n\n";
                if (channelsNow != channels)
                {
                    try
                    {
                        text += $"event: channels\ndata: {JsonSerializer.Serialize(await ChannelsAsync(db, ct), Json)}\n\n";
                    }
                    catch (OperationCanceledException) { break; }
                    channels = channelsNow;
                }
                if (now.SweepNumber != sweep && now.Sweep is { } readings)
                    text += $"data: {Convert.ToBase64String(readings)}\n\n";
                if (text.Length == 0 && sinceWrite.Elapsed >= TimeSpan.FromSeconds(15))
                    text = ": ping\n\n";
                (status, sweep) = (now.StatusVersion, now.SweepNumber);
                try
                {
                    if (text.Length > 0)
                    {
                        await http.Response.WriteAsync(text, ct);
                        await http.Response.Body.FlushAsync(ct);
                        sinceWrite.Restart();
                        await Task.Delay(Fastest, ct);   // sweeps come ~8 a second: never more than 10 to a browser
                    }
                    await Task.WhenAny(next, nextChannels, Task.Delay(TimeSpan.FromSeconds(15), ct));
                }
                catch (Exception e) when (e is OperationCanceledException or IOException) { break; }
            }
        });

        tune.MapPost("/range", async (SpectrumTuneRequest request, RfExplorer rf, CancellationToken ct) =>
        {
            (SpectrumRange? range, string? problem) = await rf.TuneAsync(request.StartKHz, request.StopKHz, ct);
            return range is null
                ? Results.Json(new Problem(problem!), statusCode: StatusCodes.Status409Conflict)
                : Results.Ok(rf.Now.Status);
        });

        tune.MapPost("/channels", async (MicChannelRequest request, DeskDbContext db, ChannelsChanged changed, CancellationToken ct) =>
        {
            if (Check(request) is { } problem) return problem;
            db.MicChannels.Add(new MicChannel { Id = Guid.CreateVersion7(), Name = request.Name.Trim(), FrequencyKHz = request.FrequencyKHz });
            await db.SaveChangesAsync(ct);
            changed.Signal();
            return Results.Ok(await ChannelsAsync(db, ct));
        });

        tune.MapPut("/channels/{id:guid}", async (Guid id, MicChannelRequest request, DeskDbContext db, ChannelsChanged changed, CancellationToken ct) =>
        {
            if (Check(request) is { } problem) return problem;
            if (await db.MicChannels.FindAsync([id], ct) is not { } channel)
                return Results.Json(new Problem("That channel has been removed."), statusCode: StatusCodes.Status404NotFound);
            (channel.Name, channel.FrequencyKHz) = (request.Name.Trim(), request.FrequencyKHz);
            await db.SaveChangesAsync(ct);
            changed.Signal();
            return Results.Ok(await ChannelsAsync(db, ct));
        });

        tune.MapDelete("/channels/{id:guid}", async (Guid id, DeskDbContext db, ChannelsChanged changed, CancellationToken ct) =>
        {
            await db.MicChannels.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
            changed.Signal();
            return Results.Ok(await ChannelsAsync(db, ct));
        });
    }

    static Task<List<MicChannelView>> ChannelsAsync(DeskDbContext db, CancellationToken ct) =>
        db.MicChannels.AsNoTracking().OrderBy(c => c.FrequencyKHz).ThenBy(c => c.Name)
            .Select(c => new MicChannelView(c.Id, c.Name, c.FrequencyKHz)).ToListAsync(ct);

    static IResult? Check(MicChannelRequest request)
    {
        if (request.Name.Trim() is not { Length: > 0 and <= 60 })
            return Results.Json(new Problem("Give the channel a name of up to 60 characters, such as \"Pastor lapel\"."), statusCode: StatusCodes.Status400BadRequest);
        // Every RF Explorer model sweeps within 15 MHz to 6.1 GHz.
        if (request.FrequencyKHz is < 15_000 or > 6_100_000)
            return Results.Json(new Problem("Give the frequency in MHz as the mic's receiver shows it, such as 606.500."), statusCode: StatusCodes.Status400BadRequest);
        return null;
    }

    /// <summary>The mics' channels changed: each open stream sends them again.</summary>
    public sealed class ChannelsChanged
    {
        int _version;
        TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Version => Volatile.Read(ref _version);

        public Task Next => Volatile.Read(ref _next).Task;

        public void Signal()
        {
            Interlocked.Increment(ref _version);
            Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }
}
