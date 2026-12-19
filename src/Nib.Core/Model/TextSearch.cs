using System;
using System.Collections.Generic;

namespace Nib.Core.Model;

/// <summary>A place in the notes that contains the searched words.</summary>
/// <param name="Snippet">One line around the first match.</param>
/// <param name="TextId">The text box it is in, 0 for handwriting.</param>
public sealed record TextHit(
    long PageId, string PageTitle, string NotebookName, string SectionName, uint SectionColor,
    string Snippet, int MatchStart, int MatchLength, long TextId, Geometry.RectF Area)
{
    public bool IsInk => TextId == 0;
    public string DisplayTitle => string.IsNullOrWhiteSpace(PageTitle) ? "Untitled page" : PageTitle;
}

/// <summary>Word matching for the search in typed and handwritten text: every word has to occur, in any order, ignoring case.</summary>
public static class TextSearch
{
    public const int SnippetLength = 90;
    /// <summary>Shorter queries match nearly everything.</summary>
    public const int MinQueryLength = 2;

    public static string[] Tokenize(string? query) =>
        string.IsNullOrWhiteSpace(query) || query.Trim().Length < MinQueryLength
            ? Array.Empty<string>()
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static bool Matches(string text, string[] tokens)
    {
        if (tokens.Length == 0) return false;
        foreach (string t in tokens)
            if (!text.Contains(t, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>One line of at most about <see cref="SnippetLength"/> characters around the first match of the first word, and where the match sits in it.</summary>
    public static (string Snippet, int Start, int Length) Snippet(string text, string[] tokens)
    {
        int at = -1, len = 0;
        foreach (string t in tokens)
        {
            int i = text.IndexOf(t, StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && (at < 0 || i < at)) { at = i; len = t.Length; }
        }
        if (at < 0) return (OneLine(text[..Math.Min(text.Length, SnippetLength)]), 0, 0);

        int lineStart = at == 0 ? 0 : text.LastIndexOf('\n', at - 1) + 1;
        int lineEnd = text.IndexOf('\n', at + len);
        if (lineEnd < 0) lineEnd = text.Length;
        int from = lineStart, to = lineEnd;
        if (to - from > SnippetLength)
        {
            from = Math.Max(lineStart, at - SnippetLength / 3);
            if (from > lineStart)
            {
                int space = text.IndexOf(' ', from, at - from);
                if (space >= 0) from = space + 1;
                else if (char.IsLowSurrogate(text[from])) from++;
            }
            to = Math.Min(lineEnd, Math.Max(from + SnippetLength, at + len));
            if (to < lineEnd && char.IsLowSurrogate(text[to])) to--;
        }
        string head = from > lineStart ? "…" : "", tail = to < lineEnd ? "…" : "";
        return (head + OneLine(text[from..to]) + tail, head.Length + at - from, len);
    }

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
