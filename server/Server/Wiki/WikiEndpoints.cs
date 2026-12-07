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
            (await db.WikiPages.AsNoTracking().OrderBy(p => p.Title).ToListAsync()).Select(Wiki.Summary).ToList());

        read.MapGet("/pages/{slug}", async (string slug, DeskDbContext db) =>
            await db.WikiPages.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug) is { } page
                ? Results.Ok(Wiki.View(page))
                : Results.Json(new Problem("There's no page at that address."), statusCode: StatusCodes.Status404NotFound));

        read.MapGet("/pages/{slug}/history", async (string slug, DeskDbContext db) =>
            await db.WikiPages.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug) is { } page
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
                : Results.Ok(new WikiPreviewView(Wiki.Render(request.Body))));

        // A page opened from the desk. Anyone holding the link may read it until it expires, so it never sends the address
        // on (no Referer), nor lets itself be framed or indexed, and runs no script at all.
        app.MapGet("/g/{token}", async (string token, HttpContext http, DeskDbContext db, WikiLinks links) =>
        {
            http.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; img-src https: data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["X-Robots-Tag"] = "noindex";
            if (await links.OpenAsync(token) is not { } link
                || await db.WikiPages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == link.PageId && p.DeskLink) is not { } page)
                return Results.Content(Page("Link expired",
                    "<h1>This link has expired</h1><p>Scan the code on the desk's screen again for a fresh one.</p>"),
                    "text/html; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
            string title = WebUtility.HtmlEncode(page.Title);
            return Results.Content(Page(page.Title,
                $"<h1>{title}</h1>{Wiki.Render(page.Body)}<footer>Opened from the desk. Updated {page.UpdatedAt:d MMM yyyy} by {WebUtility.HtmlEncode(page.UpdatedBy)}.</footer>"),
                "text/html; charset=utf-8");
        });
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
