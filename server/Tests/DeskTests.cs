using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;

namespace GSBC.ElvantoDisplay.Tests;

public sealed class DeskTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    static readonly string[] Fleet = [Permissions.Fleet];

    // --- Without a session ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Signed_out_me_is_signed_out_and_never_cached()
    {
        HttpResponseMessage r = await desk.Client().GetAsync("/api/account/me");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.False((await r.JsonAsync<Me>()).SignedIn);
        Assert.True(r.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData("/api/fleet", HttpStatusCode.Unauthorized)]
    [InlineData("/api/people", HttpStatusCode.Unauthorized)]
    [InlineData("/api/live", HttpStatusCode.Unauthorized)]
    [InlineData("/api/nope", HttpStatusCode.NotFound)]
    [InlineData("/device/nope", HttpStatusCode.NotFound)]
    [InlineData("/device/me", HttpStatusCode.Unauthorized)]
    [InlineData("/device/codes", HttpStatusCode.Unauthorized)]
    public async Task Api_answers_without_the_page(string path, HttpStatusCode expected)
    {
        HttpResponseMessage r = await desk.Client().GetAsync(path);
        Assert.Equal(expected, r.StatusCode);
        Assert.NotEqual("text/html", r.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_page_address_serves_the_web_ui_uncached()
    {
        HttpResponseMessage r = await desk.Client().GetAsync("/fleet");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/html", r.Content.Headers.ContentType?.MediaType);
        Assert.True(r.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task The_codes_are_never_given_to_the_lan_without_a_token()
    {
        // REQUIRE_DEVICE_AUTH is off in tests, so the screens' endpoints answer this LAN request; the codes must not.
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await desk.Client().GetAsync("/progress")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await desk.Client().GetAsync("/device/codes")).StatusCode);
    }

    [Theory]
    [InlineData("/display")]
    [InlineData("/roster")]
    [InlineData("/print.pdf")]
    public async Task The_screens_endpoints_never_answer_the_internet_without_a_token(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("CF-Connecting-IP", "203.0.113.7");
        Assert.Equal(HttpStatusCode.Unauthorized, (await desk.Client().SendAsync(request)).StatusCode);
    }

    // --- Cross-site requests -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_post_from_another_site_is_refused()
    {
        HttpClient client = desk.Client();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/account/sign-in/options") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_post_with_the_session_but_no_origin_is_refused()
    {
        HttpClient client = await desk.SignedInAsync(Fleet);
        HttpResponseMessage r = await client.PostAsJsonAsync("/api/fleet/deny", new UserCodeRequest("BCDFBCDF"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task A_person_without_the_permission_is_forbidden()
    {
        HttpClient client = await desk.SignedInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/fleet")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/live")).StatusCode);
    }

    // --- A screen's enrolment ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_screen_enrols_collects_its_token_once_and_is_revoked()
    {
        HttpClient screen = desk.Client();
        JsonElement code = await Enrol(screen, "aa:bb:cc:00:00:01");
        string deviceCode = code.GetProperty("device_code").GetString()!;
        string userCode = code.GetProperty("user_code").GetString()!;
        Assert.Matches("^[B-Z]{4}-[B-Z]{4}$", userCode);
        Assert.Equal($"{DeskFactory.PublicUrl}/approve?code={userCode}", code.GetProperty("verification_uri_complete").GetString());

        Assert.Equal("authorization_pending", await Poll(screen, deviceCode));
        Assert.Equal("slow_down", await Poll(screen, deviceCode));

        HttpClient admin = await desk.SignedInAsync(Fleet);
        PendingDeviceView pending = await (await admin.GetAsync($"/api/fleet/pending/{userCode.ToLowerInvariant()}")).JsonAsync<PendingDeviceView>();
        Assert.Equal("AA:BB:CC:00:00:01", pending.Mac);
        Assert.Null(pending.Known);

        Guid mixer = new("2f1c0b8e-6a4d-4c7e-9b1a-000000000002");
        DeviceView device = await (await Post(admin, "/api/fleet/approve", new ApproveDeviceRequest(userCode, "Mixer screen", mixer))).JsonAsync<DeviceView>();
        Assert.Equal(mixer, device.StationId);

        JsonElement token = await (await screen.PostAsJsonAsync("/device/token", new { device_code = deviceCode })).JsonAsync<JsonElement>();
        string access = token.GetProperty("access_token").GetString()!;
        Assert.Equal("Mixer", token.GetProperty("station").GetString());
        Assert.Equal("invalid_grant", await Poll(screen, deviceCode));   // once only

        Assert.Equal(HttpStatusCode.OK, (await Me(access)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me("not-a-token")).StatusCode);

        // A device token is not a person: it can't reach the web UI's API.
        var asScreen = new HttpRequestMessage(HttpMethod.Get, "/api/fleet");
        asScreen.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        Assert.NotEqual(HttpStatusCode.OK, (await desk.Client().SendAsync(asScreen)).StatusCode);

        // Its codes, as salted hashes the screen can check a typed code against.
        var codesRequest = new HttpRequestMessage(HttpMethod.Get, "/device/codes");
        codesRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        JsonElement codes = await (await desk.Client().SendAsync(codesRequest)).JsonAsync<JsonElement>();
        string salt = codes.GetProperty("salt").GetString()!;
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{salt}:{DeskFactory.PrintPin}"))),
            codes.GetProperty("print").GetString());
        Assert.Equal("", codes.GetProperty("dev").GetString());   // DEV_PIN not set

        (await Post(admin, "/api/fleet/revoke", new DeviceIdRequest(device.Id))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(access)).StatusCode);
    }

    [Fact]
    public async Task Approving_a_known_screen_again_kills_its_old_token()
    {
        HttpClient admin = await desk.SignedInAsync(Fleet);
        string first = await EnrolAndApprove(admin, "aa:bb:cc:00:00:02", "Lobby screen");
        string second = await EnrolAndApprove(admin, "aa:bb:cc:00:00:02", "Lobby screen");

        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Me(second)).StatusCode);
        FleetView fleet = await (await admin.GetAsync("/api/fleet")).JsonAsync<FleetView>();
        Assert.Single(fleet.Devices, d => d.Mac == "AA:BB:CC:00:00:02");
    }

    [Fact]
    public async Task A_denied_screen_is_told_so()
    {
        HttpClient screen = desk.Client();
        JsonElement code = await Enrol(screen, "aa:bb:cc:00:00:03");
        HttpClient admin = await desk.SignedInAsync(Fleet);
        (await Post(admin, "/api/fleet/deny", new UserCodeRequest(code.GetProperty("user_code").GetString()!))).EnsureSuccessStatusCode();
        Assert.Equal("access_denied", await Poll(screen, code.GetProperty("device_code").GetString()!));
    }

    [Fact]
    public async Task A_code_that_isnt_a_mac_is_refused()
    {
        HttpResponseMessage r = await desk.Client().PostAsJsonAsync("/device/code", new { mac = "hello", firmware = "1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task A_screen_reports_its_state_to_the_fleet_page()
    {
        HttpClient admin = await desk.SignedInAsync(Fleet);
        string token = await EnrolAndApprove(admin, "aa:bb:cc:00:00:04", "Report screen");

        var report = new
        {
            firmware = "1.5.0-beta.2", channel = "beta", rssi = -63, ssid = "GSBC", uptime = 93784, reset = "brownout",
            sd = "ok", sd_gb = 31.9, heap = 41000, heap_lowest = 12000, heap_largest = 36000, psram = 7_000_000,
        };
        var viaTunnel = new HttpRequestMessage(HttpMethod.Post, "/device/state") { Content = JsonContent.Create(report) };
        viaTunnel.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        viaTunnel.Headers.Add("CF-Connecting-IP", "203.0.113.9");
        Assert.Equal(HttpStatusCode.NoContent, (await desk.Client().SendAsync(viaTunnel)).StatusCode);

        FleetView fleet = await (await admin.GetAsync("/api/fleet")).JsonAsync<FleetView>();
        DeviceView device = Assert.Single(fleet.Devices, d => d.Mac == "AA:BB:CC:00:00:04");
        Assert.Equal("1.5.0-beta.2", device.Firmware);
        ScreenStateView state = device.State!;
        Assert.Equal("tunnel", state.Path);   // what the server saw, not what the screen says
        Assert.Equal(("beta", -63, "GSBC", 93784L, "brownout", "ok", 31.9), (state.Channel, state.Rssi, state.Ssid, state.UptimeSec, state.Reset, state.Sd, state.SdGb));
        Assert.Equal((41000, 12000, 36000), (state.Heap, state.HeapLowest, state.HeapLargest));

        // Without a token, from the LAN or not: no report.
        Assert.Equal(HttpStatusCode.Unauthorized, (await desk.Client().PostAsJsonAsync("/device/state", report)).StatusCode);
    }

    [Fact]
    public async Task A_command_goes_down_the_screens_stream_and_is_acknowledged()
    {
        HttpClient admin = await desk.SignedInAsync(Fleet);
        string token = await EnrolAndApprove(admin, "aa:bb:cc:00:00:05", "Command screen");
        Guid id = (await (await admin.GetAsync("/api/fleet")).JsonAsync<FleetView>()).Devices.Single(d => d.Mac == "AA:BB:CC:00:00:05").Id;

        (await Post(admin, "/api/fleet/command", new CommandRequest([id], ScreenCommands.Channel, "beta"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(admin, "/api/fleet/command", new CommandRequest([id], ScreenCommands.Channel, "nightly"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(admin, "/api/fleet/command", new CommandRequest([id], "format-card", null))).StatusCode);

        // The first line on the stream is the state, carrying the command.
        var events = new HttpRequestMessage(HttpMethod.Get, "/events");
        events.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage stream = await desk.Client().SendAsync(events, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
        string line = (await reader.ReadLineAsync())!;
        Assert.StartsWith("data: ", line);
        JsonElement state = JsonDocument.Parse(line["data: ".Length..]).RootElement;
        Assert.True(state.TryGetProperty("service", out _));   // still the state an older screen reads
        JsonElement command = Assert.Single(state.GetProperty("cmds").EnumerateArray());
        Assert.Equal(("channel", "beta"), (command.GetProperty("cmd").GetString(), command.GetProperty("arg").GetString()));

        DeviceView sent = (await (await admin.GetAsync("/api/fleet")).JsonAsync<FleetView>()).Devices.Single(d => d.Id == id);
        Assert.Equal(("beta", "sent"), (sent.Channel, sent.LastCommand!.Status));

        var ack = new HttpRequestMessage(HttpMethod.Post, "/device/ack")
        {
            Content = JsonContent.Create(new { id = command.GetProperty("id").GetGuid(), ok = true, result = "Updates: beta" }),
        };
        ack.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NoContent, (await desk.Client().SendAsync(ack)).StatusCode);

        DeviceView done = (await (await admin.GetAsync("/api/fleet")).JsonAsync<FleetView>()).Devices.Single(d => d.Id == id);
        Assert.Equal(("done", "Updates: beta"), (done.LastCommand!.Status, done.LastCommand.Result));

        // Another screen can't acknowledge it.
        string other = await EnrolAndApprove(admin, "aa:bb:cc:00:00:06", "Other screen");
        var foreign = new HttpRequestMessage(HttpMethod.Post, "/device/ack") { Content = JsonContent.Create(new { id = done.LastCommand.Id, ok = false }) };
        foreign.Headers.Authorization = new AuthenticationHeaderValue("Bearer", other);
        Assert.Equal(HttpStatusCode.NotFound, (await desk.Client().SendAsync(foreign)).StatusCode);
    }

    // --- Helpers ---------------------------------------------------------------------------------------------------------

    static async Task<JsonElement> Enrol(HttpClient screen, string mac) =>
        await (await screen.PostAsJsonAsync("/device/code", new { mac, firmware = "1.4.2" })).JsonAsync<JsonElement>();

    static async Task<string> Poll(HttpClient screen, string deviceCode)
    {
        JsonElement r = await (await screen.PostAsJsonAsync("/device/token", new { device_code = deviceCode })).JsonAsync<JsonElement>();
        return r.GetProperty("error").GetString()!;
    }

    async Task<string> EnrolAndApprove(HttpClient admin, string mac, string name)
    {
        HttpClient screen = desk.Client();
        JsonElement code = await Enrol(screen, mac);
        (await Post(admin, "/api/fleet/approve", new ApproveDeviceRequest(code.GetProperty("user_code").GetString()!, name, null))).EnsureSuccessStatusCode();
        JsonElement token = await (await screen.PostAsJsonAsync("/device/token", new { device_code = code.GetProperty("device_code").GetString() })).JsonAsync<JsonElement>();
        return token.GetProperty("access_token").GetString()!;
    }

    // The web UI's writes carry the page's Origin; the server refuses a session-bearing write without it.
    static Task<HttpResponseMessage> Post(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }

    Task<HttpResponseMessage> Me(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/device/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return desk.Client().SendAsync(request);
    }
}
