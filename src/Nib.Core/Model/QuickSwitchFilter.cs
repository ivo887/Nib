using System;
using System.Collections.Generic;

namespace Nib.Core.Model;

/// <summary>
/// Pure search & ranking helper for the Ctrl+K Quick-Switch palette across pages, recent, favorites, and tags.
/// </summary>
public static class QuickSwitchFilter
{
    /// <summary>Precomputed sort keys: the comparer used to re-derive DisplayTitle and unwrap nullable dates on every compare.</summary>
    private struct Ranked
    {
        public PageSummary Page;
        public string Title;
        public int Score;
        public long RecentTicks;   // Opened, or MinValue (Recent tab)
        public long ActivityTicks; // Opened ?? Modified
        public bool Favorite;
    }

    /// <summary>Sorts 4-byte indices into the key array (moving 48-byte structs made the sort slower than the original).</summary>
    private sealed class RankComparer : IComparer<int>
    {
        public bool ByScore, ByRecent;
        public Ranked[] Keys = Array.Empty<Ranked>();
        public int Compare(int ia, int ib)
        {
            ref readonly Ranked a = ref Keys[ia];
            ref readonly Ranked b = ref Keys[ib];
            if (ByScore)
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
            }
            if (ByRecent)
            {
                int cmp = b.RecentTicks.CompareTo(a.RecentTicks);
                if (cmp != 0) return cmp;
            }
            if (a.Favorite != b.Favorite) return b.Favorite.CompareTo(a.Favorite);
            int mcmp = b.ActivityTicks.CompareTo(a.ActivityTicks);
            if (mcmp != 0) return mcmp;
            int t = string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            // Final tiebreak makes the order deterministic (identical pages used to come back in arbitrary order).
            return t != 0 ? t : a.Page.PageId.CompareTo(b.Page.PageId);
        }
    }

    [ThreadStatic] private static RankComparer? t_comparer;

    public static List<PageSummary> FilterPages(
        IReadOnlyList<PageSummary> pages,
        string? query,
        bool onlyFavorites = false,
        bool sortByRecent = false)
    {
        var tokens = Tokenize(query);
        var pool = System.Buffers.ArrayPool<Ranked>.Shared;
        var scored = pool.Rent(Math.Max(1, pages.Count));
        var order = System.Buffers.ArrayPool<int>.Shared.Rent(Math.Max(1, pages.Count));
        int count = 0;
        RankComparer? cmp = null;
        try
        {
            for (int i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                if (onlyFavorites && !p.Favorite) continue;

                string title = p.DisplayTitle; // computed once per page, not once per comparison
                int score = 0;
                if (tokens.Length > 0)
                {
                    string nb = p.NotebookName;
                    string sec = p.SectionName;
                    bool allMatch = true;
                    for (int t = 0; t < tokens.Length; t++)
                    {
                        string tok = tokens[t];
                        if (title.StartsWith(tok, StringComparison.OrdinalIgnoreCase)) score += 300;
                        else if (title.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 200;
                        else if (sec.Contains(tok, StringComparison.OrdinalIgnoreCase) || nb.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 100;
                        else { allMatch = false; break; }
                    }
                    if (!allMatch) continue;
                }
                if (p.Favorite) score += 20;
                scored[count++] = new Ranked
                {
                    Page = p,
                    Title = title,
                    Score = score,
                    RecentTicks = (p.Opened ?? DateTimeOffset.MinValue).UtcTicks,
                    ActivityTicks = (p.Opened ?? p.Modified).UtcTicks,
                    Favorite = p.Favorite,
                };
            }

            for (int i = 0; i < count; i++) order[i] = i;
            cmp = t_comparer ??= new RankComparer();
            cmp.ByScore = tokens.Length > 0;
            cmp.ByRecent = sortByRecent;
            cmp.Keys = scored;
            Array.Sort(order, 0, count, cmp);

            var result = new List<PageSummary>(count);
            for (int i = 0; i < count; i++) result.Add(scored[order[i]].Page);
            return result;
        }
        finally
        {
            if (cmp is not null) cmp.Keys = Array.Empty<Ranked>();
            System.Buffers.ArrayPool<int>.Shared.Return(order);
            pool.Return(scored, clearArray: true); // drop page references so pooled arrays never keep pages alive
        }
    }

    public static List<TagItem> FilterTags(
        IReadOnlyList<TagItem> tags,
        IReadOnlyDictionary<int, TagDefinition> defs,
        string? query)
    {
        var tokens = Tokenize(query);
        if (tokens.Length == 0) return new List<TagItem>(tags);

        var result = new List<TagItem>(tags.Count);
        for (int i = 0; i < tags.Count; i++)
        {
            var item = tags[i];
            string tagName = defs.TryGetValue(item.TagId, out var def) ? def.Name : "Tag";
            bool ok = true;
            for (int t = 0; t < tokens.Length; t++)
            {
                string tok = tokens[t];
                if (!tagName.Contains(tok, StringComparison.OrdinalIgnoreCase)
                    && !item.Snippet.Contains(tok, StringComparison.OrdinalIgnoreCase)
                    && !item.PageTitle.Contains(tok, StringComparison.OrdinalIgnoreCase)
                    && !item.SectionName.Contains(tok, StringComparison.OrdinalIgnoreCase)
                    && !item.NotebookName.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    ok = false;
                    break;
                }
            }
            if (ok) result.Add(item);
        }
        return result;
    }

    private static string[] Tokenize(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
