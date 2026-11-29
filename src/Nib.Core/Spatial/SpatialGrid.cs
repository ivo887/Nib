using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nib.Core.Geometry;

namespace Nib.Core.Spatial;

/// <summary>An object that can live in a <see cref="SpatialGrid{T}"/>.</summary>
public interface ISpatialItem
{
    RectF Bounds { get; }
    /// <summary>Scratch field used by the grid to de-duplicate query results without allocating.</summary>
    int QueryStamp { get; set; }
}

/// <summary>
/// Sparse uniform grid over an unbounded plane (works for infinite canvases). Eraser, lasso, tile
/// rendering and hit testing query it, so their cost is O(items near the query), not O(items on the page).
/// Not thread-safe: owned by the ink thread.
/// </summary>
public sealed class SpatialGrid<T> where T : class, ISpatialItem
{
    private readonly float _cellSize;
    private readonly float _inv;
    private readonly Dictionary<long, List<T>> _cells = new();
    private readonly Stack<List<T>> _pool = new();
    private int _stamp;

    public int Count { get; private set; }

    public SpatialGrid(float cellSize = 256f)
    {
        if (!(cellSize > 0f) || !float.IsFinite(cellSize) || !float.IsFinite(1f / cellSize))
            throw new ArgumentOutOfRangeException(nameof(cellSize));
        _cellSize = cellSize;
        _inv = 1f / cellSize;
    }

    public float CellSize => _cellSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Key(int cx, int cy) => ((long)cx << 32) | (uint)cy;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CellCoord(float v)
    {
        float s = v * _inv;
        if (s > -2e9f && s < 2e9f) return (int)MathF.Floor(s);
        double f = Math.Floor((double)v * _inv);
        return double.IsNaN(f) ? 0 : (int)Math.Clamp(f, int.MinValue + 1, int.MaxValue - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CellRange(in RectF r, out int x0, out int y0, out int x1, out int y1)
    {
        x0 = CellCoord(r.Left);
        y0 = CellCoord(r.Top);
        x1 = CellCoord(r.Right);
        y1 = CellCoord(r.Bottom);
    }

    public void Insert(T item)
    {
        var b = item.Bounds;
        if (b.IsEmpty) return;
        item.QueryStamp = 0;
        CellRange(b, out int x0, out int y0, out int x1, out int y1);
        if (x0 == x1 && y0 == y1)
        {
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_cells, Key(x0, y0), out bool exists);
            if (!exists) list = _pool.Count > 0 ? _pool.Pop() : new List<T>(8);
            list!.Add(item);
            Count++;
            return;
        }
        for (int cy = y0; cy <= y1; cy++)
        for (int cx = x0; cx <= x1; cx++)
        {
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_cells, Key(cx, cy), out bool exists);
            if (!exists) list = _pool.Count > 0 ? _pool.Pop() : new List<T>(8);
            list!.Add(item);
        }
        Count++;
    }

    /// <summary>Replaces <paramref name="oldItem"/> with <paramref name="newItem"/> in-place when both share the exact same <paramref name="bounds"/>.</summary>
    internal void ReplaceInPlace(T oldItem, T newItem, RectF bounds)
    {
        if (bounds.IsEmpty) return;
        newItem.QueryStamp = 0;
        CellRange(bounds, out int x0, out int y0, out int x1, out int y1);
        for (int cy = y0; cy <= y1; cy++)
        for (int cx = x0; cx <= x1; cx++)
        {
            if (!_cells.TryGetValue(Key(cx, cy), out var list)) continue;
            var span = CollectionsMarshal.AsSpan(list);
            for (int i = 0; i < span.Length; i++)
            {
                if (ReferenceEquals(span[i], oldItem))
                {
                    span[i] = newItem;
                    break;
                }
            }
        }
    }

    /// <summary>Removes an item. <paramref name="bounds"/> must be the bounds it was inserted with.</summary>
    public bool Remove(T item, RectF bounds)
    {
        if (bounds.IsEmpty) return false;
        bool removed = false;
        CellRange(bounds, out int x0, out int y0, out int x1, out int y1);
        for (int cy = y0; cy <= y1; cy++)
        for (int cx = x0; cx <= x1; cx++)
        {
            long k = Key(cx, cy);
            if (!_cells.TryGetValue(k, out var list)) continue;
            var span = CollectionsMarshal.AsSpan(list);
            int idx = -1;
            for (int i = 0; i < span.Length; i++)
            {
                if (ReferenceEquals(span[i], item)) { idx = i; break; }
            }
            if (idx < 0) continue;
            // Order inside a cell is irrelevant: swap-remove is O(1).
            int last = span.Length - 1;
            span[idx] = span[last];
            list.RemoveAt(last);
            removed = true;
            if (list.Count == 0)
            {
                _cells.Remove(k);
                _pool.Push(list);
            }
        }
        if (removed) Count--;
        return removed;
    }

    public bool Remove(T item) => Remove(item, item.Bounds);

    /// <summary>Appends every item whose bounds intersect <paramref name="rect"/>. Each item appears once.</summary>
    public void Query(RectF rect, List<T> results)
    {
        if (rect.IsEmpty || _cells.Count == 0) return;
        int stamp = NextStamp();
        CellRange(rect, out int x0, out int y0, out int x1, out int y1);
        if (x0 == x1 && y0 == y1)
        {
            if (_cells.TryGetValue(Key(x0, y0), out var single)) Collect(single, rect, stamp, results);
            return;
        }
        long spanX = (long)x1 - x0 + 1;
        long spanY = (long)y1 - y0 + 1;
        long budget = _cells.Count * 4L;
        if (spanX > budget || spanY > budget || spanX * spanY > budget)
        {
            // Huge query (zoomed far out): walking occupied cells is cheaper than walking the rect.
            foreach (var list in _cells.Values) Collect(list, rect, stamp, results);
            return;
        }
        for (int cy = y0; cy <= y1; cy++)
        for (int cx = x0; cx <= x1; cx++)
            if (_cells.TryGetValue(Key(cx, cy), out var list)) Collect(list, rect, stamp, results);
    }

    private static void Collect(List<T> list, in RectF rect, int stamp, List<T> results)
    {
        var span = CollectionsMarshal.AsSpan(list);
        for (int i = 0; i < span.Length; i++)
        {
            var it = span[i];
            if (it.QueryStamp == stamp) continue;
            it.QueryStamp = stamp;
            if (it.Bounds.Intersects(rect)) results.Add(it);
        }
    }

    private int NextStamp()
    {
        _stamp++;
        if (_stamp == 0) _stamp = 1;
        return _stamp;
    }

    public void Clear()
    {
        foreach (var l in _cells.Values) { l.Clear(); _pool.Push(l); }
        _cells.Clear();
        Count = 0;
    }
}
