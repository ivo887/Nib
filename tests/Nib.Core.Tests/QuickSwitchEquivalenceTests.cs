using System;
using System.Collections.Generic;
using System.Linq;
using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>
/// The optimized palette ranking (precomputed sort keys, pooled buffer) must order pages exactly like the original
/// implementation. The reference below is the original algorithm verbatim plus the one intended change: a final
/// PageId tiebreak, so fully identical pages have a deterministic order instead of an arbitrary one.
/// </summary>
public class QuickSwitchEquivalenceTests
{
    private static List<PageSummary> Reference(IReadOnlyList<PageSummary> pages, string? query, bool onlyFavorites, bool sortByRecent)
    {
        var tokens = string.IsNullOrWhiteSpace(query) ? Array.Empty<string>() : query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scored = new List<(PageSummary Page, int Score)>();
        foreach (var p in pages)
        {
            if (onlyFavorites && !p.Favorite) continue;
            int score = 0;
            if (tokens.Length > 0)
            {
                bool all = true;
                foreach (var tok in tokens)
                {
                    if (p.DisplayTitle.StartsWith(tok, StringComparison.OrdinalIgnoreCase)) score += 300;
                    else if (p.DisplayTitle.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 200;
                    else if (p.SectionName.Contains(tok, StringComparison.OrdinalIgnoreCase) || p.NotebookName.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 100;
                    else { all = false; break; }
                }
                if (!all) continue;
            }
            if (p.Favorite) score += 20;
            scored.Add((p, score));
        }
        scored.Sort((a, b) =>
        {
            if (tokens.Length > 0) { int c = b.Score.CompareTo(a.Score); if (c != 0) return c; }
            if (sortByRecent)
            {
                int c = (b.Page.Opened ?? DateTimeOffset.MinValue).CompareTo(a.Page.Opened ?? DateTimeOffset.MinValue);
                if (c != 0) return c;
            }
            if (a.Page.Favorite != b.Page.Favorite) return b.Page.Favorite.CompareTo(a.Page.Favorite);
            int m = (b.Page.Opened ?? b.Page.Modified).CompareTo(a.Page.Opened ?? a.Page.Modified);
            if (m != 0) return m;
            int t = string.Compare(a.Page.DisplayTitle, b.Page.DisplayTitle, StringComparison.OrdinalIgnoreCase);
            return t != 0 ? t : a.Page.PageId.CompareTo(b.Page.PageId);
        });
        return scored.Select(s => s.Page).ToList();
    }

    [Fact]
    public void Optimized_ranking_matches_reference_on_randomized_inputs()
    {
        var rng = new Random(11);
        string[] words = { "Discrete", "discrete", "Calc", "calculus", "Java", "notes", "Notes", "", " ", "Relation", "poset", "ŞŽ ünïcode", "a", "A" };
        var t0 = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.FromHours(2));
        string[] queries = { null!, "", " ", "d", "dis", "discrete", "notes cal", "zzz", "a", "untitled", "section", "ü", "  java  notes " };
        for (int round = 0; round < 40; round++)
        {
            int n = rng.Next(0, 120);
            var pages = new List<PageSummary>(n);
            for (int i = 0; i < n; i++)
            {
                // Deliberately collide dates, titles and favorites so every comparer branch and tie path is exercised.
                var modified = t0.AddHours(rng.Next(0, 6));
                DateTimeOffset? opened = rng.Next(3) == 0 ? null : t0.AddHours(rng.Next(0, 6)).ToOffset(TimeSpan.FromHours(rng.Next(-5, 6)));
                pages.Add(new PageSummary(i, i % 5, i % 2, words[rng.Next(words.Length)] + " book", 0, "Section " + words[rng.Next(words.Length)], 0,
                    words[rng.Next(words.Length)] + (rng.Next(2) == 0 ? "" : " " + words[rng.Next(words.Length)]), 0, rng.Next(4) == 0, modified, opened));
            }
            foreach (var q in queries)
            foreach (bool fav in new[] { false, true })
            foreach (bool recent in new[] { false, true })
            {
                var expected = Reference(pages, q, fav, recent).Select(p => p.PageId).ToArray();
                var actual = QuickSwitchFilter.FilterPages(pages, q, fav, recent).Select(p => p.PageId).ToArray();
                Assert.Equal(expected, actual);
            }
        }
    }
}
