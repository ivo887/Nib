using System;
using System.Collections.Generic;
using Nib.Core.Geometry;
using Nib.Core.Model;

namespace Nib.Storage;

public sealed partial class NoteStore
{
    /// <summary>
    /// Text boxes and recognized handwriting that contain every word of the query, pages opened or changed last first.
    /// Compared in .NET rather than with SQL LIKE, which only ignores case for A to Z.
    /// </summary>
    public List<TextHit> SearchText(string query, int limit = 60)
    {
        var hits = new List<TextHit>();
        var tokens = TextSearch.Tokenize(query);
        if (tokens.Length == 0) return hits;
        var st = _db.Prepare("""
            SELECT p.id, p.title, n.name, s.name, s.color, t.id, t.plain, NULL, MAX(p.modified, IFNULL(p.opened, 0)) AS at
            FROM texts t
            JOIN pages p ON p.id = t.page_id AND p.deleted IS NULL
            JOIN sections s ON s.id = p.section_id AND s.deleted IS NULL
            JOIN notebooks n ON n.id = s.notebook_id AND n.deleted IS NULL
            WHERE length(t.plain) > 0
            UNION ALL
            SELECT p.id, p.title, n.name, s.name, s.color, 0, k.text, k.words, MAX(p.modified, IFNULL(p.opened, 0)) AS at
            FROM page_ink k
            JOIN pages p ON p.id = k.page_id AND p.deleted IS NULL
            JOIN sections s ON s.id = p.section_id AND s.deleted IS NULL
            JOIN notebooks n ON n.id = s.notebook_id AND n.deleted IS NULL
            WHERE length(k.text) > 0
            ORDER BY at DESC, 1, 6
            """);
        try
        {
            while (hits.Count < limit && st.Step())
            {
                string text = st.GetString(6) ?? "";
                if (!TextSearch.Matches(text, tokens)) continue;
                long textId = st.GetInt64(5);
                var (snippet, start, length) = TextSearch.Snippet(text, tokens);
                var area = textId == 0 ? InkWords.FindArea(InkWords.Decode(st.GetBlob(7)), tokens) : RectF.Empty;
                hits.Add(new TextHit(st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "", st.GetString(3) ?? "",
                    (uint)st.GetInt64(4), snippet, start, length, textId, area));
            }
        }
        finally { st.Reset(); }
        return hits;
    }

    // ---------------- recognized handwriting ----------------

    /// <summary>Pages whose ink changed since it was last recognized, most recently changed first.</summary>
    public List<long> PagesToRecognize(int limit)
    {
        var list = new List<long>();
        var st = _db.Prepare("""
            SELECT p.id FROM pages p
            JOIN sections s ON s.id = p.section_id AND s.deleted IS NULL
            JOIN notebooks n ON n.id = s.notebook_id AND n.deleted IS NULL
            LEFT JOIN page_ink k ON k.page_id = p.id
            WHERE p.deleted IS NULL AND (k.page_id IS NULL OR k.modified < p.modified)
              AND (k.page_id IS NOT NULL OR EXISTS (SELECT 1 FROM strokes x WHERE x.page_id = p.id))
            ORDER BY p.modified DESC LIMIT ?1
            """);
        st.Bind(1, limit);
        while (st.Step()) list.Add(st.GetInt64(0));
        st.Reset();
        return list;
    }

    /// <summary>When the page last changed (the value to hand back to <see cref="SetPageInk"/>), or 0.</summary>
    public long PageModifiedMs(long pageId)
    {
        var st = _db.Prepare("SELECT modified FROM pages WHERE id=?1");
        st.Bind(1, pageId);
        long m = st.Step() ? st.GetInt64(0) : 0;
        st.Reset();
        return m;
    }

    /// <summary>Forgets everything that was read (the feature was turned off, or another language was chosen).</summary>
    public void ClearPageInk() => _db.Prepare("DELETE FROM page_ink").Run();

    /// <summary>Stores what was read on the page as it was at <paramref name="modifiedMs"/>. A page deleted meanwhile is skipped.</summary>
    public void SetPageInk(long pageId, long modifiedMs, IReadOnlyList<InkWord> words)
    {
        if (PageModifiedMs(pageId) == 0) return;
        _db.Prepare("INSERT OR REPLACE INTO page_ink(page_id, modified, text, words) VALUES(?1,?2,?3,?4)")
            .Bind(1, pageId).Bind(2, modifiedMs).Bind(3, InkWords.Text(words)).Bind(4, InkWords.Encode(words)).Run();
    }
}
