using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;
using GSBC.ElvantoDisplay.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace GSBC.ElvantoDisplay.Server.Songs;

/// <summary>
/// The live songs, held in memory so a search of every word in every song answers in a millisecond and the phone gets only
/// the matches (the words of 700 songs are a few megabytes). Loaded on first use and after every copy.
/// </summary>
public sealed class SongLibrary(IServiceScopeFactory scopes)
{
    /// <summary>A song as searched: its words line by line, each with its normalised form.</summary>
    sealed record Entry(Guid Id, string Name, string Library, string Search, List<(string Line, string Norm)> Lines);

    volatile List<Entry>? _songs;
    readonly SemaphoreSlim _loading = new(1, 1);

    public async Task LoadAsync(DeskDbContext db, CancellationToken ct)
    {
        var rows = await db.Songs.AsNoTracking().Where(s => s.RemovedAt == null)
            .Select(s => new { s.Id, s.Name, s.Library, s.Content }).ToListAsync(ct);
        _songs = rows
            .Select(r =>
            {
                SongContent content = JsonSerializer.Deserialize<SongContent>(r.Content)!;
                List<(string, string)> lines = content.Groups.SelectMany(g => g.Slides).SelectMany(s => s.Split('\n'))
                    .Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().Select(l => (l, SongSearch.Normalise(l))).ToList();
                return new Entry(r.Id, r.Name, r.Library, SongSearch.Normalise(r.Name), lines);
            })
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    async Task<List<Entry>> SongsAsync(CancellationToken ct)
    {
        if (_songs is { } songs)
            return songs;
        await _loading.WaitAsync(ct);
        try
        {
            if (_songs is null)
            {
                using IServiceScope scope = scopes.CreateScope();
                await LoadAsync(scope.ServiceProvider.GetRequiredService<DeskDbContext>(), ct);
            }
            return _songs!;
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <summary>
    /// Songs with every searched word in the name or somewhere in the words: names starting with the search, other names, then
    /// songs with the words in them, each A to Z. A word
    /// matches the start of a word ("fount" finds "fountain", not "mountain"). The preview is the first line holding a word
    /// searched for, or the first line.
    /// </summary>
    public async Task<(List<SongSummary> Songs, List<string> Libraries, int Total)> SearchAsync(string? query, CancellationToken ct)
    {
        List<Entry> songs = await SongsAsync(ct);
        string[] terms = SongSearch.Terms(query);
        List<string> libraries = songs.Select(s => s.Library).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        if (terms.Length == 0)
            return (songs.Select(s => new SongSummary(s.Id, s.Name, s.Library, s.Lines.FirstOrDefault().Line)).ToList(), libraries, songs.Count);

        List<SongSummary> byName = [], byWords = [];
        foreach (Entry s in songs)
        {
            if (terms.All(t => SongSearch.Has(s.Search, t)))
            {
                byName.Add(new SongSummary(s.Id, s.Name, s.Library, s.Lines.FirstOrDefault().Line));
                continue;
            }
            // Every word somewhere in the song: in the name or any line.
            if (!terms.All(t => SongSearch.Has(s.Search, t) || s.Lines.Any(l => SongSearch.Has(l.Norm, t))))
                continue;
            // The line holding the most of the words, so "fountain flowing deep" shows the line with all three.
            string preview = s.Lines.MaxBy(l => terms.Count(t => SongSearch.Has(l.Norm, t))).Line;
            byWords.Add(new SongSummary(s.Id, s.Name, s.Library, preview));
        }
        // A name starting with what was typed first ("amazing grace" puts Amazing Grace before All Because of God's Amazing Grace).
        string typed = string.Join(' ', terms);
        byName = [.. byName.OrderBy(s => SongSearch.Normalise(s.Name).StartsWith(typed, StringComparison.Ordinal) ? 0 : 1)];   // stable: A to Z within
        return ([.. byName, .. byWords], libraries, songs.Count);
    }
}
