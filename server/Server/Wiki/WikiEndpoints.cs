using System.Net;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Wiki;

/// <summary>
/// The web UI's wiki API (reading needs <see cref="Permissions.WikiRead"/>, changing <see cref="Permissions.WikiEdit"/>),
/// and <c>/g/{token}</c>: a page opened from a screen's QR code, as a plain HTML page with no sign-in.
/// </summary>
public static class WikiEndpoints
{
    public static void MapWiki(this WebApplication app)
    {
        RouteGroupBuilder read = app.MapGroup("/api/wiki").RequireAuthorization(Permissions.Policy(Permissions.WikiRead));
        RouteGroupBuilder edit = app.MapGroup("/api/wiki").RequireAuthorization(Permissions.Policy(Permissions.WikiEdit));

        read.MapGet("", async (DeskDbContext db) =>
            (await db.WikiPages.AsNoTracking().OrderBy(p => p.Section).ThenBy(p => p.Title).ToListAsync()).Select(Wiki.Summary).ToList());

        // By its address, or an old one: the page's Slug then says where it lives now.
        read.MapGet("/pages/{slug}", async (string slug, DeskDbContext db) =>
            await Wiki.FindAsync(db, slug) is { } page
                ? Results.Ok(Wiki.View(page))
                : Results.Json(new Problem("There's no page at that address."), statusCode: StatusCodes.Status404NotFound));

        read.MapGet("/pages/{slug}/history", async (string slug, DeskDbContext db) =>
            await Wiki.FindAsync(db, slug) is { } page
                ? Results.Ok(await db.WikiRevisions.AsNoTracking().Where(r => r.PageId == page.Id).OrderByDescending(r => r.At).Take(50)
                    .Select(r => new WikiRevisionView(r.Id, r.Title, r.At, r.By, null)).ToListAsync())
                : Results.NotFound());

        read.MapGet("/revisions/{id:guid}", async (Guid id, DeskDbContext db) =>
            await db.WikiRevisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id) is { } r
                ? Results.Ok(new WikiRevisionView(r.Id, r.Title, r.At, r.By, r.Body))
                : Results.NotFound());

        edit.MapPost("/pages", async (WikiPageRequest request, HttpContext http, DeskDbContext db, Changes changes) =>
        {
            (WikiPageView? page, string? problem, int status) = await Wiki.SaveAsync(db, request, Checklists.Checklists.Who(http.User));
            if (page is null)
                return Results.Json(new Problem(problem!), statusCode: status);
            changes.Signal();  // a guide's desk link may have opened or closed: the screens' checklists change
            return Results.Ok(page);
        });

        edit.MapPost("/pages/remove", async (TaskIdRequest request, DeskDbContext db, Changes changes) =>
        {
            // Tasks that used it as their guide keep their place, without one (the foreign key sets it null).
            int removed = await db.WikiPages.Where(p => p.Id == request.Id).ExecuteDeleteAsync();
            changes.Signal();
            return removed > 0 ? Results.Ok() : Results.NotFound();
        });

        edit.MapPost("/preview", (WikiPreviewRequest request) =>
            request.Body.Length > Wiki.BodyMax
                ? Results.Json(new Problem("That's too long to preview."), statusCode: StatusCodes.Status400BadRequest)
                : Results.Ok(new WikiPreviewView(Wiki.Render(request.Body, new Wiki.Links(request.Slug)))));

        // Pictures: uploaded by an editor, shown to readers. Checked by their first bytes, not their name or the browser's
        // word; SVG is refused (it can carry script).
        edit.MapPost("/files", async (IFormFile file, HttpContext http, DeskDbContext db) =>
        {
            if (file.Length is 0 or > FileMax)
                return Results.Json(new Problem($"A picture can be up to {FileMax / 1024 / 1024} MB."), statusCode: StatusCodes.Status400BadRequest);
            byte[] bytes = new byte[file.Length];
            await using (Stream s = file.OpenReadStream())
                await s.ReadExactlyAsync(bytes);
            if (PictureType(bytes) is not { } type)
                return Results.Json(new Problem("Only PNG, JPEG, GIF and WebP pictures can go in the wiki."), statusCode: StatusCodes.Status400BadRequest);
            string name = FileName(file.FileName, type);
            WikiFile row = db.WikiFiles.Add(new WikiFile
            {
                Id = Guid.NewGuid(), Name = name, ContentType = type, Bytes = bytes, CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = Checklists.Checklists.Who(http.User),
            }).Entity;
            await db.SaveChangesAsync();
            string url = $"/wiki-files/{row.Id}/{name}";
            string alt = System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(name), "[-_]+", " ");
            return Results.Ok(new WikiFileView(row.Id, url, $"![{alt}]({url})"));
        }).DisableAntiforgery();  // the desk's Origin check (Accounts.UseDesk) already refuses cross-site posts

        app.MapGet("/wiki-files/{id:guid}/{name?}", async (Guid id, DeskDbContext db, HttpContext http) =>
            await db.WikiFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id) is { } f ? File(http, f) : Results.NotFound())
            .RequireAuthorization(Permissions.Policy(Permissions.WikiRead));

        // A picture on a page opened from the desk: only one that page shows, and only while its link is good.
        app.MapGet("/g/{token}/files/{id:guid}", async (string token, Guid id, DeskDbContext db, WikiLinks links, HttpContext http) =>
            await links.OpenAsync(token) is { } link
            && await db.WikiPages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == link.PageId && p.DeskLink) is { } page
            && page.Body.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)
            && await db.WikiFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id) is { } f
                ? File(http, f)
                : Results.NotFound());

        // A page opened from the desk. Anyone holding the link may read it until it expires, so it never sends the address
        // on (no Referer), nor lets itself be framed or indexed, and runs no script at all.
        app.MapGet("/g/{token}", async (string token, HttpContext http, DeskDbContext db, WikiLinks links) =>
        {
            http.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; img-src 'self' https:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["X-Robots-Tag"] = "noindex";
            if (await links.OpenAsync(token) is not { } link
                || await db.WikiPages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == link.PageId && p.DeskLink) is not { } page)
                return Results.Content(Page("Link expired",
                    "<h1>This link has expired</h1><p>Scan the code on the desk's screen again for a fresh one.</p>"),
                    "text/html; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
            string title = WebUtility.HtmlEncode(page.Title);
            // Links to other pages open from here too when those may be opened from the desk; else they ask for a sign-in.
            Dictionary<string, string> open = [];
            foreach (WikiPage other in await db.WikiPages.AsNoTracking().Where(p => p.DeskLink).ToListAsync())
                open[other.Slug] = await links.UrlAsync(other.Id);
            foreach (WikiOldSlug old in await db.WikiOldSlugs.AsNoTracking().ToListAsync())
                if (await db.WikiPages.AsNoTracking().AnyAsync(p => p.Id == old.PageId && p.DeskLink))
                    open.TryAdd(old.Slug, await links.UrlAsync(old.PageId));
            Wiki.Links pageLinks = new(null, slug => open.GetValueOrDefault(slug), file => $"/g/{token}/files/{file}");
            return Results.Content(Page(page.Title,
                $"<h1>{title}</h1>{Wiki.Render(page.Body, pageLinks)}<footer>Opened from the desk. Updated {page.UpdatedAt:d MMM yyyy} by {WebUtility.HtmlEncode(page.UpdatedBy)}.</footer>"),
                "text/html; charset=utf-8");
        });
    }

    const long FileMax = 8 * 1024 * 1024;

    /// <summary>The picture type its first bytes say, or null: not one the wiki takes.</summary>
    internal static string? PictureType(ReadOnlySpan<byte> b) =>
        b.StartsWith((byte[])[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : b.StartsWith((byte[])[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8) ? "image/gif"
        : b.Length > 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;

    /// <summary>A plain file name for the address: lower-case letters, digits and hyphens, with the type's extension.</summary>
    static string FileName(string? uploaded, string type)
    {
        string stem = Wiki.SlugFrom(Path.GetFileNameWithoutExtension(uploaded ?? ""));
        return (stem.Length > 0 ? stem : "picture") + type switch { "image/png" => ".png", "image/jpeg" => ".jpg", "image/gif" => ".gif", _ => ".webp" };
    }

    // A picture never changes under its id, so the browser keeps it; "private" keeps Cloudflare from storing it.
    static IResult File(HttpContext http, WikiFile f)
    {
        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(f.Bytes, f.ContentType);
    }

    static string Page(string title, string body) => $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="color-scheme" content="light dark">
        <title>{{WebUtility.HtmlEncode(title)}}</title>
        <style>
          body { font: 17px/1.55 system-ui, -apple-system, "Segoe UI", sans-serif; max-width: 44rem; margin: 0 auto; padding: 1.25rem 1.1rem 3rem; }
          h1 { font-size: 1.6rem; line-height: 1.25; margin: .4rem 0 1rem; }
          h2 { font-size: 1.25rem; margin-top: 1.8rem; }
          img { max-width: 100%; height: auto; }
          pre, code { font-family: ui-monospace, Menlo, monospace; font-size: .92em; }
          pre { overflow-x: auto; padding: .7rem; border-radius: 6px; background: rgba(127,127,127,.14); }
          table { border-collapse: collapse; display: block; overflow-x: auto; }
          th, td { border: 1px solid rgba(127,127,127,.4); padding: .35rem .6rem; text-align: left; }
          li { margin: .25rem 0; }
          ul.contains-task-list { list-style: none; padding-left: 1.2rem; }
          footer { margin-top: 2.5rem; font-size: .85rem; opacity: .65; }
        </style>
        </head>
        <body>
        {{body}}
        </body>
        </html>
        """;
}
