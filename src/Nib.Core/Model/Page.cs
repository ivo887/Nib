using System;
using System.Collections.Generic;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Spatial;

namespace Nib.Core.Model;

/// <summary>Notified on the ink thread after every page mutation (renderer invalidation, autosave, tag index).</summary>
public interface IPageObserver
{
    void OnStrokesChanged(Page page, IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> added);
    void OnTextChanged(Page page, TextContainer? oldText, TextContainer? newText);
    void OnLayoutChanged(Page page, PageLayout oldLayout);
    void OnTitleChanged(Page page);
    void OnImageChanged(Page page, ImageItem? oldImage, ImageItem? newImage) { }
}

/// <summary>
/// The live, editable content of one page. Owned by the ink thread: every read and write happens there,
/// so no locks are needed and the renderer always sees a consistent page. Strokes and text containers are
/// immutable, so they can be handed to background threads (autosave, export) as-is.
/// </summary>
public sealed class Page
{
    private readonly List<Stroke> _strokes = new();
    private readonly Dictionary<long, Stroke> _strokesById = new();
    private readonly List<TextContainer> _texts = new();
    private readonly Dictionary<long, TextContainer> _textsById = new();
    private readonly List<ImageItem> _images = new();
    private readonly Dictionary<long, ImageItem> _imagesById = new();
    private readonly List<IPageObserver> _observers = new(2);
    private static readonly IReadOnlyList<Stroke> NoStrokes = Array.Empty<Stroke>();
    private long _maxZ;

    public long Id { get; }
    public long SectionId { get; set; }
    public string Title { get; private set; }
    public PageLayout Layout { get; private set; }
    public IReadOnlyList<Stroke> Strokes => _strokes;
    public IReadOnlyList<TextContainer> Texts => _texts;
    /// <summary>Pictures and PDF pages in paint order. A page holds few of them, so they need no spatial index.</summary>
    public IReadOnlyList<ImageItem> Images => _images;
    public SpatialGrid<Stroke> StrokeIndex { get; } = new(256f);
    public SpatialGrid<TextContainer> TextIndex { get; } = new(512f);
    /// <summary>Undo history. Settable so the history survives the page being evicted from memory and reloaded.</summary>
    public UndoStack Undo { get; internal set; } = new();
    /// <summary>Incremented on every mutation.</summary>
    public int Version { get; private set; }

    public Page(long id, string title, PageLayout layout)
    {
        Id = id;
        Title = title;
        Layout = layout;
    }

    /// <summary>Builds a page from storage in one pass (no observer notifications, single sort).</summary>
    public static Page Load(long id, long sectionId, string title, PageLayout layout, IEnumerable<Stroke> strokes, IEnumerable<TextContainer> texts, IEnumerable<ImageItem>? images = null)
    {
        var p = new Page(id, title, layout) { SectionId = sectionId };
        if (strokes is IReadOnlyCollection<Stroke> strokeColl)
        {
            p._strokes.Capacity = Math.Max(p._strokes.Capacity, strokeColl.Count);
            p._strokesById.EnsureCapacity(strokeColl.Count);
        }
        bool strokesSorted = true;
        long prevStrokeZ = long.MinValue;
        foreach (var s in strokes)
        {
            if (!p._strokesById.TryAdd(s.Id, s)) continue;
            p._strokes.Add(s);
            p.StrokeIndex.Insert(s);
            if (s.Z < prevStrokeZ) strokesSorted = false;
            prevStrokeZ = s.Z;
            if (s.Z > p._maxZ) p._maxZ = s.Z;
        }
        if (!strokesSorted) p._strokes.Sort(static (a, b) => a.Z.CompareTo(b.Z));

        if (texts is IReadOnlyCollection<TextContainer> textColl)
        {
            p._texts.Capacity = Math.Max(p._texts.Capacity, textColl.Count);
            p._textsById.EnsureCapacity(textColl.Count);
        }
        bool textsSorted = true;
        long prevTextZ = long.MinValue;
        foreach (var t in texts)
        {
            if (!p._textsById.TryAdd(t.Id, t)) continue;
            p._texts.Add(t);
            p.TextIndex.Insert(t);
            if (t.Z < prevTextZ) textsSorted = false;
            prevTextZ = t.Z;
            if (t.Z > p._maxZ) p._maxZ = t.Z;
        }
        if (!textsSorted) p._texts.Sort(static (a, b) => a.Z.CompareTo(b.Z));
        if (images is not null)
        {
            foreach (var i in images)
            {
                if (!p._imagesById.TryAdd(i.Id, i)) continue;
                p._images.Insert(InsertionIndex(p._images, i.Z), i);
                if (i.Z > p._maxZ) p._maxZ = i.Z;
            }
        }
        if (layout.Layers is not null) p.SetActiveLayer(Editing.LayerOps.Default(layout));
        return p;
    }

    public void AddObserver(IPageObserver o) { if (!_observers.Contains(o)) _observers.Add(o); }
    public void RemoveObserver(IPageObserver o) => _observers.Remove(o);

    /// <summary>Allocates the next paint order value (new content goes on top).</summary>
    public long NextZ() => ++_maxZ;

    public Stroke? FindStroke(long id) => _strokesById.TryGetValue(id, out var s) ? s : null;
    public TextContainer? FindText(long id) => _textsById.TryGetValue(id, out var t) ? t : null;

    public ImageItem? FindImage(long id) => _imagesById.TryGetValue(id, out var i) ? i : null;

    /// <summary>The topmost picture at a point that can be picked up (visible, not locked, on an editable layer).</summary>
    public ImageItem? ImageAt(float x, float y, bool includeLocked = false)
    {
        ImageItem? best = null;
        int bestLayer = -1;
        foreach (var i in _images)
        {
            if (i.Locked && !includeLocked || !IsEditable(i.Layer) || !i.Contains(x, y)) continue;
            int layer = PageLayers.IndexOf(Layout, i.Layer);
            if (layer >= bestLayer) { best = i; bestLayer = layer; }
        }
        return best;
    }

    /// <summary>Whether a picture or sticky note that is newer, or on a higher layer, hides the page at this point from an item.</summary>
    public bool IsCovered(long z, int layer, float x, float y)
    {
        if (_images.Count == 0 && _texts.Count == 0) return false;
        int at = PageLayers.IndexOf(Layout, layer);
        foreach (var i in _images)
            if (Above(i.Z, i.Layer) && i.Contains(x, y)) return true;
        foreach (var t in _texts)
            if (t.IsNote && Above(t.Z, t.Layer) && t.NoteRect.Contains(x, y)) return true;
        return false;

        bool Above(long otherZ, int otherLayer)
        {
            if (!IsVisible(otherLayer)) return false;
            int o = PageLayers.IndexOf(Layout, otherLayer);
            return o > at || (o == at && otherZ > z);
        }
    }

    // ---- Layers ----

    /// <summary>Layer that new content goes to. A view choice of this session: not saved and not undone.</summary>
    public int ActiveLayer { get; private set; }

    public void SetActiveLayer(int id) => ActiveLayer = PageLayers.Of(Layout)[PageLayers.IndexOf(Layout, id)].Id;

    public bool IsVisible(int layer) => Layout.Layers is null || !PageLayers.Of(Layout)[PageLayers.IndexOf(Layout, layer)].Hidden;

    /// <summary>Visible and not locked: erasers, lasso and taps may change it.</summary>
    public bool IsEditable(int layer) => Layout.Layers is null || PageLayers.Of(Layout)[PageLayers.IndexOf(Layout, layer)] is { Hidden: false, Locked: false };

    /// <summary>Runs a command and records it for undo.</summary>
    public void Execute(IUndoCommand cmd)
    {
        cmd.Do(this);
        Undo.Push(cmd);
    }

    public bool UndoLast() => Undo.Undo(this);
    public bool RedoLast() => Undo.Redo(this);

    public RectF ContentBounds
    {
        get
        {
            var r = RectF.Empty;
            for (int i = 0; i < _strokes.Count; i++) r = r.Union(_strokes[i].Bounds);
            for (int i = 0; i < _texts.Count; i++) r = r.Union(_texts[i].Bounds);
            for (int i = 0; i < _images.Count; i++) r = r.Union(_images[i].Bounds);
            return r;
        }
    }

    // ---- Mutations: used by commands so every change is undoable and observed. ----

    // ---- Batched edits: many small replacements (an eraser sweep) reported to observers as one change. ----

    private bool _batching;
    private readonly Dictionary<long, Stroke> _batchRemovedMap = new();
    private readonly Dictionary<long, Stroke> _batchAddedMap = new();
    private static readonly Comparison<Stroke> ByZ = static (a, b) => a.Z.CompareTo(b.Z);

    /// <summary>
    /// Region (page units) that really changed for the change being reported to observers; renderers repaint only
    /// that area instead of everything under the old strokes' bounds. Null means "unknown": repaint it all.
    /// </summary>
    public RectF? DirtyHint { get; private set; }

    /// <summary>Starts collecting stroke replacements; observers hear nothing until <see cref="EndBatch"/>.</summary>
    public void BeginBatch()
    {
        _batching = true;
        _batchRemovedMap.Clear();
        _batchAddedMap.Clear();
    }

    /// <summary>
    /// Ends the batch and tells observers once about the net result (strokes that were created and replaced again
    /// inside the batch cancel out). Returns the net change so the caller can record one undo step.
    /// </summary>
    public (Stroke[] Removed, Stroke[] Added) EndBatch(RectF? dirty)
    {
        _batching = false;
        var removed = _batchRemovedMap.Count == 0 ? Array.Empty<Stroke>() : ToArray(_batchRemovedMap);
        var added = _batchAddedMap.Count == 0 ? Array.Empty<Stroke>() : ToArray(_batchAddedMap);
        _batchRemovedMap.Clear();
        _batchAddedMap.Clear();
        if (removed.Length == 0 && added.Length == 0) return (removed, added);
        Version++;
        DirtyHint = dirty;
        try
        {
            for (int i = 0; i < _observers.Count; i++) _observers[i].OnStrokesChanged(this, removed, added);
        }
        finally
        {
            DirtyHint = null;
        }
        float bottom = float.NegativeInfinity;
        for (int i = 0; i < added.Length; i++) if (added[i].Bounds.Bottom > bottom) bottom = added[i].Bounds.Bottom;
        if (added.Length > 0) GrowSheetsFor(bottom);
        return (removed, added);
    }

    private static Stroke[] ToArray(Dictionary<long, Stroke> map)
    {
        var arr = new Stroke[map.Count];
        map.Values.CopyTo(arr, 0);
        return arr;
    }

    /// <summary>Applies stroke edits directly inside an active batch (avoids per-frame command and array copies during erasing).</summary>
    public void BatchReplaceStrokes(IReadOnlyList<Stroke>? removed, IReadOnlyList<Stroke>? added) =>
        ReplaceStrokes(removed, added);

    internal void ReplaceStrokes(IReadOnlyList<Stroke>? removed, IReadOnlyList<Stroke>? added)
    {
        removed ??= NoStrokes;
        added ??= NoStrokes;
        if (removed.Count == 0 && added.Count == 0) return;
        if (_batching)
        {
            // Net bookkeeping: only record strokes that truly existed on the page; removing something added earlier in this batch cancels it.
            for (int i = 0; i < removed.Count; i++)
            {
                long id = removed[i].Id;
                if (!_strokesById.TryGetValue(id, out var existing)) continue;
                if (!_batchAddedMap.Remove(id))
                    _batchRemovedMap.TryAdd(id, existing);
            }
            for (int i = 0; i < added.Count; i++)
            {
                var s = added[i];
                if (!_batchAddedMap.ContainsKey(s.Id) && _strokesById.TryGetValue(s.Id, out var existing))
                    _batchRemovedMap.TryAdd(s.Id, existing);
                _batchAddedMap[s.Id] = s;
            }
            ApplyStrokeChanges(removed, added);
            return;
        }
        ApplyStrokeChanges(removed, added);
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnStrokesChanged(this, removed, added);
        if (added.Count > 0)
        {
            float bottom = float.NegativeInfinity;
            for (int i = 0; i < added.Count; i++) if (added[i].Bounds.Bottom > bottom) bottom = added[i].Bounds.Bottom;
            GrowSheetsFor(bottom);
        }
    }

    private void ApplyStrokeChanges(IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> added)
    {
        // Fast path: 1-for-1 in-place replacement with identical Id and Z (e.g. recolor or transform of a single stroke).
        if (removed.Count == 1 && added.Count == 1)
        {
            var rem0 = removed[0];
            var add0 = added[0];
            if (rem0.Id == add0.Id && rem0.Z == add0.Z && _strokesById.TryGetValue(rem0.Id, out var cur0) && cur0.Z == add0.Z)
            {
                _strokesById[add0.Id] = add0;
                int idx = IndexOfZ(_strokes, cur0.Z, cur0);
                if (idx >= 0) _strokes[idx] = add0;
                if (cur0.Bounds == add0.Bounds) StrokeIndex.ReplaceInPlace(cur0, add0, cur0.Bounds);
                else { StrokeIndex.Remove(cur0, cur0.Bounds); StrokeIndex.Insert(add0); }
                if (add0.Z > _maxZ) _maxZ = add0.Z;
                return;
            }
        }

        if (removed.Count + added.Count <= 16)
        {
            for (int i = 0; i < removed.Count; i++)
            {
                var s = removed[i];
                if (!_strokesById.TryGetValue(s.Id, out var current)) continue;
                _strokesById.Remove(s.Id);
                StrokeIndex.Remove(current, current.Bounds);
                int idx = IndexOfZ(_strokes, current.Z, current);
                if (idx >= 0) _strokes.RemoveAt(idx);
            }
            for (int i = 0; i < added.Count; i++)
            {
                var s = added[i];
                if (_strokesById.TryGetValue(s.Id, out var dup))
                {
                    // Defensive: replacing an id that was not listed as removed.
                    StrokeIndex.Remove(dup, dup.Bounds);
                    int di = IndexOfZ(_strokes, dup.Z, dup);
                    if (di >= 0) _strokes.RemoveAt(di);
                }
                _strokesById[s.Id] = s;
                if (_strokes.Count == 0 || s.Z >= _strokes[^1].Z) _strokes.Add(s);
                else _strokes.Insert(InsertionIndex(_strokes, s.Z), s);
                StrokeIndex.Insert(s);
                if (s.Z > _maxZ) _maxZ = s.Z;
            }
            return;
        }

        // Fast path for bulk in-place 1-for-1 replacements preserving Id and Z (e.g. bulk Recolor, Move, Transform, InsertSpace, and their Undo/Redo).
        if (removed.Count == added.Count)
        {
            bool sameIdsAndZ = true;
            for (int i = 0; i < removed.Count; i++)
            {
                var r = removed[i];
                var a = added[i];
                if (r.Id != a.Id || r.Z != a.Z || !_strokesById.TryGetValue(r.Id, out var cur) || cur.Z != a.Z)
                {
                    sameIdsAndZ = false;
                    break;
                }
            }
            if (sameIdsAndZ)
            {
                bool directReplace = added.Count * 8 < _strokes.Count;
                for (int i = 0; i < added.Count; i++)
                {
                    var a = added[i];
                    ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_strokesById, a.Id);
                    var cur = slot;
                    slot = a;
                    if (directReplace)
                    {
                        int idx = IndexOfZ(_strokes, cur.Z, cur);
                        if (idx >= 0) _strokes[idx] = a;
                    }
                    if (cur.Bounds == a.Bounds) StrokeIndex.ReplaceInPlace(cur, a, cur.Bounds);
                    else { StrokeIndex.Remove(cur, cur.Bounds); StrokeIndex.Insert(a); }
                    if (a.Z > _maxZ) _maxZ = a.Z;
                }
                if (!directReplace)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_strokes);
                    for (int i = 0; i < span.Length; i++)
                    {
                        ref var s = ref span[i];
                        if (_strokesById.TryGetValue(s.Id, out var updated) && !ReferenceEquals(s, updated))
                            s = updated;
                    }
                }
                return;
            }
        }

        // Bulk edit fast path (paste, delete, undo/redo of large batches): single O(N) compaction instead of repeated RemoveAt/Insert shifts.
        for (int i = 0; i < removed.Count; i++)
        {
            long id = removed[i].Id;
            if (_strokesById.Remove(id, out var current))
                StrokeIndex.Remove(current, current.Bounds);
        }
        bool hadDupes = false;
        for (int i = 0; i < added.Count; i++)
        {
            var s = added[i];
            if (_strokesById.TryGetValue(s.Id, out var dup))
            {
                StrokeIndex.Remove(dup, dup.Bounds);
                hadDupes = true;
            }
        }
        if (removed.Count > 0 || hadDupes)
        {
            int write = 0;
            for (int read = 0; read < _strokes.Count; read++)
            {
                var cur = _strokes[read];
                if (_strokesById.TryGetValue(cur.Id, out var live) && ReferenceEquals(live, cur))
                    _strokes[write++] = cur;
            }
            if (write < _strokes.Count) _strokes.RemoveRange(write, _strokes.Count - write);
        }

        bool needSort = false;
        long lastZ = _strokes.Count > 0 ? _strokes[^1].Z : long.MinValue;
        _strokes.EnsureCapacity(_strokes.Count + added.Count);
        _strokesById.EnsureCapacity(_strokesById.Count + added.Count);
        for (int i = 0; i < added.Count; i++)
        {
            var s = added[i];
            if (_strokesById.TryGetValue(s.Id, out var dup))
            {
                StrokeIndex.Remove(dup, dup.Bounds);
                int di = IndexOfZ(_strokes, dup.Z, dup);
                if (di >= 0) _strokes.RemoveAt(di);
                lastZ = _strokes.Count > 0 ? _strokes[^1].Z : long.MinValue;
            }
            _strokesById[s.Id] = s;
            _strokes.Add(s);
            if (s.Z < lastZ) needSort = true;
            lastZ = s.Z;
            StrokeIndex.Insert(s);
            if (s.Z > _maxZ) _maxZ = s.Z;
        }
        if (needSort) _strokes.Sort(ByZ);
    }

    internal void PutText(TextContainer t)
    {
        _textsById.TryGetValue(t.Id, out var old);
        if (old is not null)
        {
            TextIndex.Remove(old, old.Bounds);
            int idx = IndexOfZ(_texts, old.Z, old);
            if (idx >= 0) _texts.RemoveAt(idx);
        }
        _textsById[t.Id] = t;
        _texts.Insert(InsertionIndex(_texts, t.Z), t);
        TextIndex.Insert(t);
        if (t.Z > _maxZ) _maxZ = t.Z;
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnTextChanged(this, old, t);
        GrowSheetsFor(t.Bounds.Bottom);
    }

    internal void RemoveText(long id)
    {
        if (!_textsById.TryGetValue(id, out var old)) return;
        _textsById.Remove(id);
        TextIndex.Remove(old, old.Bounds);
        int idx = IndexOfZ(_texts, old.Z, old);
        if (idx >= 0) _texts.RemoveAt(idx);
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnTextChanged(this, old, null);
    }

    internal void PutImage(ImageItem image)
    {
        _imagesById.TryGetValue(image.Id, out var old);
        if (old is not null) _images.Remove(old);
        _imagesById[image.Id] = image;
        _images.Insert(InsertionIndex(_images, image.Z), image);
        if (image.Z > _maxZ) _maxZ = image.Z;
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnImageChanged(this, old, image);
        GrowSheetsFor(image.Bounds.Bottom, image.Locked);
    }

    internal void RemoveImage(long id)
    {
        if (!_imagesById.Remove(id, out var old)) return;
        _images.Remove(old);
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnImageChanged(this, old, null);
    }

    /// <summary>
    /// Records a renderer-measured height without creating an undo step (it is derived data).
    /// </summary>
    public void UpdateMeasuredHeight(long textId, float height)
    {
        if (!float.IsFinite(height) || height < 0f) return;
        if (!_textsById.TryGetValue(textId, out var t) || MathF.Abs(t.MeasuredHeight - height) < 0.5f) return;
        var updated = t.WithMeasuredHeight(height);
        updated.RenderCache = t.RenderCache;
        TextIndex.Remove(t, t.Bounds);
        int idx = IndexOfZ(_texts, t.Z, t);
        if (idx >= 0) _texts[idx] = updated;
        _textsById[textId] = updated;
        TextIndex.Insert(updated);
        GrowSheetsFor(updated.Bounds.Bottom);
    }

    internal void SetLayout(PageLayout layout)
    {
        if (layout == Layout) return;
        var old = Layout;
        Layout = layout;
        SetActiveLayer(ActiveLayer); // its layer may be gone
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnLayoutChanged(this, old);
    }

    public void SetTitle(string title)
    {
        if (title == Title) return;
        Title = title;
        Version++;
        for (int i = 0; i < _observers.Count; i++) _observers[i].OnTitleChanged(this);
    }

    private void GrowSheetsFor(float bottom, bool covers = false)
    {
        if (covers) return; // an imported PDF page fills its sheet: no empty sheet after it
        if (Layout.Mode != PageMode.Fixed || float.IsInfinity(bottom)) return;
        var grown = Layout.EnsureSheetsFor(bottom);
        if (!ReferenceEquals(grown, Layout)) SetLayout(grown);
    }

    private static int InsertionIndex<T>(List<T> list, long z) where T : class
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (ZOf(list[mid]) <= z) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static int IndexOfZ<T>(List<T> list, long z, T item) where T : class
    {
        int lo = 0, hi = list.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            long mz = ZOf(list[mid]);
            if (mz < z) lo = mid + 1;
            else if (mz > z) hi = mid - 1;
            else
            {
                // Equal Z values are rare (imports); scan the neighborhood.
                for (int i = mid; i >= 0 && ZOf(list[i]) == z; i--) if (ReferenceEquals(list[i], item)) return i;
                for (int i = mid + 1; i < list.Count && ZOf(list[i]) == z; i++) if (ReferenceEquals(list[i], item)) return i;
                return -1;
            }
        }
        return list.IndexOf(item);
    }

    private static long ZOf<T>(T item) => item switch
    {
        Stroke s => s.Z,
        TextContainer t => t.Z,
        ImageItem i => i.Z,
        _ => 0,
    };
}
