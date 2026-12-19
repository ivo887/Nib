using System;
using System.Collections.Generic;
using Nib.Core.Model;

namespace Nib.Storage;

public sealed partial class NoteStore
{
    /// <summary>
    /// The recycle bin, newest first. Something deleted inside a deleted notebook or section is not listed on its own: it
    /// comes back into view once its container is restored.
    /// </summary>
    public List<DeletedItem> ListDeleted()
    {
        var list = new List<DeletedItem>();
        var st = _db.Prepare("""
            SELECT 0, n.id, n.name, '', n.color, n.deleted,
                   (SELECT COUNT(*) FROM pages p JOIN sections s ON s.id = p.section_id WHERE s.notebook_id = n.id)
            FROM notebooks n WHERE n.deleted IS NOT NULL
            UNION ALL
            SELECT 1, s.id, s.name, n.name, s.color, s.deleted, (SELECT COUNT(*) FROM pages p WHERE p.section_id = s.id)
            FROM sections s JOIN notebooks n ON n.id = s.notebook_id
            WHERE s.deleted IS NOT NULL AND n.deleted IS NULL
            UNION ALL
            SELECT 2, p.id, p.title, n.name || ' › ' || s.name, s.color, p.deleted, 1
            FROM pages p JOIN sections s ON s.id = p.section_id JOIN notebooks n ON n.id = s.notebook_id
            WHERE p.deleted IS NOT NULL AND s.deleted IS NULL AND n.deleted IS NULL
            ORDER BY 6 DESC, 2 DESC
            """);
        while (st.Step())
            list.Add(new DeletedItem((DeletedKind)st.GetInt32(0), st.GetInt64(1), st.GetString(2) ?? "", st.GetString(3) ?? "",
                (uint)st.GetInt64(4), FromMs(st.GetInt64(5)), st.GetInt32(6)));
        st.Reset();
        return list;
    }

    /// <summary>Puts an entry back where it was. Returns a page of it to open, or null if it holds none.</summary>
    public long? RestoreDeleted(DeletedKind kind, long id)
    {
        long? open = null;
        _db.InTransaction(() =>
        {
            _db.Prepare($"UPDATE {TableOf(kind)} SET deleted=NULL WHERE id=?1").Bind(1, id).Run();
            if (kind == DeletedKind.Page) ClampRestoredLevel(id);
            open = FirstPageOf(kind, id);
        });
        return open;
    }

    private long? FirstPageOf(DeletedKind kind, long id)
    {
        var st = _db.Prepare($"""
            SELECT p.id FROM pages p
            JOIN sections s ON s.id = p.section_id AND s.deleted IS NULL
            JOIN notebooks n ON n.id = s.notebook_id AND n.deleted IS NULL
            WHERE p.deleted IS NULL AND {(kind switch { DeletedKind.Notebook => "n.id", DeletedKind.Section => "s.id", _ => "p.id" })}=?1
            ORDER BY s.sort, p.sort LIMIT 1
            """);
        st.Bind(1, id);
        long? page = st.Step() ? st.GetInt64(0) : null;
        st.Reset();
        return page;
    }

    /// <summary>The page it was a subpage of may be gone: a page is at most one level below the page above it.</summary>
    private void ClampRestoredLevel(long id)
    {
        if (GetPageInfo(id) is not { } info) return;
        var pages = ListPages(info.SectionId);
        int idx = pages.FindIndex(p => p.Id == id);
        int max = idx <= 0 ? 0 : Math.Min(PageInfo.MaxLevel, pages[idx - 1].Level + 1);
        if (info.Level > max) SetPageLevel(id, max);
    }

    /// <summary>Deletes a recycle bin entry and everything in it for good. Something that is not in the bin is left alone.</summary>
    public bool PurgeDeleted(DeletedKind kind, long id)
    {
        bool gone = false;
        _db.InTransaction(() =>
        {
            _db.Prepare($"DELETE FROM {TableOf(kind)} WHERE id=?1 AND deleted IS NOT NULL").Bind(1, id).Run();
            gone = _db.Changes > 0;
        });
        return gone;
    }

    /// <summary>Empties the bin of everything deleted before <paramref name="cutoff"/> (null: all of it). Returns how many entries went.</summary>
    public int PurgeDeletedBefore(DateTimeOffset? cutoff)
    {
        int count = 0;
        long before = cutoff?.ToUnixTimeMilliseconds() ?? long.MaxValue;
        _db.InTransaction(() =>
        {
            foreach (string table in new[] { "pages", "sections", "notebooks" })
            {
                _db.Prepare($"DELETE FROM {table} WHERE deleted IS NOT NULL AND deleted < ?1").Bind(1, before).Run();
                count += _db.Changes;
            }
        });
        return count;
    }

    private const string BinSinceKey = "recycle_bin_since";

    /// <summary>
    /// The daily clean-up: drops what has been in the bin for more than <paramref name="days"/> days (0: never). The days are
    /// counted from the first run with a recycle bin at the earliest, so nothing disappears before there was a way to see it.
    /// </summary>
    public int AutoPurge(DateTimeOffset now, int days)
    {
        if (!long.TryParse(GetMeta(BinSinceKey), out long since))
        {
            SetMeta(BinSinceKey, now.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return 0;
        }
        if (days <= 0) return 0;
        var cutoff = now.AddDays(-days);
        return since > cutoff.ToUnixTimeMilliseconds() ? 0 : PurgeDeletedBefore(cutoff);
    }

    /// <summary>
    /// Drops picture and PDF data nothing refers to any more. Only at startup, before a page is open: while Nib runs, undo can
    /// still bring a deleted picture back.
    /// </summary>
    public int PurgeUnusedAssets()
    {
        _db.Prepare("""
            DELETE FROM assets
            WHERE id NOT IN (SELECT asset FROM images)
              AND id NOT IN (SELECT asset FROM snippet_items WHERE asset IS NOT NULL)
            """).Run();
        return _db.Changes;
    }

    private static string TableOf(DeletedKind kind) => kind switch
    {
        DeletedKind.Notebook => "notebooks",
        DeletedKind.Section => "sections",
        _ => "pages",
    };
}
