using System.Text.Json.Serialization;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Devices;

/// <summary>
/// Remote actions (docs/desk.md, "Fleet"): someone with <see cref="Permissions.Fleet"/> asks something of one or more screens
/// (<c>POST /api/fleet/command</c>); it goes down each screen's event stream (<c>/events</c>, inside the state JSON as
/// <c>cmds</c>, so firmware that predates commands ignores it); the screen acknowledges it (<c>POST /device/ack</c>). A
/// command not acknowledged is sent again each minute and on every reconnect until it expires, <see cref="Lifetime"/> after
/// it was asked for.
/// </summary>
public static class DeviceCommands
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a sent command waits for its acknowledgement before it goes again on the same stream.</summary>
    public static readonly TimeSpan Resend = TimeSpan.FromMinutes(1);

    public static void AddDeviceCommands(this WebApplicationBuilder builder) => builder.Services.AddSingleton<FleetSignal>();

    public static void MapDeviceCommands(this WebApplication app)
    {
        RouteGroupBuilder fleet = app.MapGroup("/api/fleet").RequireAuthorization(Permissions.Policy(Permissions.Fleet));

        fleet.MapPost("/command", async (CommandRequest request, HttpContext http, DeskDbContext db, FleetSignal signal, ILogger<DeviceCommand> log) =>
        {
            if (!ScreenCommands.All.Contains(request.Kind))
                return Results.Json(new Problem("That isn't something a screen can be asked to do."), statusCode: StatusCodes.Status400BadRequest);
            if (request.Kind == ScreenCommands.Channel && !ScreenCommands.Channels.Contains(request.Arg))
                return Results.Json(new Problem("Choose stable, beta or off."), statusCode: StatusCodes.Status400BadRequest);
            List<Device> devices = await db.Devices.Where(d => request.DeviceIds.Contains(d.Id) && d.RevokedAt == null).ToListAsync();
            if (devices.Count == 0)
                return Results.Json(new Problem("None of those screens is in the fleet any more."), statusCode: StatusCodes.Status404NotFound);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<Guid> ids = [.. devices.Select(d => d.Id)];
            // A newer request of the same kind replaces one still waiting (a second channel change wins over the first).
            await db.DeviceCommands.Where(c => ids.Contains(c.DeviceId) && c.Kind == request.Kind && c.DoneAt == null && c.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, now));
            await db.DeviceCommands.Where(c => c.CreatedAt < now.AddDays(-30)).ExecuteDeleteAsync();
            Guid? by = Accounts.Accounts.PersonId(http.User);
            foreach (Device device in devices)
            {
                if (request.Kind == ScreenCommands.Channel)
                    device.Channel = request.Arg;
                db.DeviceCommands.Add(new DeviceCommand
                {
                    Id = Guid.CreateVersion7(), DeviceId = device.Id, Kind = request.Kind, Arg = request.Arg,
                    CreatedAt = now, CreatedBy = by, ExpiresAt = now + Lifetime,
                });
            }
            await db.SaveChangesAsync();
            log.LogInformation("{Kind} {Arg} asked of {Screens} by {Person}", request.Kind, request.Arg,
                string.Join(", ", devices.Select(d => d.Name)), http.User.Identity?.Name);
            signal.Signal();
            return Results.Ok();
        });

        // A `data: changed` line whenever the fleet may have changed (a report, an acknowledgement, a screen coming or going),
        // as /api/live/stream does for the Live page.
        fleet.MapGet("/stream", async (HttpContext http, FleetSignal signal) =>
        {
            var ct = http.RequestAborted;
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            bool changed = true;
            while (!ct.IsCancellationRequested)
            {
                Task next = signal.Next;
                try
                {
                    await http.Response.WriteAsync(changed ? "data: changed\n\n" : ": ping\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }
                catch (Exception e) when (e is OperationCanceledException or IOException) { break; }
                changed = await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(15), ct)) == next;
            }
        });

        app.MapPost("/device/ack", async (Ack ack, HttpContext http, DeskDbContext db, FleetSignal signal, ILogger<DeviceCommand> log) =>
        {
            if (DeviceAuthentication.DeviceId(http.User) is not { } device)
                return Results.Unauthorized();
            if (await db.DeviceCommands.FirstOrDefaultAsync(c => c.Id == ack.Id && c.DeviceId == device) is not { } command)
                return Results.NotFound();
            command.DoneAt = DateTimeOffset.UtcNow;
            command.Ok = ack.Ok;
            command.Result = ack.Result is { Length: > 200 } r ? r[..200] : ack.Result;
            await db.SaveChangesAsync();
            log.LogInformation("{Screen}: {Kind} {Outcome}: {Result}", http.User.Identity?.Name, command.Kind, ack.Ok ? "done" : "failed", command.Result);
            signal.Signal();
            return Results.NoContent();
        }).RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());
    }

    /// <summary>
    /// The commands to send down one screen's stream now: those not yet acknowledged or expired, and not sent on this stream
    /// in the last <see cref="Resend"/>. <paramref name="sentHere"/> is the stream's own record of what it sent when.
    /// </summary>
    public static async Task<List<ScreenCommand>> DueAsync(DeskDbContext db, Guid device, Dictionary<Guid, DateTimeOffset> sentHere, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<DeviceCommand> open = await db.DeviceCommands.AsNoTracking()
            .Where(c => c.DeviceId == device && c.DoneAt == null && c.ExpiresAt > now)
            .OrderBy(c => c.CreatedAt).ToListAsync(ct);
        List<DeviceCommand> due = [.. open.Where(c => !sentHere.TryGetValue(c.Id, out DateTimeOffset at) || now - at >= Resend)];
        if (due.Count == 0)
            return [];
        List<Guid> ids = [.. due.Select(c => c.Id)];
        await db.DeviceCommands.Where(c => ids.Contains(c.Id)).ExecuteUpdateAsync(s => s.SetProperty(c => c.SentAt, now), ct);
        foreach (DeviceCommand c in due)
            sentHere[c.Id] = now;
        return [.. due.Select(c => new ScreenCommand(c.Kind, c.Id, c.Arg))];
    }

    /// <summary>The latest command asked of each screen, as the fleet page shows it.</summary>
    public static async Task<Dictionary<Guid, CommandView>> LatestAsync(DeskDbContext db, IReadOnlyDictionary<Guid, string> people)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<DeviceCommand> recent = await db.DeviceCommands.AsNoTracking().Where(c => c.CreatedAt > now.AddDays(-7)).ToListAsync();
        return recent.GroupBy(c => c.DeviceId).ToDictionary(g => g.Key, g =>
        {
            DeviceCommand c = g.MaxBy(x => x.CreatedAt)!;
            string status = c.DoneAt is not null ? (c.Ok == true ? "done" : "failed")
                : c.ExpiresAt <= now ? "expired"
                : c.SentAt is not null ? "sent" : "waiting";
            return new CommandView(c.Id, c.Kind, c.Arg, c.CreatedAt,
                c.CreatedBy is { } by && people.TryGetValue(by, out string? who) ? who : null, status, c.Result, c.DoneAt);
        });
    }

    /// <summary>A command as the screen reads it.</summary>
    public sealed record ScreenCommand(
        [property: JsonPropertyName("cmd")] string Kind,
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("arg")] string? Arg);

    public sealed record Ack(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] string? Result);
}

/// <summary>Wakes whatever waits on the fleet (the screens' event streams for their commands, the fleet page) when it changes.</summary>
public sealed class FleetSignal
{
    TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Next => Volatile.Read(ref _next).Task;

    public void Signal() =>
        Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
