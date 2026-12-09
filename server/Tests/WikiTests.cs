using System.Net;
using System.Net.Http.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using GSBC.ElvantoDisplay.Server.Wiki;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GSBC.ElvantoDisplay.Tests;

/// <summary>Wiki pages through the web UI's API, their rendering, and the signed links a screen's QR code opens.</summary>
public sealed class WikiTests(DeskFactory desk) : IClassFixture<DeskFactory>
{
    // An address of its own per test: the tests share one database.
    readonly string Slug = "mixer-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task A_page_is_written_changed_and_kept_with_its_history_and_a_stale_edit_is_refused()
    {
        HttpClient editor = await desk.SignedInAsync(Permissions.WikiRead, Permissions.WikiEdit);
        WikiPageView page = await (await Post(editor, "/api/wiki/pages",
            new WikiPageRequest(null, Slug, "Mixer:  before the service", "## Steps\n\n1. Desk **on**.\n", false))).JsonAsync<WikiPageView>();
        Assert.Equal("Mixer: before the service", page.Title);
        Assert.Contains("<strong>on</strong>", page.Html);
        Assert.Contains(await (await editor.GetAsync("/api/wiki")).JsonAsync<List<WikiPageSummary>>(), p => p.Slug == Slug);

        WikiPageView changed = await (await Post(editor, "/api/wiki/pages",
            new WikiPageRequest(page.Id, Slug, page.Title, "Desk on, scene 4.", false, page.UpdatedAt))).JsonAsync<WikiPageView>();
        Assert.Equal("Desk on, scene 4.", (await (await editor.GetAsync($"/api/wiki/pages/{Slug}")).JsonAsync<WikiPageView>()).Body);

        // Saved again from the first version's screen: someone else's change would be lost, so it's refused.
        Assert.Equal(HttpStatusCode.Conflict, (await Post(editor, "/api/wiki/pages",
            new WikiPageRequest(page.Id, Slug, page.Title, "Old text", false, page.UpdatedAt))).StatusCode);
        // From the current one it goes through.
        (await Post(editor, "/api/wiki/pages", new WikiPageRequest(page.Id, Slug, page.Title, "Newer", false, changed.UpdatedAt))).EnsureSuccessStatusCode();

        List<WikiRevisionView> history = await (await editor.GetAsync($"/api/wiki/pages/{Slug}/history")).JsonAsync<List<WikiRevisionView>>();
        Assert.Equal(3, history.Count);
        WikiRevisionView first = await (await editor.GetAsync($"/api/wiki/revisions/{history[^1].Id}")).JsonAsync<WikiRevisionView>();
        Assert.Equal("## Steps\n\n1. Desk **on**.", first.Body);

        // Another page can't take the address.
        Assert.Equal(HttpStatusCode.Conflict, (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug, "Copy", "", false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, "Not An Address", "x", "", false))).StatusCode);
    }

    [Fact]
    public async Task Reading_and_writing_need_their_permissions()
    {
        HttpClient reader = await desk.SignedInAsync(Permissions.WikiRead);
        HttpClient nobody = await desk.SignedInAsync();
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/wiki")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/wiki")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(reader, "/api/wiki/pages", new WikiPageRequest(null, Slug, "Mine", "", false))).StatusCode);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>", "&lt;script&gt;")]
    [InlineData("[click](javascript:alert(1))", "href=\"#\"")]
    [InlineData("[click](<java\tscript:alert(1)>)", "href=\"#\"")]
    [InlineData("[click](JaVaScRiPt:alert(1))", "href=\"#\"")]
    [InlineData("[click](&#106;avascript:alert(1))", "href=\"#\"")]
    [InlineData("[click][x]\n\n[x]: javascript:alert(1)", "href=\"#\"")]
    [InlineData("<javascript:alert(1)>", "href=\"#\"")]
    [InlineData("![x](data:image/svg+xml;base64,PHN2Zz4=)", "src=\"#\"")]
    [InlineData("text {onclick=alert(1)}", "{onclick=alert(1)}")]
    [InlineData("[ok](https://example.com/a)", "href=\"https://example.com/a\"")]
    [InlineData("[ok](other-page)", "href=\"/wiki/other-page\"")]
    public void A_page_never_renders_script(string markdown, string expected)
    {
        string html = Wiki.Render(markdown);
        Assert.Contains(expected, html);
        Assert.DoesNotMatch("(href|src)=\"[^\"]*(?i:script|data):", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain(" onclick=", html);
    }

    [Fact]
    public async Task A_signed_link_opens_only_a_desk_page_and_only_until_it_expires()
    {
        HttpClient editor = await desk.SignedInAsync(Permissions.WikiRead, Permissions.WikiEdit);
        WikiPageView page = await (await Post(editor, "/api/wiki/pages",
            new WikiPageRequest(null, Slug, "Mixer setup", "Load scene **Sunday**.", true))).JsonAsync<WikiPageView>();
        WikiLinks links = desk.Services.GetRequiredService<WikiLinks>();
        string url = await links.UrlAsync(page.Id);
        Assert.StartsWith(DeskFactory.PublicUrl.TrimEnd('/') + "/g/", url);
        Assert.True(url.Length < 100, url);  // a coarse QR code, easy to scan off the screen
        string path = new Uri(url).AbsolutePath;

        HttpResponseMessage open = await desk.Client().GetAsync(path);  // no sign-in
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        string html = await open.Content.ReadAsStringAsync();
        Assert.Contains("<strong>Sunday</strong>", html);
        Assert.Equal("no-referrer", open.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("default-src 'none'", open.Headers.GetValues("Content-Security-Policy").Single());

        // Tampered with, or for another page: refused.
        // The token's first character: every bit of it counts (base64url's last character has spare bits, so changing
        // it can decode to the same token).
        int at = path.IndexOf("/g/", StringComparison.Ordinal) + 3;
        string tampered = path[..at] + (path[at] == 'A' ? 'Q' : 'A') + path[(at + 1)..];
        Assert.Equal(HttpStatusCode.NotFound, (await desk.Client().GetAsync(tampered)).StatusCode);
        // Expired: made 19 hours ago.
        string old = new Uri(await links.UrlAsync(page.Id, DateTimeOffset.UtcNow.AddHours(-19))).AbsolutePath;
        Assert.Equal(HttpStatusCode.NotFound, (await desk.Client().GetAsync(old)).StatusCode);
        // No longer open to the desk: every link to it closes.
        (await Post(editor, "/api/wiki/pages", new WikiPageRequest(page.Id, Slug, page.Title, page.Body, false, page.UpdatedAt))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await desk.Client().GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData("[Scenes](mixer-scenes)", "href=\"/wiki/mixer-scenes\"")]
    [InlineData("[Sunday](mixer-scenes#sunday)", "href=\"/wiki/mixer-scenes#sunday\"")]
    [InlineData("[Scenes](/wiki/mixer-scenes)", "href=\"/wiki/mixer-scenes\"")]
    [InlineData("[Below](#steps)", "href=\"/wiki/this-page#steps\"")]
    [InlineData("[Manual](manual.pdf)", "href=\"manual.pdf\"")]
    public void A_link_to_another_page_is_its_address(string markdown, string expected) =>
        Assert.Contains(expected, Wiki.Render(markdown, new Wiki.Links("this-page")));

    [Fact]
    public async Task Pages_are_filed_by_section()
    {
        HttpClient editor = await desk.SignedInAsync(Permissions.WikiRead, Permissions.WikiEdit);
        WikiPageView page = await (await Post(editor, "/api/wiki/pages",
            new WikiPageRequest(null, Slug, "Scenes", "", false, null, "  Mixer   desk "))).JsonAsync<WikiPageView>();
        Assert.Equal("Mixer desk", page.Section);
        Assert.Equal("Mixer desk", (await (await editor.GetAsync("/api/wiki")).JsonAsync<List<WikiPageSummary>>()).Single(p => p.Slug == Slug).Section);
    }

    // The smallest PNG: one transparent pixel.
    static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [Fact]
    public async Task A_picture_is_shown_to_readers_and_on_a_desk_page_only_if_that_page_shows_it()
    {
        HttpClient editor = await desk.SignedInAsync(Permissions.WikiRead, Permissions.WikiEdit);
        WikiFileView file = await (await Upload(editor, Png, "Desk Layout.png")).JsonAsync<WikiFileView>();
        Assert.Equal($"/wiki-files/{file.Id}/desk-layout.png", file.Url);
        Assert.Equal($"![desk layout]({file.Url})", file.Markdown);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(editor, "<svg onload=alert(1)>"u8.ToArray(), "x.png")).StatusCode);

        HttpResponseMessage got = await editor.GetAsync(file.Url);
        Assert.Equal((HttpStatusCode.OK, "image/png"), (got.StatusCode, got.Content.Headers.ContentType?.MediaType));
        Assert.Equal(Png, await got.Content.ReadAsByteArrayAsync());
        Assert.Contains("private", got.Headers.CacheControl!.ToString());
        Assert.NotEqual(HttpStatusCode.OK, (await desk.Client().GetAsync(file.Url)).StatusCode);

        // A desk page that shows it, linking another desk page and a page that isn't open to the desk.
        string other = Slug + "-other", closed = Slug + "-closed";
        await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, other, "Other", "x", true));
        await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, closed, "Closed", "x", false));
        WikiPageView page = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug, "Layout",
            $"{file.Markdown}\n\n[Other]({other}) and [Closed]({closed})", true))).JsonAsync<WikiPageView>();
        WikiLinks links = desk.Services.GetRequiredService<WikiLinks>();
        string path = new Uri(await links.UrlAsync(page.Id)).AbsolutePath;
        string html = await desk.Client().GetStringAsync(path);
        Assert.Contains($"src=\"{path}/files/{file.Id}\"", html);
        Assert.Contains("href=\"" + await links.UrlAsync((await (await editor.GetAsync($"/api/wiki/pages/{other}")).JsonAsync<WikiPageView>()).Id) + "\"", html);
        Assert.Contains($"href=\"/wiki/{closed}\"", html);
        Assert.Equal(HttpStatusCode.OK, (await desk.Client().GetAsync($"{path}/files/{file.Id}")).StatusCode);

        // Another picture, not on that page: not through its link.
        WikiFileView elsewhere = await (await Upload(editor, Png, "other.png")).JsonAsync<WikiFileView>();
        Assert.Equal(HttpStatusCode.NotFound, (await desk.Client().GetAsync($"{path}/files/{elsewhere.Id}")).StatusCode);
    }

    [Fact]
    public async Task Pictures_no_page_or_version_uses_are_removed_after_a_day()
    {
        HttpClient editor = await desk.SignedInAsync(Permissions.WikiRead, Permissions.WikiEdit);
        WikiFileView kept = await (await Upload(editor, Png, "kept.png")).JsonAsync<WikiFileView>();
        WikiFileView earlier = await (await Upload(editor, Png, "earlier.png")).JsonAsync<WikiFileView>();
        WikiFileView unused = await (await Upload(editor, Png, "unused.png")).JsonAsync<WikiFileView>();
        WikiFileView removedPage = await (await Upload(editor, Png, "gone.png")).JsonAsync<WikiFileView>();
        // "earlier" only in the page's first version; "gone" only on a page then removed.
        WikiPageView page = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug, "Pictures", earlier.Markdown, false))).JsonAsync<WikiPageView>();
        await Post(editor, "/api/wiki/pages", new WikiPageRequest(page.Id, Slug, "Pictures", kept.Markdown.ToUpperInvariant(), false, page.UpdatedAt));
        WikiPageView doomed = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug + "-x", "Doomed", removedPage.Markdown, false))).JsonAsync<WikiPageView>();
        (await Post(editor, "/api/wiki/pages/remove", new TaskIdRequest(doomed.Id))).EnsureSuccessStatusCode();

        using IServiceScope scope = desk.Services.CreateScope();
        DeskDbContext db = scope.ServiceProvider.GetRequiredService<DeskDbContext>();
        // Within the day's grace, nothing goes.
        await WikiCleanup.RemoveUnusedAsync(db, DateTimeOffset.UtcNow - WikiCleanup.Grace);
        Assert.Equal(4, await db.WikiFiles.CountAsync(f => new[] { kept.Id, earlier.Id, unused.Id, removedPage.Id }.Contains(f.Id)));
        // After it: the unused one and the removed page's go; one in a page (in any case) or in its history stays.
        await WikiCleanup.RemoveUnusedAsync(db, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal([kept.Id, earlier.Id], (await db.WikiFiles.Where(f => new[] { kept.Id, earlier.Id, unused.Id, removedPage.Id }.Contains(f.Id))
            .Select(f => f.Id).ToListAsync()).OrderBy(id => id == kept.Id ? 0 : 1));
    }

    [Fact]
    public async Task A_renamed_page_is_still_found_at_its_old_address_until_another_page_takes_it()
    {
        HttpClient editor = await desk.SignedInAsync(Permissions.WikiRead, Permissions.WikiEdit);
        string renamed = Slug + "-new";
        WikiPageView page = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug, "Scenes", "x", true))).JsonAsync<WikiPageView>();
        page = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(page.Id, renamed, "Scenes", "x", true, page.UpdatedAt))).JsonAsync<WikiPageView>();
        Assert.Equal(renamed, (await (await editor.GetAsync($"/api/wiki/pages/{Slug}")).JsonAsync<WikiPageView>()).Slug);

        // From the desk, a link by the old address opens the page through its own signed link.
        WikiPageView linking = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug + "-from", "From", $"[Scenes]({Slug})", true))).JsonAsync<WikiPageView>();
        WikiLinks links = desk.Services.GetRequiredService<WikiLinks>();
        string html = await desk.Client().GetStringAsync(new Uri(await links.UrlAsync(linking.Id)).AbsolutePath);
        Assert.Contains("href=\"" + await links.UrlAsync(page.Id) + "\"", html);

        // A new page may take the old address; then it's that page's.
        WikiPageView taker = await (await Post(editor, "/api/wiki/pages", new WikiPageRequest(null, Slug, "Other", "y", false))).JsonAsync<WikiPageView>();
        Assert.Equal(taker.Id, (await (await editor.GetAsync($"/api/wiki/pages/{Slug}")).JsonAsync<WikiPageView>()).Id);
    }

    static Task<HttpResponseMessage> Upload(HttpClient client, byte[] bytes, string name)
    {
        var content = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } };
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/wiki/files") { Content = content };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }

    static Task<HttpResponseMessage> Post(HttpClient client, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", DeskFactory.PublicUrl);
        return client.SendAsync(request);
    }
}
