using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Rendering;

namespace Nib.App.Ink;

internal readonly record struct TileKey(long PageId, int ZoomKey, int X, int Y);

internal sealed class TileEntry
{
    public required CanvasRenderTarget Target;
    public required float Ppu;
    public required float PageSize;
    public long LastUsedFrame;
    /// <summary>Content is stale and must be re-rasterized before it is shown again.</summary>
    public bool Dirty;
    /// <summary>When <see cref="Dirty"/>: the page area that is stale (null = the whole tile). Lets an eraser sweep repaint a small patch.</summary>
    public RectF? DirtyRect;
    /// <summary>Strokes added since rasterization, drawn on top at the next frame (cheap incremental update).</summary>
    public List<Stroke>? PendingAdds;
}

/// <summary>
/// GPU tile cache (512×512 px render targets). Least-recently-used eviction with a budget derived from
/// the viewport, and pooled render targets so panning never allocates GPU memory in steady state.
/// Ink-thread only.
/// </summary>
internal sealed class TileCache : IDisposable
{
    private readonly Dictionary<TileKey, TileEntry> _tiles = new();
    private readonly Stack<CanvasRenderTarget> _pool = new();
    private readonly List<TileKey> _scratch = new();
    private readonly List<(TileKey Key, long Frame)> _evictScratch = new();
    private CanvasDevice _device;

    public int Budget { get; set; } = 96;
    public int PoolCap { get; set; } = 48;
    public int TrimAgeFrames { get; set; } = 30;
    public double TrimAgeScale { get; set; } = 1.0;
    public int Count => _tiles.Count;
    public long Frame { get; set; }

    public TileCache(CanvasDevice device) => _device = device;

    public bool TryGet(TileKey key, out TileEntry entry)
    {
        if (_tiles.TryGetValue(key, out entry!))
        {
            entry.LastUsedFrame = Frame;
            return true;
        }
        return false;
    }

    public TileEntry Add(TileKey key)
    {
        if (_tiles.ContainsKey(key)) Release(key);
        if (_tiles.Count >= Budget) EvictOldest(Math.Max(1, _tiles.Count - Budget + 1));
        var rt = _pool.Count > 0 ? _pool.Pop() : new CanvasRenderTarget(_device, TileMath.TileSize, TileMath.TileSize, 96f);
        float ppu = TileMath.PixelsPerUnit(key.ZoomKey);
        var e = new TileEntry { Target = rt, Ppu = ppu, PageSize = TileMath.TileSize / ppu, LastUsedFrame = Frame };
        _tiles[key] = e;
        return e;
    }

    /// <summary>Marks tiles touching <paramref name="pageRect"/> on a page stale (all zoom levels).</summary>
    public void Invalidate(long pageId, RectF pageRect)
    {
        if (_tiles.Count == 0 || pageRect.IsEmpty) return;
        foreach (var (key, entry) in _tiles)
        {
            if (key.PageId != pageId || (entry.Dirty && entry.DirtyRect is null)) continue;
            float size = entry.PageSize;
            float left = key.X * size, top = key.Y * size;
            if (left > pageRect.Right || top > pageRect.Bottom || left + size < pageRect.Left || top + size < pageRect.Top) continue;
            var tr = new RectF(left, top, left + size, top + size);
            if (entry.PendingAdds is { Count: > 0 })
            {
                // Pending strokes could lie outside pageRect; repaint the full tile so none are dropped.
                entry.DirtyRect = null;
                entry.PendingAdds = null;
                entry.Dirty = true;
                continue;
            }
            var part = pageRect.Intersect(tr);
            entry.DirtyRect = entry.Dirty && entry.DirtyRect is { } old ? old.Union(part) : part;
            entry.Dirty = true;
        }
    }

    /// <summary>Queues a newly added stroke onto the tiles it touches (no re-rasterization needed).</summary>
    public void AppendStroke(long pageId, Stroke s)
    {
        if (_tiles.Count == 0) return;
        var b = s.Bounds;
        foreach (var (key, entry) in _tiles)
        {
            if (key.PageId != pageId || (entry.Dirty && entry.DirtyRect is null)) continue;
            float size = entry.PageSize;
            float left = key.X * size, top = key.Y * size;
            if (left > b.Right || top > b.Bottom || left + size < b.Left || top + size < b.Top) continue;
            if (entry.Dirty) { entry.DirtyRect = null; continue; } // a partial patch plus a new stroke: repaint the tile fully
            (entry.PendingAdds ??= new List<Stroke>(4)).Add(s);
            if (entry.PendingAdds.Count > 64) { entry.Dirty = true; entry.DirtyRect = null; entry.PendingAdds = null; }
        }
    }

    public void RemovePage(long pageId)
    {
        _scratch.Clear();
        foreach (var key in _tiles.Keys) if (key.PageId == pageId) _scratch.Add(key);
        foreach (var k in _scratch) Release(k);
    }

    /// <summary>Drops tiles of other zoom levels for a page once the new level is complete (keeps memory flat while zooming).</summary>
    public void TrimZoomLevels(long pageId, int keepKey, int keepCoarseKey)
    {
        _scratch.Clear();
        int age = (int)Math.Ceiling(TrimAgeFrames * Math.Clamp(TrimAgeScale, 1.0, 4.0));
        foreach (var (key, e) in _tiles)
            if (key.PageId == pageId && key.ZoomKey != keepKey && key.ZoomKey != keepCoarseKey && Frame - e.LastUsedFrame > age)
                _scratch.Add(key);
        foreach (var k in _scratch) Release(k);
    }

    /// <summary>Enforces current <see cref="Budget"/> and <see cref="PoolCap"/> immediately (called on performance-mode switch).</summary>
    public void TrimToBudget()
    {
        if (_tiles.Count > Budget) EvictOldest(_tiles.Count - Budget);
        while (_pool.Count > PoolCap) _pool.Pop().Dispose();
    }

    /// <summary>Releases all idle pooled render targets (e.g. when the window is minimized).</summary>
    public void TrimPool()
    {
        while (_pool.Count > 0) _pool.Pop().Dispose();
    }

    private void EvictOldest(int count)
    {
        if (count <= 0 || _tiles.Count == 0) return;
        if (count == 1)
        {
            TileKey oldest = default;
            long best = long.MaxValue;
            foreach (var (k, e) in _tiles)
                if (e.LastUsedFrame < best) { best = e.LastUsedFrame; oldest = k; }
            Release(oldest);
            return;
        }
        _evictScratch.Clear();
        _evictScratch.EnsureCapacity(_tiles.Count);
        foreach (var (k, e) in _tiles) _evictScratch.Add((k, e.LastUsedFrame));
        _evictScratch.Sort(static (a, b) => a.Frame.CompareTo(b.Frame));
        int limit = Math.Min(count, _evictScratch.Count);
        for (int i = 0; i < limit; i++) Release(_evictScratch[i].Key);
        _evictScratch.Clear();
    }

    private void Release(TileKey key)
    {
        if (!_tiles.Remove(key, out var e)) return;
        if (_pool.Count < PoolCap) _pool.Push(e.Target); else e.Target.Dispose();
    }

    public void Clear()
    {
        foreach (var e in _tiles.Values) e.Target.Dispose();
        _tiles.Clear();
        while (_pool.Count > 0) _pool.Pop().Dispose();
    }

    public void ResetDevice(CanvasDevice device)
    {
        Clear();
        _device = device;
    }

    public void Dispose() => Clear();
}
