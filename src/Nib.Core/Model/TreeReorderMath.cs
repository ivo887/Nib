using System.Collections.Generic;

namespace Nib.Core.Model;

/// <summary>
/// Pure sibling-ordering operations used when dragging notebooks, sections, and pages in the navigator tree.
/// </summary>
public static class TreeReorderMath
{
    public static List<long>? ReorderIds(IReadOnlyList<long> ids, long draggedId, long targetId, bool insertAfter)
    {
        if (draggedId == targetId) return null;
        int src = IndexOf(ids, draggedId);
        int dst = IndexOf(ids, targetId);
        if (src < 0 || dst < 0) return null;

        var list = new List<long>(ids);
        list.RemoveAt(src);

        int targetIdx = list.IndexOf(targetId);
        int insertIdx = insertAfter ? targetIdx + 1 : targetIdx;
        list.Insert(insertIdx, draggedId);

        if (SequenceEquals(list, ids)) return null;
        return list;
    }

    public static List<long> InsertIntoList(IReadOnlyList<long> targetSiblingIds, long movedId, long? targetSiblingId, bool insertAfter)
    {
        var list = new List<long>(targetSiblingIds.Count + 1);
        for (int i = 0; i < targetSiblingIds.Count; i++)
            if (targetSiblingIds[i] != movedId) list.Add(targetSiblingIds[i]);

        if (targetSiblingId is { } target)
        {
            int idx = list.IndexOf(target);
            if (idx >= 0)
            {
                list.Insert(insertAfter ? idx + 1 : idx, movedId);
                return list;
            }
        }
        list.Add(movedId);
        return list;
    }

    public static bool IsDescendantPage(IReadOnlyList<(long Id, int Level)> pages, long parentId, long candidateId)
    {
        int src = IndexOfPage(pages, parentId);
        if (src < 0) return false;
        int parentLevel = pages[src].Level;
        for (int i = src + 1; i < pages.Count && pages[i].Level > parentLevel; i++)
            if (pages[i].Id == candidateId) return true;
        return false;
    }

    public static List<long>? ReorderPageBlock(IReadOnlyList<(long Id, int Level)> pages, long draggedId, long targetId, bool insertAfter)
    {
        if (draggedId == targetId) return null;
        int src = IndexOfPage(pages, draggedId);
        int dst = IndexOfPage(pages, targetId);
        if (src < 0 || dst < 0) return null;

        int srcEnd = src;
        int srcLevel = pages[src].Level;
        while (srcEnd + 1 < pages.Count && pages[srcEnd + 1].Level > srcLevel) srcEnd++;

        if (dst >= src && dst <= srcEnd) return null;

        int dstEnd = dst;
        if (insertAfter)
        {
            int dstLevel = pages[dst].Level;
            while (dstEnd + 1 < pages.Count && pages[dstEnd + 1].Level > dstLevel) dstEnd++;
        }

        int blockCount = srcEnd - src + 1;
        var block = new List<long>(blockCount);
        for (int i = src; i <= srcEnd; i++) block.Add(pages[i].Id);

        var list = new List<long>(pages.Count);
        for (int i = 0; i < pages.Count; i++)
        {
            if (i < src || i > srcEnd) list.Add(pages[i].Id);
        }

        long anchorId = insertAfter ? pages[dstEnd].Id : pages[dst].Id;
        int anchorIdx = list.IndexOf(anchorId);
        if (anchorIdx < 0) return null;

        list.InsertRange(insertAfter ? anchorIdx + 1 : anchorIdx, block);

        if (list.Count == pages.Count)
        {
            bool same = true;
            for (int i = 0; i < pages.Count; i++)
            {
                if (list[i] != pages[i].Id) { same = false; break; }
            }
            if (same) return null;
        }
        return list;
    }

    /// <summary>Moves a page (with its descendant subpages) one sibling block up (delta &lt; 0) or down (delta &gt; 0).</summary>
    public static List<long>? MovePageBlock(IReadOnlyList<(long Id, int Level)> pages, long pageId, int delta)
    {
        if (delta == 0) return null;
        int src = IndexOfPage(pages, pageId);
        if (src < 0) return null;

        int srcLevel = pages[src].Level;
        int srcEnd = src;
        while (srcEnd + 1 < pages.Count && pages[srcEnd + 1].Level > srcLevel) srcEnd++;

        if (delta < 0)
        {
            for (int i = src - 1; i >= 0; i--)
            {
                if (pages[i].Level < srcLevel) return null;
                if (pages[i].Level == srcLevel) return ReorderPageBlock(pages, pageId, pages[i].Id, insertAfter: false);
            }
            return null;
        }

        int next = srcEnd + 1;
        if (next >= pages.Count || pages[next].Level < srcLevel) return null;
        return ReorderPageBlock(pages, pageId, pages[next].Id, insertAfter: true);
    }

    public static List<long> InsertBlockIntoPages(
        IReadOnlyList<(long Id, int Level)> targetSectionPages,
        IReadOnlyList<long> movedBlockIds,
        long? targetPageId,
        bool insertAfter)
    {
        var movedSet = new HashSet<long>(movedBlockIds);
        var remaining = new List<(long Id, int Level)>(targetSectionPages.Count);
        for (int i = 0; i < targetSectionPages.Count; i++)
        {
            if (!movedSet.Contains(targetSectionPages[i].Id)) remaining.Add(targetSectionPages[i]);
        }

        var list = new List<long>(remaining.Count + movedBlockIds.Count);
        for (int i = 0; i < remaining.Count; i++) list.Add(remaining[i].Id);

        if (targetPageId is { } target)
        {
            int dst = IndexOfPage(remaining, target);
            if (dst >= 0)
            {
                int dstEnd = dst;
                if (insertAfter)
                {
                    int dstLevel = remaining[dst].Level;
                    while (dstEnd + 1 < remaining.Count && remaining[dstEnd + 1].Level > dstLevel) dstEnd++;
                }
                list.InsertRange(insertAfter ? dstEnd + 1 : dst, movedBlockIds);
                return list;
            }
        }
        list.AddRange(movedBlockIds);
        return list;
    }

    private static int IndexOfPage(IReadOnlyList<(long Id, int Level)> pages, long id)
    {
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].Id == id) return i;
        return -1;
    }

    private static int IndexOf(IReadOnlyList<long> ids, long value)
    {
        for (int i = 0; i < ids.Count; i++)
            if (ids[i] == value) return i;
        return -1;
    }

    private static bool SequenceEquals(List<long> a, IReadOnlyList<long> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}
