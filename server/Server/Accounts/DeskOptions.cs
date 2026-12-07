using System.Security.Cryptography;

namespace GSBC.ElvantoDisplay.Server.Accounts;

/// <summary>
/// The server's settings for sign-in and screens, from the environment:
/// <list type="bullet">
/// <item><c>PUBLIC_URL</c>: the address people open, https://production.baptist.com.au. Passkeys are bound to its host for
/// good: change it and every passkey stops working. Always https, development included (dev.sh).</item>
/// <item><c>REQUIRE_DEVICE_AUTH</c>: true once every screen runs firmware that enrols. Until then the screens' endpoints
/// also answer a screen with no token, as before, so none is stranded by the server going first.</item>
/// <item><c>RESET_ACCESS</c>: true prints a fresh setup link at start even when people can sign in: the way back in when
/// every admin has lost their passkeys. Turn it off again once in.</item>
/// </list>
/// </summary>
public sealed record DeskOptions(Uri PublicUrl, bool RequireDeviceAuth, bool ResetAccess)
{
    /// <summary>"https://production.baptist.com.au": how a browser writes this address's origin (no default port, no slash).</summary>
    public string Origin => PublicUrl.GetLeftPart(UriPartial.Authority);

    public static DeskOptions From(IConfiguration config)
    {
        string? configured = config["PUBLIC_URL"];
        if (PublicUrlProblem(configured, out Uri? url) is { } problem)
            throw new InvalidOperationException($"PUBLIC_URL {problem}.");
        return new DeskOptions(url!, config.GetValue("REQUIRE_DEVICE_AUTH", false), config.GetValue("RESET_ACCESS", false));
    }

    /// <summary>Why a configured public address will not do, or null.</summary>
    public static string? PublicUrlProblem(string? configured, out Uri? url)
    {
        url = null;
        if (!Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out Uri? parsed))
            return "is not set to an address like https://production.baptist.com.au";
        if (parsed.Scheme != Uri.UriSchemeHttps)
            return "must be https, in development too (https://localhost:5199): Safari keeps no Secure cookie on plain http";
        if (parsed.AbsolutePath != "/" || parsed.Query.Length > 0 || parsed.Fragment.Length > 0 || parsed.UserInfo.Length > 0)
            return "must be the address alone, with nothing after the host";
        url = parsed;
        return null;
    }
}

/// <summary>Tokens and how long things last, for invitations, sessions and screens.</summary>
public static class Tokens
{
    /// <summary>A session lasts this long without use; every use renews it.</summary>
    public static readonly TimeSpan Session = TimeSpan.FromDays(30);

    /// <summary>An invitation lasts a week: it may go by email or message and wait to be opened.</summary>
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    /// <summary>The setup link in the log lasts a week: the server may start long before anyone opens it.</summary>
    public static readonly TimeSpan SetupLifetime = TimeSpan.FromDays(7);

    /// <summary>How soon a removed person, a removed passkey or a changed role reaches an open session.</summary>
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>32 random bytes, URL-safe. Only <see cref="Hash"/> of it is ever stored.</summary>
    public static string New() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>The stored form of a token: SHA-256, lower-case hex.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromBase64Url(string? text)
    {
        if (text is null) return null;
        string padded = text.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        try { return Convert.FromBase64String(padded); }
        catch (FormatException) { return null; }
    }
}
