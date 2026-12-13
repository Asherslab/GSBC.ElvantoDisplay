using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Wiki;

/// <summary>
/// Removes pictures nothing uses, hourly: not in any page, nor in any page's history (so bringing back an earlier version
/// still shows its pictures). A day's grace first, so a picture added in an editor that hasn't been saved yet survives.
/// Removing a page removes its history, so its pictures go at the next pass unless another page shows them.
/// </summary>
public sealed class WikiCleanup(IServiceScopeFactory scopes, ILogger<WikiCleanup> log) : BackgroundService
{
    public static readonly TimeSpan Grace = TimeSpan.FromDays(1);

    /// <summary>Removes the unused pictures uploaded before <paramref name="before"/>: how many.</summary>
    public static Task<int> RemoveUnusedAsync(DeskDbContext db, DateTimeOffset before, CancellationToken ct = default) =>
        // An id appears in Markdown as /wiki-files/{id}; Guid::text is lower-case, so compare against lower-cased bodies.
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "WikiFiles" f
            WHERE f."CreatedAt" < {before}
              AND NOT EXISTS (SELECT 1 FROM "WikiPages" p WHERE strpos(lower(p."Body"), f."Id"::text) > 0)
              AND NOT EXISTS (SELECT 1 FROM "WikiRevisions" r WHERE strpos(lower(r."Body"), f."Id"::text) > 0)
            """, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using IServiceScope scope = scopes.CreateScope();
                int removed = await RemoveUnusedAsync(scope.ServiceProvider.GetRequiredService<DeskDbContext>(), DateTimeOffset.UtcNow - Grace, stoppingToken);
                if (removed > 0)
                    log.LogInformation("Removed {Count} wiki pictures no page uses", removed);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(e, "Wiki picture cleanup failed; trying again in an hour");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
