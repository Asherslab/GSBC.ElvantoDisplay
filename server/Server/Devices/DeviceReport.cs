using System.Text.Json.Serialization;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Devices;

/// <summary>
/// A screen's report about itself, for the fleet page (docs/desk.md, "Fleet"): <c>POST /device/state</c>, sent when its
/// event stream connects and every few minutes after. Only an approved screen's token is answered. The screen says what
/// it knows (firmware, update channel, WiFi and its access point, failed run sheet fetches, uptime, why it last restarted, its card, its memory); the path (LAN or
/// tunnel) is what the server saw, not what the screen claims.
/// </summary>
public static class DeviceReport
{
    static readonly string[] Resets = ["power-on", "software", "panic", "watchdog", "brownout", "external", "other"];
    static readonly string[] Cards = ["ok", "failing", "none"];
    static readonly string[] Channels = ["stable", "beta", "off"];

    public static void MapDeviceReport(this WebApplication app)
    {
        app.MapPost("/device/state", async (StateReport report, HttpContext http, DeskDbContext db, FleetSignal signal) =>
        {
            if (DeviceAuthentication.DeviceId(http.User) is not { } id || await db.Devices.FindAsync(id) is not { } device)
                return Results.Unauthorized();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            device.State = new ScreenState
            {
                At = now,
                // Cloudflare sets CF-Connecting-IP on everything it forwards; a request without it came over the LAN.
                Path = http.Request.Headers.ContainsKey("CF-Connecting-IP") ? "tunnel" : "lan",
                Channel = OneOf(report.Channel, Channels),
                Rssi = report.Rssi is int r and >= -127 and <= 0 ? r : null,
                Ssid = Clip(report.Ssid, 32),
                Bssid = Clip(report.Bssid, 17),
                WifiChannel = report.WifiCh is int ch and >= 1 and <= 196 ? ch : null,
                FetchFails = NonNegative(report.FetchFails),
                FetchErr = Clip(report.FetchErr, 60),
                UptimeSec = Math.Max(0, report.Uptime ?? 0),
                Reset = OneOf(report.Reset, Resets) ?? (report.Reset is null ? null : "other"),
                Sd = OneOf(report.Sd, Cards),
                SdGb = report.SdGb is double gb and >= 0 and < 10_000 ? Math.Round(gb, 1) : null,
                Heap = NonNegative(report.Heap),
                HeapLowest = NonNegative(report.HeapLowest),
                HeapLargest = NonNegative(report.HeapLargest),
                Psram = NonNegative(report.Psram),
            };
            if (Clip(report.Firmware, 40) is { Length: > 0 } fw)
                device.Firmware = fw;
            device.LastSeenAt = now;
            await db.SaveChangesAsync();
            signal.Signal();
            return Results.NoContent();
        }).RequireAuthorization(p => p.AddAuthenticationSchemes(DeviceAuthentication.SchemeName).RequireAuthenticatedUser());
    }

    static string? OneOf(string? value, string[] allowed) => value is not null && allowed.Contains(value) ? value : null;

    static string? Clip(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    static int? NonNegative(int? n) => n is >= 0 ? n : null;

    /// <summary>The screen's JSON, snake_case like the rest of its endpoints. Every field is optional.</summary>
    public sealed record StateReport(
        [property: JsonPropertyName("firmware")] string? Firmware,
        [property: JsonPropertyName("channel")] string? Channel,
        [property: JsonPropertyName("rssi")] int? Rssi,
        [property: JsonPropertyName("ssid")] string? Ssid,
        [property: JsonPropertyName("bssid")] string? Bssid,
        [property: JsonPropertyName("wifi_ch")] int? WifiCh,
        [property: JsonPropertyName("fetch_fails")] int? FetchFails,
        [property: JsonPropertyName("fetch_err")] string? FetchErr,
        [property: JsonPropertyName("uptime")] long? Uptime,
        [property: JsonPropertyName("reset")] string? Reset,
        [property: JsonPropertyName("sd")] string? Sd,
        [property: JsonPropertyName("sd_gb")] double? SdGb,
        [property: JsonPropertyName("heap")] int? Heap,
        [property: JsonPropertyName("heap_lowest")] int? HeapLowest,
        [property: JsonPropertyName("heap_largest")] int? HeapLargest,
        [property: JsonPropertyName("psram")] int? Psram);
}
