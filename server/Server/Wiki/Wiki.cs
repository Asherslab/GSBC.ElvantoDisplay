using System.Text.RegularExpressions;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Wiki;

/// <summary>
/// The wiki (docs/desk.md, "Wiki and signed links"): Markdown pages by address, every save kept as a revision. Rendering is
/// here so the web UI, the signed-link page and MCP all show a page the same way, and all of it safely.
/// </summary>
public static partial class Wiki
{
    public const int TitleMax = 100;
    public const int SlugMax = 60;
    public const int BodyMax = 100_000;

    // No raw HTML (shown as text), and only extensions that can't add attributes: Markdig's generic attributes
    // ({onclick=...}), part of its "advanced" set, would let a page run script.
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseEmphasisExtras()
        .UseListExtras()
        .UseAutoIdentifiers()
        .Build();

    static readonly string[] SafeSchemes = ["http", "https", "mailto", "tel"];

    /// <summary>A page's Markdown as HTML that is safe to show: no raw HTML, no script links.</summary>
    public static string Render(string markdown)
    {
        MarkdownDocument doc = Markdown.Parse(markdown, Pipeline);
        foreach (LinkInline link in doc.Descendants<LinkInline>())
            if (!SafeUrl(link.Url, link.IsImage))
                link.Url = "#";
        foreach (AutolinkInline link in doc.Descendants<AutolinkInline>())
            if (!SafeUrl(link.Url, false))
                link.Url = "#";
        return doc.ToHtml(Pipeline);
    }

    /// <summary>
    /// A link may go to http(s), mail or a phone number, or stay on this site (a relative address); a picture only to
    /// https or this site. Anything else (javascript:, data:, vbscript:) would run in the page.
    /// </summary>
    internal static bool SafeUrl(string? url, bool image)
    {
        if (string.IsNullOrEmpty(url))
            return true;
        // Browsers drop control characters and spaces inside a scheme ("java\tscript:"), so judge it without them.
        string bare = new([.. url.Where(c => c > ' ')]);
        int colon = bare.IndexOf(':');
        int slash = bare.IndexOfAny(['/', '?', '#']);
        if (colon < 0 || (slash >= 0 && slash < colon))
            return true;  // relative: no scheme
        string scheme = bare[..colon].ToLowerInvariant();
        return image ? scheme == "https" : SafeSchemes.Contains(scheme);
    }

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SlugPattern();

    /// <summary>A suggested address from a title: "Mixer: before the service" is "mixer-before-the-service".</summary>
    public static string SlugFrom(string title)
    {
        string s = Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > SlugMax ? s[..SlugMax].TrimEnd('-') : s;
    }

    public static WikiPageView View(WikiPage p) => new(p.Id, p.Slug, p.Title, p.Body, Render(p.Body), p.DeskLink, p.UpdatedAt, p.UpdatedBy);

    public static WikiPageSummary Summary(WikiPage p) => new(p.Id, p.Slug, p.Title, p.DeskLink, p.UpdatedAt, p.UpdatedBy);

    /// <summary>Adds a page (no Id) or changes one: the saved page, or the problem and its HTTP status.</summary>
    public static async Task<(WikiPageView? Page, string? Problem, int Status)> SaveAsync(DeskDbContext db, WikiPageRequest r, string who)
    {
        string title = string.Join(' ', (r.Title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string slug = (r.Slug ?? "").Trim().ToLowerInvariant();
        string body = (r.Body ?? "").Replace("\r\n", "\n").TrimEnd();
        string? problem =
            title.Length == 0 ? "Give the page a title."
            : title.Length > TitleMax ? $"Keep the title to {TitleMax} characters."
            : slug.Length == 0 ? "Give the page an address."
            : slug.Length > SlugMax || !SlugPattern().IsMatch(slug) ? "The address is lower-case letters, digits and hyphens, such as mixer-setup."
            : slug == "new" ? "\"new\" is taken by the new page form. Choose another address."
            : body.Length > BodyMax ? $"Keep the page to {BodyMax / 1000}k characters."
            : null;
        if (problem is not null)
            return (null, problem, StatusCodes.Status400BadRequest);

        WikiPage? page = null;
        if (r.Id is { } id)
        {
            page = await db.WikiPages.FindAsync(id);
            if (page is null)
                return (null, "That page no longer exists.", StatusCodes.Status404NotFound);
            if (r.BaseUpdatedAt is { } basis && basis != page.UpdatedAt)
                return (null, $"{page.UpdatedBy} changed this page at {page.UpdatedAt:HH:mm} since you opened it. Copy your text, reload, and apply it again.",
                    StatusCodes.Status409Conflict);
        }
        if (await db.WikiPages.AnyAsync(p => p.Slug == slug && p.Id != (r.Id ?? Guid.Empty)))
            return (null, $"Another page already has the address {slug}.", StatusCodes.Status409Conflict);

        // Postgres keeps microseconds: store what it will give back, so the editor's BaseUpdatedAt compares equal.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        now = new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero);
        page ??= db.WikiPages.Add(new WikiPage { Id = Guid.CreateVersion7() }).Entity;
        page.Slug = slug;
        page.Title = title;
        page.Body = body;
        page.DeskLink = r.DeskLink;
        page.UpdatedAt = now;
        page.UpdatedBy = who;
        db.WikiRevisions.Add(new WikiRevision { Id = Guid.CreateVersion7(), PageId = page.Id, Title = title, Body = body, At = now, By = who });
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return (null, $"Another page already has the address {slug}.", StatusCodes.Status409Conflict);
        }
        return (View(page), null, StatusCodes.Status200OK);
    }
}
