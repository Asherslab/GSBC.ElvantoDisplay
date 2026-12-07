using System.ComponentModel;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace GSBC.ElvantoDisplay.Server.Mcp;

/// <summary>The wiki, over MCP: reading with <see cref="Permissions.WikiRead"/>, writing with <see cref="Permissions.WikiEdit"/>.</summary>
[McpServerToolType]
internal sealed class WikiTools(DeskDbContext db, IHttpContextAccessor http, Changes changes)
{
    [McpServerTool(Name = "wiki_pages", Title = "Wiki pages", ReadOnly = true, Idempotent = true)]
    [Description("Every wiki page, by section then title: id, address (slug), title, section, whether it may be opened from the desk (a screen's QR code), and when and by whom it was last changed.")]
    public async Task<List<WikiPageSummary>> Pages()
    {
        Need(Permissions.WikiRead);
        return [.. (await db.WikiPages.AsNoTracking().OrderBy(p => p.Section).ThenBy(p => p.Title).ToListAsync()).Select(Wiki.Wiki.Summary)];
    }

    [McpServerTool(Name = "wiki_page", Title = "Read a wiki page", ReadOnly = true, Idempotent = true)]
    [Description("A wiki page's Markdown, by its address (slug). Its updatedAt is what save_wiki_page's baseUpdatedAt wants when changing it.")]
    public async Task<object> Page(string slug)
    {
        Need(Permissions.WikiRead);
        WikiPage page = await db.WikiPages.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug)
            ?? throw new McpException("There's no page at that address.");
        return new { page.Id, page.Slug, page.Title, page.Section, page.Body, page.DeskLink, page.UpdatedAt, page.UpdatedBy };
    }

    [McpServerTool(Name = "save_wiki_page", Title = "Write a wiki page", Idempotent = false)]
    [Description("""
        Adds a page (no id) or changes one (id). slug: its address, lower-case letters, digits and hyphens. body: Markdown (no raw
        HTML; tables, task lists and links work; link another page by its address, [Scenes](mixer-scenes), or a heading on
        it, [Scenes](mixer-scenes#sunday)). section: groups pages in the wiki's list, such as "Mixer" or "Livestream" (keep to
        the sections wiki_pages shows unless a new one is needed). deskLink: may be opened from the desk, by anyone holding a screen's QR code,
        without signing in, so never put passwords or stream keys in such a page: say where they are kept. When changing a
        page, pass baseUpdatedAt (its updatedAt from wiki_page): if someone changed it since, the save is refused instead of
        overwriting their edit. Every save is kept in the page's history.
        """)]
    public async Task<WikiPageSummary> Save(Guid? id, string slug, string title, string body, string section = "", bool deskLink = false, DateTimeOffset? baseUpdatedAt = null)
    {
        Need(Permissions.WikiEdit);
        (WikiPageView? page, string? problem, _) = await Wiki.Wiki.SaveAsync(db,
            new WikiPageRequest(id, slug, title, body, deskLink, baseUpdatedAt, section), Checklists.Checklists.Who(http.HttpContext!.User) + " (via an app)");
        if (page is null)
            throw new McpException(problem!);
        changes.Signal();
        return new WikiPageSummary(page.Id, page.Slug, page.Title, page.DeskLink, page.UpdatedAt, page.UpdatedBy, page.Section);
    }

    void Need(string permission)
    {
        if (http.HttpContext?.User.HasClaim(Permissions.ClaimType, permission) != true)
            throw new McpException($"This needs the {permission} permission, which the person who connected this app doesn't have.");
    }
}
