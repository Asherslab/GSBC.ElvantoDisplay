using System.ComponentModel;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Devices;
using GSBC.ElvantoDisplay.Server.Firmware;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace GSBC.ElvantoDisplay.Server.Mcp;

/// <summary>
/// The MCP endpoint (<c>/mcp</c>, streamable HTTP, stateless): the fleet page's view and buttons, for an app such as Claude
/// Code acting as the person who connected it (Mcp/OAuth.cs). Each tool checks that person's permissions at the call, as
/// the fleet page's API does. Left out on purpose: approving or removing screens, and WiFi (its password would pass through
/// the app).
/// </summary>
public static class McpEndpoint
{
    public static void AddMcpEndpoint(this WebApplicationBuilder builder)
    {
        builder.AddOAuth();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "Production Ministry", Version = "1.0" })
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<FleetTools>()
            .WithTools<ChecklistTools>()
            .WithTools<WikiTools>()
            .WithTools<RosterTools>();
    }

    public static void MapMcpEndpoint(this WebApplication app)
    {
        app.MapOAuth();
        app.MapMcp("/mcp").RequireAuthorization(p => p.AddAuthenticationSchemes(OAuth.SchemeName).RequireAuthenticatedUser());
    }
}

[McpServerToolType]
internal sealed class FleetTools(DeskDbContext db, IHttpContextAccessor http, FleetSignal signal, FirmwareReleases releases,
    RunSheetCache cache, Progress progress, ILogger<FleetTools> log)
{
    [McpServerTool(Name = "list_screens", Title = "List the screens", ReadOnly = true, Idempotent = true)]
    [Description("""
        Every screen in the fleet: name, id, station, whether it is online (heard from in the last 2 minutes), its firmware and
        the version the server wants it on (target), its update channel, its last report (lan or tunnel, WiFi and signal,
        uptime, why it last restarted, SD card, memory) and the last command asked of it with its outcome.
        """)]
    public async Task<object> ListScreens()
    {
        Fleet();
        Dictionary<Guid, string> stations = await db.Stations.ToDictionaryAsync(s => s.Id, s => s.Name);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return (await DeviceFlow.DeviceViews(db, db.Devices.OrderBy(d => d.Name), releases)).Select(d => new
        {
            d.Name, d.Id, Station = d.StationId is { } s ? stations.GetValueOrDefault(s) : null,
            Online = d.LastSeenAt is { } seen && now - seen < TimeSpan.FromMinutes(2), d.LastSeenAt, d.Revoked,
            d.Firmware, d.Target, Behind = d.Target is { } t && d.Firmware != t,
            Channel = d.Channel ?? d.State?.Channel ?? "stable", ChannelSetOnServer = d.Channel is not null,
            Report = d.State, d.LastCommand, d.Mac,
        }).ToList();
    }

    [McpServerTool(Name = "identify_screens", Title = "Identify screens", Idempotent = true)]
    [Description("Shows each screen's name full-screen for 30 seconds (or until tapped), to find it at the desk.")]
    public Task<string> Identify([Description("Screen names or ids, or \"all\".")] string[] screens) =>
        Ask(screens, ScreenCommands.Identify, null);

    [McpServerTool(Name = "restart_screens", Title = "Restart screens", Destructive = true)]
    [Description("Restarts screens. Each is blank for about 20 seconds; avoid it during a service.")]
    public Task<string> Restart([Description("Screen names or ids, or \"all\".")] string[] screens) =>
        Ask(screens, ScreenCommands.Restart, null);

    [McpServerTool(Name = "update_screens", Title = "Update screens now", Destructive = true)]
    [Description("""
        Installs each screen's target version now (see list_screens), even during a service or over a local 999.x build.
        The screen downloads it from the server, checks its SHA-256, installs it and restarts (blank for about 30 seconds).
        A new version that never reaches the server rolls back at the next restart. Screens on channel "off" are not updated.
        """)]
    public Task<string> Update([Description("Screen names or ids, or \"all\".")] string[] screens) =>
        Ask(screens, ScreenCommands.Update, null);

    [McpServerTool(Name = "set_update_channel", Title = "Set screens' update channel", Idempotent = true)]
    [Description("""
        Sets which releases screens install: "stable" (releases from main), "beta" (the newest build of any branch) or "off"
        (never update). Saved on the server and sent to each screen. Screens update to their new target outside services,
        or at once with update_screens.
        """)]
    public Task<string> SetChannel(
        [Description("Screen names or ids, or \"all\".")] string[] screens,
        [Description("stable, beta or off.")] string channel) =>
        Ask(screens, ScreenCommands.Channel, channel);

    [McpServerTool(Name = "server_version", Title = "Server version", ReadOnly = true, Idempotent = true)]
    [Description("""
        Which build of the server is running, to confirm a deploy: the commit it was built from (null if the build had none),
        when this copy started, the newest database migration applied, and the newest stable and beta firmware it offers
        screens. Anyone signed in may ask.
        """)]
    public async Task<object> ServerVersion()
    {
        string informational = typeof(FleetTools).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "";
        string? commit = informational.Split('+') is [_, { Length: > 0 } sha] ? sha : null;
        string? migration = (await db.Database.GetAppliedMigrationsAsync()).LastOrDefault();
        FirmwareView firmware = FirmwareEndpoints.View(releases, cache, progress);
        return new { commit, started = new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()), migration, firmware = new { stable = firmware.Stable, beta = firmware.Beta } };
    }

    [McpServerTool(Name = "firmware", Title = "Firmware releases", ReadOnly = true, Idempotent = true)]
    [Description("""
        The releases the server knows: the latest stable and beta, any version the whole fleet is held on, each release
        (ready: the server has its file and checked it), when GitHub was last checked and any problem, and whether a
        service is on now (screens don't update themselves then).
        """)]
    public FirmwareView Firmware()
    {
        Fleet();
        return FirmwareEndpoints.View(releases, cache, progress);
    }

    [McpServerTool(Name = "check_for_releases", Title = "Check GitHub for releases", Idempotent = true)]
    [Description("Reads GitHub's releases now rather than at the next hourly check. Call firmware after a few seconds to see the outcome.")]
    public string CheckForReleases()
    {
        Fleet();
        releases.Wake();
        return "Checking GitHub now.";
    }

    [McpServerTool(Name = "hold_firmware", Title = "Hold every screen on a version", Destructive = true)]
    [Description("""
        Puts every screen (bar those on channel "off") on one version, whatever their channels, until released. Leave version
        empty to release the hold, so each screen follows its channel again.
        """)]
    public async Task<string> Hold([Description("A version from firmware, such as 1.0.12, or empty to release the hold.")] string? version)
    {
        Fleet();
        if (await FirmwareEndpoints.HoldAsync(db, releases, version, CancellationToken.None) is { } problem)
            throw new McpException(problem);
        log.LogInformation("fleet {Hold} by {Person} (MCP)", string.IsNullOrWhiteSpace(version) ? "released from its hold" : $"held on {version}",
            http.HttpContext?.User.Identity?.Name);
        return string.IsNullOrWhiteSpace(version) ? "Released: each screen follows its channel." : $"Every screen is held on {version.Trim()}.";
    }

    async Task<string> Ask(string[] screens, string kind, string? arg)
    {
        Fleet();
        List<Device> fleet = await db.Devices.Where(d => d.RevokedAt == null).ToListAsync();
        List<Guid> ids = [];
        List<string> unknown = [];
        if (screens is ["all"] or ["All"])
            ids.AddRange(fleet.Select(d => d.Id));
        else
            foreach (string s in screens)
                if (fleet.FirstOrDefault(d => d.Id.ToString() == s.Trim() || string.Equals(d.Name, s.Trim(), StringComparison.OrdinalIgnoreCase)) is { } d)
                    ids.Add(d.Id);
                else
                    unknown.Add(s);
        if (unknown.Count > 0)
            throw new McpException($"No screen in the fleet is called {string.Join(", ", unknown)}. list_screens shows their names.");
        DeviceCommands.Asked asked = await DeviceCommands.AskAsync(db, signal, log, ids, kind, arg, http.HttpContext!.User);
        if (asked.Problem is { } problem)
            throw new McpException(problem);
        return $"Asked of {string.Join(", ", asked.Screens)}. Each acknowledges with its outcome when it gets it (usually within seconds if online); "
            + $"list_screens shows it as lastCommand. Unacknowledged commands are sent again each minute and expire after {DeviceCommands.Lifetime.TotalMinutes:0} minutes.";
    }

    void Fleet()
    {
        if (http.HttpContext?.User.HasClaim(Permissions.ClaimType, Permissions.Fleet) != true)
            throw new McpException("This needs the fleet permission, which the person who connected this app doesn't have.");
    }
}
