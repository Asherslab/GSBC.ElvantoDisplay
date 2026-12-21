using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server;
using GSBC.ElvantoDisplay.Server.Rosters;
using GSBC.ElvantoDisplay.Server.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>The MCP endpoint and its OAuth sign-in, as an app such as Claude Code goes through them.</summary>
public sealed class McpTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    const string Callback = "http://localhost:53682/callback";

    [Fact]
    public async Task An_app_finds_how_to_sign_in_from_the_401()
    {
        HttpResponseMessage r = await desk.Client().PostAsync("/mcp", JsonContent.Create(new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains($"resource_metadata=\"{DeskFactory.PublicUrl}/.well-known/oauth-protected-resource/mcp\"", r.Headers.WwwAuthenticate.ToString());

        JsonElement resource = await (await desk.Client().GetAsync("/.well-known/oauth-protected-resource/mcp")).JsonAsync<JsonElement>();
        Assert.Equal($"{DeskFactory.PublicUrl}/mcp", resource.GetProperty("resource").GetString());
        Assert.Equal(DeskFactory.PublicUrl, resource.GetProperty("authorization_servers")[0].GetString());

        HttpResponseMessage m = await desk.Client().GetAsync("/.well-known/oauth-authorization-server");
        Assert.True(m.Headers.CacheControl?.NoStore);
        JsonElement server = await m.JsonAsync<JsonElement>();
        Assert.Equal($"{DeskFactory.PublicUrl}/oauth/token", server.GetProperty("token_endpoint").GetString());
        Assert.Equal("S256", server.GetProperty("code_challenge_methods_supported")[0].GetString());
    }

    [Fact]
    public async Task An_app_connects_calls_tools_refreshes_and_is_disconnected()
    {
        HttpClient admin = await desk.SignedInAsync(Permissions.Fleet);
        (string token, string refresh) = await ConnectAsync(admin);

        JsonElement listed = await CallAsync(token, "list_screens", new { });
        Assert.False(listed.TryGetProperty("isError", out JsonElement e) && e.GetBoolean());
        JsonElement firmware = await CallAsync(token, "firmware", new { });
        Assert.False(firmware.TryGetProperty("isError", out e) && e.GetBoolean());
        // Which build is running, with the newest migration.
        JsonElement version = await CallAsync(token, "server_version", new { });
        Assert.False(version.TryGetProperty("isError", out e) && e.GetBoolean());
        Assert.Contains("migration", version.GetRawText());
        Assert.Contains("ScreenReportAccessPoint", version.GetRawText());
        JsonElement unknown = await CallAsync(token, "restart_screens", new { screens = new[] { "No such screen" } });
        Assert.True(unknown.GetProperty("isError").GetBoolean());
        Assert.Contains("No screen in the fleet is called No such screen", unknown.GetRawText());

        // The token is for /mcp only: the web UI's API takes the session cookie.
        var api = new HttpRequestMessage(HttpMethod.Get, "/api/fleet");
        api.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await desk.Client().SendAsync(api)).StatusCode);

        // A refresh gives new tokens, and the old refresh token is spent.
        JsonElement renewed = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = _clientId! });
        string token2 = renewed.GetProperty("access_token").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenResponseAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = _clientId! })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(token, "tools/list", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(token2, "tools/list", new { })).StatusCode);

        // Disconnecting it on the /connect page stops it at once.
        ConnectionView connection = Assert.Single(await (await admin.GetAsync("/api/connect/connections")).JsonAsync<List<ConnectionView>>());
        (await Post(admin, "/api/connect/connections/remove", new ConnectionIdRequest(connection.Id))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(token2, "tools/list", new { })).StatusCode);
    }

    [Fact]
    public async Task Anyone_signed_in_reads_who_is_rostered_and_on_which_station()
    {
        var cache = desk.Services.GetRequiredService<RunSheetCache>();
        string id = "svc-" + Guid.NewGuid().ToString("N")[..8];
        cache.Roster = [new RosterService(id, "Morning Service", DateTimeOffset.UtcNow.AddDays(2),
            [new RosterPosition("Sunday AM", "Live Stream", ["Graham Inman"]), new RosterPosition("Orchestra", "Grand Piano", ["Abi Zaarour"])])];
        (string token, _) = await ConnectAsync(await desk.SignedInAsync());

        JsonElement r = await CallAsync(token, "roster", new { serviceId = id });
        Assert.False(r.TryGetProperty("isError", out JsonElement e) && e.GetBoolean(), r.GetRawText());
        JsonElement roster = JsonDocument.Parse(r.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Contains(roster.GetProperty("positions").EnumerateArray(), p => p.GetProperty("people")[0].GetString() == "Abi Zaarour");
        JsonElement live = roster.GetProperty("stations").EnumerateArray().Single(s => s.GetProperty("station").GetString() == "Livestream");
        Assert.Equal("Graham Inman", live.GetProperty("who").GetString());
        Assert.True((await CallAsync(token, "roster", new { serviceId = "no-such" })).GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task The_desk_roster_month_reads_for_anyone_and_away_needs_the_roster_permission()
    {
        DeskPosition mixer = new("pos-mixer", "Production Ministry", "Sunday AM", "Mixer");
        desk.Roster.Data = new RosterData(
            [new ElvantoService("svc-month", "Sunday Morning Service", DateTimeOffset.UtcNow.AddDays(3), null, [mixer], [new DeskAssignment("pos-mixer", "p-eve", "Eve Evans")])],
            [new ElvantoPerson("p-eve", "Eve Evans", [mixer])], DateTimeOffset.UtcNow.AddMonths(-6), DateTimeOffset.UtcNow);
        string month = $"{DateTimeOffset.UtcNow.AddDays(3).ToOffset(ElvantoClient.Local):yyyy-MM}";

        (string reader, _) = await ConnectAsync(await desk.SignedInAsync());
        JsonElement r = await CallAsync(reader, "desk_roster_month", new { month });
        Assert.False(r.TryGetProperty("isError", out JsonElement e) && e.GetBoolean(), r.GetRawText());
        JsonElement view = JsonDocument.Parse(r.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal("Production Ministry", view.GetProperty("department").GetString());
        JsonElement person = view.GetProperty("services")[0].GetProperty("positions")[0].GetProperty("people")[0];
        Assert.Equal("Eve Evans", person.GetProperty("name").GetString());
        Assert.Equal(RosterStates.Elvanto, person.GetProperty("state").GetString());

        object away = new { name = "eve evans", from = "2030-01-01", to = "2030-01-07", note = "Holidays" };
        JsonElement refused = await CallAsync(reader, "record_away", away);
        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Contains("roster.plan permission", refused.GetRawText());

        (string planner, _) = await ConnectAsync(await desk.SignedInAsync(Permissions.Roster));
        JsonElement ok = await CallAsync(planner, "record_away", away);
        Assert.False(ok.TryGetProperty("isError", out e) && e.GetBoolean(), ok.GetRawText());
        Assert.Contains("Eve Evans", ok.GetRawText());

        // A rule in words, as Claude turns "Eve can't do mornings" into one; the other person by name.
        desk.Roster.Data = desk.Roster.Data with { People = [.. desk.Roster.Data.People, new ElvantoPerson("p-fay", "Fay Ford", [mixer])] };
        JsonElement rule = await CallAsync(planner, "save_roster_rule", new { name = "Eve Evans", kind = RosterRuleKinds.NotWith, arg = "fay ford", hard = true });
        Assert.False(rule.TryGetProperty("isError", out e) && e.GetBoolean(), rule.GetRawText());
        Assert.Contains("Never the same day as Fay Ford", rule.GetRawText());
        Assert.True((await CallAsync(reader, "save_roster_rule", new { name = "Eve Evans", kind = RosterRuleKinds.PerMonth, arg = "2" })).GetProperty("isError").GetBoolean());
        JsonElement rules = await CallAsync(reader, "roster_rules", new { name = "eve evans" });
        Assert.Contains("Never the same day as Fay Ford", rules.GetRawText());
    }

    [Fact]
    public async Task A_person_without_the_fleet_permission_gets_nothing_from_the_fleet_tools()
    {
        (string token, _) = await ConnectAsync(await desk.SignedInAsync());
        JsonElement r = await CallAsync(token, "list_screens", new { });
        Assert.True(r.GetProperty("isError").GetBoolean());
        Assert.Contains("fleet permission", r.GetRawText());
    }

    [Fact]
    public async Task A_code_needs_its_verifier_and_works_once()
    {
        HttpClient admin = await desk.SignedInAsync(Permissions.Fleet);
        string clientId = await RegisterAsync();
        (string verifier, string challenge) = Pkce();
        string code = await AuthorizeAsync(admin, clientId, Callback, challenge);

        Dictionary<string, string> form = new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Callback, ["client_id"] = clientId,
            ["code_verifier"] = Pkce().Verifier,
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenResponseAsync(form)).StatusCode);
        form["code_verifier"] = verifier;
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenResponseAsync(form)).StatusCode);   // the wrong verifier spent it

        code = await AuthorizeAsync(admin, clientId, Callback, challenge);
        form["code"] = code;
        Assert.Equal(HttpStatusCode.OK, (await TokenResponseAsync(form)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenResponseAsync(form)).StatusCode);
    }

    [Fact]
    public async Task Nothing_is_sent_to_an_address_the_app_didnt_register()
    {
        HttpResponseMessage bad = await desk.Client().PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { "http://evil.example/cb" }, client_name = "Evil" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        string clientId = await RegisterAsync();
        (_, string challenge) = Pkce();
        HttpResponseMessage elsewhere = await desk.Client().GetAsync(AuthorizeUrl(clientId, "https://evil.example/cb", challenge));
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);
        Assert.Null(elsewhere.Headers.Location);

        // On this computer another port is fine (the app listens on whichever is free), another path is not.
        HttpResponseMessage port = await desk.Client().GetAsync(AuthorizeUrl(clientId, "http://localhost:61000/callback", challenge));
        Assert.Equal(HttpStatusCode.Redirect, port.StatusCode);
        Assert.StartsWith("/connect?request=", port.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.BadRequest, (await desk.Client().GetAsync(AuthorizeUrl(clientId, "http://localhost:61000/other", challenge))).StatusCode);

        // Without PKCE the app is told so, at its own address.
        HttpResponseMessage noPkce = await desk.Client().GetAsync($"/oauth/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}&state=s1");
        Assert.StartsWith(Callback + "?error=invalid_request", noPkce.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Saying_no_sends_the_app_away_with_nothing()
    {
        HttpClient admin = await desk.SignedInAsync();
        string clientId = await RegisterAsync();
        string sealedRequest = await SealedRequestAsync(clientId, Callback, Pkce().Challenge);
        ConnectAnswer answer = await (await Post(admin, "/api/connect/deny", new ConnectRequest(sealedRequest))).JsonAsync<ConnectAnswer>();
        Assert.StartsWith(Callback + "?error=access_denied&state=xyz", answer.Redirect);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(admin, "/api/connect/view", new ConnectRequest("forged"))).StatusCode);
    }

    // --- An app's side -------------------------------------------------------------------------------------------------

    string? _clientId;

    async Task<(string Token, string Refresh)> ConnectAsync(HttpClient person)
    {
        _clientId = await RegisterAsync();
        (string verifier, string challenge) = Pkce();
        string code = await AuthorizeAsync(person, _clientId, Callback, challenge);
        JsonElement t = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Callback, ["client_id"] = _clientId, ["code_verifier"] = verifier,
        });
        Assert.Equal("Bearer", t.GetProperty("token_type").GetString());
        return (t.GetProperty("access_token").GetString()!, t.GetProperty("refresh_token").GetString()!);
    }

    async Task<string> RegisterAsync()
    {
        HttpResponseMessage r = await desk.Client().PostAsJsonAsync("/oauth/register",
            new { redirect_uris = new[] { Callback }, client_name = "Claude Code (test)", token_endpoint_auth_method = "none" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await r.JsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    static string AuthorizeUrl(string clientId, string redirect, string challenge) =>
        $"/oauth/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirect)}&state=xyz"
        + $"&code_challenge={challenge}&code_challenge_method=S256&resource={Uri.EscapeDataString(DeskFactory.PublicUrl + "/mcp")}";

    async Task<string> SealedRequestAsync(string clientId, string redirect, string challenge)
    {
        HttpResponseMessage r = await desk.Client().GetAsync(AuthorizeUrl(clientId, redirect, challenge));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        string location = r.Headers.Location!.OriginalString;
        return Uri.UnescapeDataString(location["/connect?request=".Length..]);
    }

    /// <summary>The browser's part: /oauth/authorize, then yes on the /connect page. Returns the code the app receives.</summary>
    async Task<string> AuthorizeAsync(HttpClient person, string clientId, string redirect, string challenge)
    {
        string sealedRequest = await SealedRequestAsync(clientId, redirect, challenge);
        ConnectView view = await (await Post(person, "/api/connect/view", new ConnectRequest(sealedRequest))).JsonAsync<ConnectView>();
        Assert.Equal(("Claude Code (test)", true), (view.ClientName, view.OnThisComputer));
        ConnectAnswer answer = await (await Post(person, "/api/connect/allow", new ConnectRequest(sealedRequest))).JsonAsync<ConnectAnswer>();
        Uri back = new(answer.Redirect);
        Dictionary<string, string> q = back.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal(("xyz", DeskFactory.PublicUrl), (q["state"], q["iss"]));
        return q["code"];
    }

    Task<HttpResponseMessage> TokenResponseAsync(Dictionary<string, string> form) =>
        desk.Client().PostAsync("/oauth/token", new FormUrlEncodedContent(form));

    async Task<JsonElement> TokenAsync(Dictionary<string, string> form)
    {
        HttpResponseMessage r = await TokenResponseAsync(form);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.JsonAsync<JsonElement>();
    }

    static (string Verifier, string Challenge) Pkce()
    {
        string verifier = Tokens.New() + Tokens.New()[..10];
        return (verifier, Tokens.Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier))));
    }

    Task<HttpResponseMessage> McpAsync(string token, string method, object @params)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return desk.Client().SendAsync(request);
    }

    /// <summary>tools/call; the JSON-RPC result (content, isError), whether the answer came as JSON or as one SSE event.</summary>
    async Task<JsonElement> CallAsync(string token, string tool, object arguments)
    {
        HttpResponseMessage r = await McpAsync(token, "tools/call", new { name = tool, arguments });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        string body = await r.Content.ReadAsStringAsync();
        string json = body.TrimStart().StartsWith('{') ? body
            : body.Split('\n').Last(l => l.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        JsonElement message = JsonDocument.Parse(json).RootElement;
        Assert.True(message.TryGetProperty("result", out JsonElement result), json);
        return result;
    }

    static Task<HttpResponseMessage> Post(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }
}
