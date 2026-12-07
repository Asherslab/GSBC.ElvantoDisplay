using System.Buffers.Binary;
using System.Security.Cryptography;
using GSBC.ElvantoDisplay.Server.Accounts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Wiki;

/// <summary>
/// Signed links to wiki pages, for the screens' QR codes: <c>/g/{token}</c> opens one page, read-only, with no sign-in, for
/// 12 to 18 hours. Only a page marked "may be opened from the desk" accepts one, checked when it is opened, so turning that
/// off closes every link to it at once.
/// </summary>
/// <remarks>
/// The token is short, so the QR code stays coarse enough to scan off the screen: the page's id, when it expires (Unix
/// seconds), and the first 12 bytes of an HMAC-SHA256 of those under a key kept in the database (made at first use): 32
/// bytes, 43 characters. Links are made for 6-hour windows, so a screen's checklist (whose version hashes its links)
/// changes four times a day, not on every fetch.
/// </remarks>
public sealed class WikiLinks(IServiceScopeFactory scopes, DeskOptions desk)
{
    const string KeyName = "wiki-links";
    static readonly TimeSpan Window = TimeSpan.FromHours(6);
    static readonly TimeSpan Life = TimeSpan.FromHours(18);  // from the window's start: 12 to 18 hours from when it's made

    byte[]? _key;
    readonly SemaphoreSlim _gate = new(1, 1);

    async Task<byte[]> KeyAsync()
    {
        if (_key is { } k)
            return k;
        await _gate.WaitAsync();
        try
        {
            if (_key is not null)
                return _key;
            using IServiceScope scope = scopes.CreateScope();
            DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
            // Two servers starting at once may both try: the insert that loses changes nothing, and both read the winner.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""INSERT INTO "SigningKeys" ("Name", "Key") VALUES ({KeyName}, {RandomNumberGenerator.GetBytes(32)}) ON CONFLICT DO NOTHING""");
            _key = await db.SigningKeys.Where(s => s.Name == KeyName).Select(s => s.Key).SingleAsync();
            return _key;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The address of a signed link to a page, made now.</summary>
    public async Task<string> UrlAsync(Guid pageId, DateTimeOffset? now = null)
    {
        DateTimeOffset at = now ?? DateTimeOffset.UtcNow;
        long windowStart = at.ToUnixTimeSeconds() / (long)Window.TotalSeconds * (long)Window.TotalSeconds;
        uint expires = (uint)(windowStart + (long)Life.TotalSeconds);
        byte[] token = new byte[32];
        pageId.TryWriteBytes(token.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt32BigEndian(token.AsSpan(16, 4), expires);
        HMACSHA256.HashData(await KeyAsync(), token.AsSpan(0, 20))[..12].CopyTo(token.AsSpan(20));
        return $"{desk.Origin}/g/{Tokens.Base64Url(token)}";
    }

    /// <summary>The page a token opens, and when it stops, or null: not a link of ours, or expired.</summary>
    public async Task<(Guid PageId, DateTimeOffset Expires)?> OpenAsync(string token, DateTimeOffset? now = null)
    {
        if (token.Length != 43)
            return null;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=");
        }
        catch (FormatException)
        {
            return null;
        }
        if (bytes.Length != 32)
            return null;
        byte[] mac = HMACSHA256.HashData(await KeyAsync(), bytes.AsSpan(0, 20))[..12];
        if (!CryptographicOperations.FixedTimeEquals(mac, bytes.AsSpan(20)))
            return null;
        DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)));
        return expires > (now ?? DateTimeOffset.UtcNow) ? (new Guid(bytes.AsSpan(0, 16)), expires) : null;
    }
}
