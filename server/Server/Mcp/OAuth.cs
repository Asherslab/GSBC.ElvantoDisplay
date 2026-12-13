using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GSBC.ElvantoDisplay.Server.Mcp;

/// <summary>
/// The sign-in for the MCP endpoint (<c>/mcp</c>, McpTools.cs): this server is its own OAuth 2.1 authorization server, as
/// the MCP authorization spec lays out, so an app such as Claude Code connects with nothing but the address.
/// <list type="number">
/// <item>The app asks <c>/mcp</c>, is told 401 with where the resource's metadata is
/// (<c>/.well-known/oauth-protected-resource</c>), and from there finds this server's
/// (<c>/.well-known/oauth-authorization-server</c>).</item>
/// <item>It registers itself (<c>POST /oauth/register</c>, RFC 7591): a public client, no secret, with the addresses it may
/// be sent back to (https, or http on this computer).</item>
/// <item>It opens <c>/oauth/authorize</c> in the browser with a PKCE challenge. That seals the request and sends the browser
/// to the web UI's <c>/connect</c> page, where you sign in with your passkey as usual and say yes or no.</item>
/// <item>Yes sends the browser back to the app with a single-use code, which the app trades (with the PKCE verifier) at
/// <c>POST /oauth/token</c> for an access token (an hour) and a refresh token (renewed at each use).</item>
/// </list>
/// The app then acts as you: what it may do is what your roles allow, checked at every call, so a changed role or a removed
/// person reaches it at once. The /connect page lists the apps connected as you, and disconnects them.
/// </summary>
public static class OAuth
{
    public const string SchemeName = "mcp-token";
    public const string RateLimit = "oauth";

    /// <summary>Access tokens start with this, so the bearer scheme can tell them from a screen's.</summary>
    public const string Prefix = "mcp_";

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);

    public static void AddOAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, McpTokenAuthentication>(SchemeName, null);
        builder.Services.AddRateLimiter(o =>
            o.AddFixedWindowLimiter(RateLimit, l => { l.PermitLimit = 60; l.Window = TimeSpan.FromMinutes(1); l.QueueLimit = 0; }));
    }

    public static string Issuer(DeskOptions desk) => desk.Origin;

    public static string Resource(DeskOptions desk) => desk.Origin + "/mcp";

    public static string ResourceMetadata(DeskOptions desk) => desk.Origin + "/.well-known/oauth-protected-resource/mcp";

    public static void MapOAuth(this WebApplication app)
    {
        DeskOptions desk = app.Services.GetRequiredService<DeskOptions>();

        // --- Discovery ----------------------------------------------------------------------------------------------------
        IResult ResourceDocument() => Results.Json(new Dictionary<string, object>
        {
            ["resource"] = Resource(desk),
            ["authorization_servers"] = new[] { Issuer(desk) },
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = "Production Ministry",
        });
        app.MapGet("/.well-known/oauth-protected-resource", ResourceDocument);
        app.MapGet("/.well-known/oauth-protected-resource/mcp", ResourceDocument);

        app.MapGet("/.well-known/oauth-authorization-server", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = Issuer(desk),
            ["authorization_endpoint"] = desk.Origin + "/oauth/authorize",
            ["token_endpoint"] = desk.Origin + "/oauth/token",
            ["registration_endpoint"] = desk.Origin + "/oauth/register",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["authorization_response_iss_parameter_supported"] = true,
        }));

        // --- Registration (RFC 7591) --------------------------------------------------------------------------------------
        app.MapPost("/oauth/register", async (Registration request, DeskDbContext db, ILogger<OAuthClient> log) =>
        {
            List<string> uris = request.RedirectUris ?? [];
            if (uris.Count is 0 or > 10 || uris.Any(u => RedirectProblem(u) is not null))
                return Error("invalid_redirect_uri", "Each redirect URI must be https, or http on this computer (localhost).", StatusCodes.Status400BadRequest);
            if (request.TokenEndpointAuthMethod is { } method && method != "none")
                return Error("invalid_client_metadata", "Only public clients (token_endpoint_auth_method none, with PKCE).", StatusCodes.Status400BadRequest);
            string name = Names.Normalise(request.ClientName) is { Length: > 0 } n ? (n.Length > 60 ? n[..60] : n) : "An app";

            DateTimeOffset now = DateTimeOffset.UtcNow;
            // Registration is open to anyone, so a client nobody went on to connect is forgotten after a day.
            await db.OAuthClients.Where(c => c.CreatedAt < now.AddDays(-1) && !db.OAuthGrants.Any(g => g.ClientId == c.Id)).ExecuteDeleteAsync();
            OAuthClient client = new() { Id = Tokens.Base64Url(RandomNumberGenerator.GetBytes(16)), Name = name, RedirectUris = uris, CreatedAt = now };
            db.OAuthClients.Add(client);
            await db.SaveChangesAsync();
            log.LogInformation("OAuth client {Name} registered", name);
            return Results.Json(new Dictionary<string, object>
            {
                ["client_id"] = client.Id,
                ["client_id_issued_at"] = now.ToUnixTimeSeconds(),
                ["client_name"] = name,
                ["redirect_uris"] = uris,
                ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                ["response_types"] = new[] { "code" },
                ["token_endpoint_auth_method"] = "none",
            }, statusCode: StatusCodes.Status201Created);
        }).RequireRateLimiting(RateLimit);

        // --- Authorization: on to the /connect page ----------------------------------------------------------------------
        app.MapGet("/oauth/authorize", async (HttpContext http, DeskDbContext db, IDataProtectionProvider protection) =>
        {
            IQueryCollection q = http.Request.Query;
            string clientId = q["client_id"].ToString(), redirect = q["redirect_uri"].ToString(), state = q["state"].ToString();
            OAuthClient? client = clientId.Length is > 0 and < 100 ? await db.OAuthClients.FindAsync(clientId) : null;
            // Until the client and its return address check out, nothing goes back to that address: it could be anyone's.
            if (client is null || !RedirectAllowed(client, redirect))
                return Results.Content("This sign-in link isn't one this server can answer: the app isn't registered here, or its return address doesn't match. Start again from the app.",
                    "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            if (q["response_type"] != "code")
                return Results.Redirect(Back(redirect, state, desk, ("error", "unsupported_response_type")));
            string challenge = q["code_challenge"].ToString();
            if (q["code_challenge_method"] != "S256" || challenge.Length != 43)
                return Results.Redirect(Back(redirect, state, desk, ("error", "invalid_request"), ("error_description", "PKCE with S256 is required.")));
            if (q["resource"].ToString() is { Length: > 0 } resource && resource.TrimEnd('/') != Resource(desk) && resource.TrimEnd('/') != desk.Origin)
                return Results.Redirect(Back(redirect, state, desk, ("error", "invalid_target")));

            string sealedRequest = Protector(protection).Protect(JsonSerializer.Serialize(new Pending(client.Id, redirect, state, challenge)), RequestLifetime);
            return Results.Redirect("/connect?request=" + Uri.EscapeDataString(sealedRequest));
        }).RequireRateLimiting(RateLimit);

        // --- The /connect page's API (signed in) ------------------------------------------------------------------------
        RouteGroupBuilder connect = app.MapGroup("/api/connect").RequireAuthorization(Accounts.Accounts.Person);

        connect.MapPost("/view", async (ConnectRequest request, DeskDbContext db, IDataProtectionProvider protection) =>
        {
            if (await Open(request, db, protection) is not ({ } pending, { } client))
                return Expired();
            Uri back = new(pending.RedirectUri);
            return Results.Ok(new ConnectView(client.Name, back.GetLeftPart(UriPartial.Authority), IsLoopback(back)));
        });

        connect.MapPost("/allow", async (ConnectRequest request, HttpContext http, DeskDbContext db, IDataProtectionProvider protection, ILogger<OAuthClient> log) =>
        {
            if (await Open(request, db, protection) is not ({ } pending, { } client))
                return Expired();
            string code = Tokens.New();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            db.OAuthGrants.Add(new OAuthGrant
            {
                Id = Guid.CreateVersion7(), ClientId = client.Id, PersonId = Accounts.Accounts.PersonId(http.User), CreatedAt = now,
                CodeHash = Tokens.Hash(code), CodeChallenge = pending.Challenge, RedirectUri = pending.RedirectUri, CodeExpiresAt = now + CodeLifetime,
            });
            // Codes never traded in are cleared away.
            await db.OAuthGrants.Where(g => g.AccessHash == null && g.RefreshHash == null && g.CodeExpiresAt < now).ExecuteDeleteAsync();
            await db.SaveChangesAsync();
            log.LogInformation("{Person} connected {Client}", http.User.FindFirstValue(PersonClaims.DisplayName), client.Name);
            return Results.Ok(new ConnectAnswer(Back(pending.RedirectUri, pending.State, desk, ("code", code))));
        });

        connect.MapPost("/deny", async (ConnectRequest request, DeskDbContext db, IDataProtectionProvider protection) =>
            await Open(request, db, protection) is ({ } pending, not null)
                ? Results.Ok(new ConnectAnswer(Back(pending.RedirectUri, pending.State, desk, ("error", "access_denied"))))
                : Expired());

        connect.MapGet("/connections", async (HttpContext http, DeskDbContext db) =>
        {
            Guid you = Accounts.Accounts.PersonId(http.User);
            return Results.Ok(await (from g in db.OAuthGrants
                                     join c in db.OAuthClients on g.ClientId equals c.Id
                                     where g.PersonId == you && g.RefreshHash != null
                                     orderby g.CreatedAt descending
                                     select new ConnectionView(g.Id, c.Name, g.CreatedAt, g.LastUsedAt)).ToListAsync());
        });

        connect.MapPost("/connections/remove", async (ConnectionIdRequest request, HttpContext http, DeskDbContext db) =>
        {
            Guid you = Accounts.Accounts.PersonId(http.User);
            return await db.OAuthGrants.Where(g => g.Id == request.Id && g.PersonId == you).ExecuteDeleteAsync() > 0 ? Results.Ok() : Results.NotFound();
        });

        // --- Tokens -------------------------------------------------------------------------------------------------------
        app.MapPost("/oauth/token", async (HttpContext http, DeskDbContext db, ILogger<OAuthClient> log) =>
        {
            if (!http.Request.HasFormContentType)
                return Error("invalid_request", "Send the request as a form.");
            IFormCollection f = await http.Request.ReadFormAsync(http.RequestAborted);
            string clientId = f["client_id"].ToString();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            OAuthGrant? grant;
            switch (f["grant_type"].ToString())
            {
                case "authorization_code":
                    string code = f["code"].ToString(), verifier = f["code_verifier"].ToString();
                    grant = code.Length is > 20 and < 100 ? await db.OAuthGrants.FirstOrDefaultAsync(g => g.CodeHash == Tokens.Hash(code)) : null;
                    if (grant is null || grant.CodeExpiresAt < now || grant.ClientId != clientId || grant.RedirectUri != f["redirect_uri"].ToString())
                        return Error("invalid_grant", "The code is unknown, used, expired, or not this app's.");
                    if (verifier.Length is < 43 or > 128
                        || !CryptographicOperations.FixedTimeEquals(
                            System.Text.Encoding.ASCII.GetBytes(Tokens.Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)))),
                            System.Text.Encoding.ASCII.GetBytes(grant.CodeChallenge ?? "")))
                    {
                        db.OAuthGrants.Remove(grant);   // a wrong verifier spends the code
                        await db.SaveChangesAsync();
                        return Error("invalid_grant", "The code verifier doesn't match.");
                    }
                    grant.CodeHash = null;
                    grant.CodeChallenge = null;
                    grant.CodeExpiresAt = null;
                    break;
                case "refresh_token":
                    string refresh = f["refresh_token"].ToString();
                    grant = refresh.Length is > 20 and < 100 ? await db.OAuthGrants.FirstOrDefaultAsync(g => g.RefreshHash == Tokens.Hash(refresh)) : null;
                    if (grant is null || grant.RefreshExpiresAt < now || grant.ClientId != clientId)
                        return Error("invalid_grant", "The refresh token is unknown, expired, or not this app's.");
                    break;
                default:
                    return Error("unsupported_grant_type", "authorization_code or refresh_token.");
            }

            string access = Prefix + Tokens.New(), next = Tokens.New();
            grant.AccessHash = Tokens.Hash(access);
            grant.AccessExpiresAt = now + AccessLifetime;
            grant.RefreshHash = Tokens.Hash(next);
            grant.RefreshExpiresAt = now + Tokens.Session;
            grant.LastUsedAt = now;
            await db.SaveChangesAsync();
            return Results.Json(new Dictionary<string, object>
            {
                ["access_token"] = access,
                ["token_type"] = "Bearer",
                ["expires_in"] = (int)AccessLifetime.TotalSeconds,
                ["refresh_token"] = next,
            });
        }).RequireRateLimiting(RateLimit).DisableAntiforgery();
    }

    /// <summary>Why an address can't be a redirect URI, or null: https anywhere, or http on this computer (RFC 8252).</summary>
    public static string? RedirectProblem(string? uri) =>
        !Uri.TryCreate(uri, UriKind.Absolute, out Uri? u) ? "not an address"
        : u.Fragment.Length > 0 || u.UserInfo.Length > 0 ? "has a fragment or a user"
        : u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && IsLoopback(u)) ? null
        : "neither https nor this computer";

    static bool IsLoopback(Uri u) => u.Host is "localhost" or "127.0.0.1" or "[::1]" or "::1";

    /// <summary>
    /// An address the client registered. On this computer the port may differ (RFC 8252 §7.3): an app listens on whichever
    /// port is free when it signs in.
    /// </summary>
    static bool RedirectAllowed(OAuthClient client, string redirect)
    {
        if (RedirectProblem(redirect) is not null)
            return false;
        Uri asked = new(redirect);
        return client.RedirectUris.Any(r => r == redirect
            || (Uri.TryCreate(r, UriKind.Absolute, out Uri? known) && IsLoopback(known) && IsLoopback(asked)
                && known.Scheme == asked.Scheme && known.Host == asked.Host && known.PathAndQuery == asked.PathAndQuery));
    }

    static string Back(string redirect, string state, DeskOptions desk, params (string Key, string Value)[] values)
    {
        List<(string, string)> all = [.. values];
        if (state.Length > 0)
            all.Add(("state", state));
        all.Add(("iss", Issuer(desk)));
        string query = string.Join('&', all.Select(p => Uri.EscapeDataString(p.Item1) + "=" + Uri.EscapeDataString(p.Item2)));
        return redirect + (redirect.Contains('?') ? '&' : '?') + query;
    }

    static ITimeLimitedDataProtector Protector(IDataProtectionProvider protection) =>
        protection.CreateProtector("GSBC.ElvantoDisplay.OAuth.Authorize").ToTimeLimitedDataProtector();

    static async Task<(Pending?, OAuthClient?)> Open(ConnectRequest request, DeskDbContext db, IDataProtectionProvider protection)
    {
        try
        {
            Pending? pending = JsonSerializer.Deserialize<Pending>(Protector(protection).Unprotect(request.Request ?? ""));
            OAuthClient? client = pending is null ? null : await db.OAuthClients.FindAsync(pending.ClientId);
            return client is not null && RedirectAllowed(client, pending!.RedirectUri) ? (pending, client) : (null, null);
        }
        catch (CryptographicException) { return (null, null); }
    }

    static IResult Expired() =>
        Results.Json(new Problem("This sign-in has expired or isn't valid. Start again from the app."), statusCode: StatusCodes.Status400BadRequest);

    static IResult Error(string error, string description, int status = StatusCodes.Status400BadRequest) =>
        Results.Json(new Dictionary<string, string> { ["error"] = error, ["error_description"] = description }, statusCode: status);

    sealed record Pending(string ClientId, string RedirectUri, string State, string Challenge);

    public sealed record Registration(
        [property: JsonPropertyName("redirect_uris")] List<string>? RedirectUris,
        [property: JsonPropertyName("client_name")] string? ClientName,
        [property: JsonPropertyName("token_endpoint_auth_method")] string? TokenEndpointAuthMethod);
}

/// <summary>
/// An app's access token on <c>/mcp</c>: the person it was granted by, with their permissions as of now (the same claims a
/// session carries). A missing or bad token is answered 401 with where to find out how to sign in (RFC 9728), which is how
/// an app learns to start the sign-in.
/// </summary>
public sealed class McpTokenAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    DeskDbContext db, UserManager<Person> users, IUserClaimsPrincipalFactory<Person> claims, DeskOptions desk)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string GrantClaim = "desk:grant";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer " + OAuth.Prefix, StringComparison.Ordinal))
            return AuthenticateResult.NoResult();
        string token = header["Bearer ".Length..].Trim();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        OAuthGrant? grant = token.Length < 100 ? await db.OAuthGrants.FirstOrDefaultAsync(g => g.AccessHash == Tokens.Hash(token)) : null;
        if (grant is null || grant.AccessExpiresAt < now)
            return AuthenticateResult.Fail("unknown or expired token");
        if (await users.FindByIdAsync(grant.PersonId.ToString()) is not { } person)
            return AuthenticateResult.Fail("the person is gone");
        if (grant.LastUsedAt is not { } last || now - last > TimeSpan.FromMinutes(1))
        {
            grant.LastUsedAt = now;
            await db.SaveChangesAsync();
        }
        ClaimsPrincipal principal = await claims.CreateAsync(person);
        ClaimsIdentity identity = new(principal.Claims, Scheme.Name, ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(GrantClaim, grant.Id.ToString()));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        string error = Request.Headers.Authorization.Count > 0 ? ", error=\"invalid_token\"" : "";
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{OAuth.ResourceMetadata(desk)}\"{error}";
        return Task.CompletedTask;
    }
}
