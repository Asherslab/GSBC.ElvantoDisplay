using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GSBC.ElvantoDisplay.Contracts;

/// <summary>
/// How the song library matches a search, shared so the server's search and the web UI's highlighting agree. A searched
/// word matches the start of a word in the name or the words ("fount" finds "fountain", not "mountain").
/// </summary>
public static class SongSearch
{
    /// <summary>The searched words, normalised.</summary>
    public static string[] Terms(string? query) => Normalise(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A searched word at the start of a word in the text (both normalised: words separated by single spaces).</summary>
    public static bool Has(string text, string term)
    {
        for (int i = text.IndexOf(term, StringComparison.Ordinal); i >= 0; i = text.IndexOf(term, i + 1, StringComparison.Ordinal))
            if (i == 0 || text[i - 1] == ' ')
                return true;
        return false;
    }

    /// <summary>A line cut into runs, each marked when it is a word starting with a searched word, for showing those in bold.</summary>
    public static IEnumerable<(string Text, bool Hit)> Split(string line, string[] terms)
    {
        foreach (Match m in Regex.Matches(line, @"\S+|\s+"))
            yield return (m.Value, terms.Length > 0 && !char.IsWhiteSpace(m.Value[0]) && terms.Any(t => Has(Normalise(m.Value), t)));
    }

    /// <summary>
    /// Lower case without accents, apostrophes dropped (ProPresenter's curly ones and typed straight ones alike, so "He's" is
    /// found by "hes" and "he's"), a comma or full stop between digits dropped ("10,000" by "10000"), other punctuation as
    /// spaces. Words separated by single spaces.
    /// </summary>
    public static string Normalise(string text)
    {
        string t = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(t.Length);
        for (int i = 0; i < t.Length; i++)
        {
            char ch = t[i];
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark || ch is '\'' or '’' or '‘' or 'ʼ')
                continue;
            if (ch is ',' or '.' && i > 0 && i + 1 < t.Length && char.IsDigit(t[i - 1]) && char.IsDigit(t[i + 1]))
                continue;
            char c = char.ToLowerInvariant(ch);
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
        }
        return sb.ToString().TrimEnd();
    }
}
