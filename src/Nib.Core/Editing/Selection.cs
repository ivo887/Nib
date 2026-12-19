using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.Core.Editing;

/// <summary>Strokes and text containers picked with the lasso.</summary>
public sealed class Selection
{
    public List<Stroke> Strokes { get; } = new();
    public List<TextContainer> Texts { get; } = new();
    public List<ImageItem> Images { get; } = new();
    public bool IsEmpty => Strokes.Count == 0 && Texts.Count == 0 && Images.Count == 0;
    /// <summary>Set when the selection is exactly one picture.</summary>
    public ImageItem? SingleImage => Images.Count == 1 && Strokes.Count == 0 && Texts.Count == 0 ? Images[0] : null;

    public RectF Bounds
    {
        get
        {
            var r = RectF.Empty;
            foreach (var s in Strokes) r = r.Union(s.Bounds);
            foreach (var t in Texts) r = r.Union(t.Bounds);
            foreach (var i in Images) r = r.Union(i.Bounds);
            return r;
        }
    }

    public void Clear() { Strokes.Clear(); Texts.Clear(); Images.Clear(); }

    /// <summary>Re-resolves selected items against the page after an edit (same ids, new instances).</summary>
    public void Refresh(Page page)
    {
        for (int i = Strokes.Count - 1; i >= 0; i--)
        {
            var s = page.FindStroke(Strokes[i].Id);
            if (s is null) Strokes.RemoveAt(i); else Strokes[i] = s;
        }
        for (int i = Texts.Count - 1; i >= 0; i--)
        {
            var t = page.FindText(Texts[i].Id);
            if (t is null) Texts.RemoveAt(i); else Texts[i] = t;
        }
        for (int i = Images.Count - 1; i >= 0; i--)
        {
            var m = page.FindImage(Images[i].Id);
            if (m is null) Images.RemoveAt(i); else Images[i] = m;
        }
    }
}

/// <summary>Lasso hit testing and the selection operations (move, resize, rotate, recolor, delete, insert space).</summary>
public static class SelectionOps
{
    /// <summary>A stroke is selected when at least this share of its points lies inside the lasso (OneNote-like).</summary>
    public const float InsideShare = 0.5f;

    private const int LassoBands = 32;

    private struct LassoEdge
    {
        public float Ax, Ay, By, Dx, Dy, MinX, MaxX;
    }

    [ThreadStatic] private static List<Stroke>? t_strokeScratch;
    [ThreadStatic] private static List<TextContainer>? t_textScratch;
    [ThreadStatic] private static LassoEdge[]? t_rawEdges;
    [ThreadStatic] private static LassoEdge[]? t_bandEdges;
    [ThreadStatic] private static int[]? t_bandOffsets;
    [ThreadStatic] private static int[]? t_bandCounts;

    public static void Select(Page page, ReadOnlySpan<Vector2> lasso, Selection into)
    {
        into.Clear();
        if (lasso.Length < 3) return;
        float bLeft = float.PositiveInfinity, bTop = float.PositiveInfinity, bRight = float.NegativeInfinity, bBottom = float.NegativeInfinity;
        for (int i = 0; i < lasso.Length; i++)
        {
            float vx = lasso[i].X, vy = lasso[i].Y;
            if (vx < bLeft) bLeft = vx;
            if (vx > bRight) bRight = vx;
            if (vy < bTop) bTop = vy;
            if (vy > bBottom) bBottom = vy;
        }
        var bounds = new RectF(bLeft, bTop, bRight, bBottom);
        if (bounds.IsEmpty) return;

        bool useBands = lasso.Length >= 16 && (bBottom - bTop) > 1e-3f;
        float invBandH = 0f;
        LassoEdge[] bandEdges = Array.Empty<LassoEdge>();
        int[] bandOffsets = Array.Empty<int>();
        int[] bandCounts = Array.Empty<int>();
        if (useBands)
        {
            invBandH = LassoBands / (bBottom - bTop);
            BuildLassoBands(lasso, bTop, invBandH, out bandEdges, out bandOffsets, out bandCounts);
        }

        var strokes = t_strokeScratch ??= new List<Stroke>(128);
        var texts = t_textScratch ??= new List<TextContainer>(16);
        try
        {
            page.StrokeIndex.Query(bounds, strokes);
            for (int si = 0; si < strokes.Count; si++)
            {
                var s = strokes[si];
                if (!page.IsEditable(s.Layer)) continue;
                var pts = s.Points;
                int step = Math.Max(1, pts.Length / 64); // sample long strokes
                int totalTests = (pts.Length - 1) / step + 1;
                int needed = (int)MathF.Ceiling(totalTests * InsideShare);
                int inside = 0;
                for (int k = 0; k < totalTests; k++)
                {
                    ref readonly var pt = ref pts[k * step];
                    if (pt.X >= bLeft && pt.X <= bRight && pt.Y >= bTop && pt.Y <= bBottom)
                    {
                        bool hit = useBands
                            ? PointInBands(bandEdges, bandOffsets, bandCounts, bTop, invBandH, pt.X, pt.Y)
                            : PointInPolygon(lasso, pt.X, pt.Y);
                        if (hit)
                        {
                            inside++;
                            if (inside >= needed) { into.Strokes.Add(s); break; }
                        }
                    }
                    if (inside + (totalTests - 1 - k) < needed) break;
                }
            }
            page.TextIndex.Query(bounds, texts);
            for (int ti = 0; ti < texts.Count; ti++)
            {
                var t = texts[ti];
                if (!page.IsEditable(t.Layer)) continue;
                var b = t.Bounds;
                float cx = b.CenterX, cy = b.CenterY;
                if (cx >= bLeft && cx <= bRight && cy >= bTop && cy <= bBottom)
                {
                    bool hit = useBands
                        ? PointInBands(bandEdges, bandOffsets, bandCounts, bTop, invBandH, cx, cy)
                        : PointInPolygon(lasso, cx, cy);
                    if (hit) into.Texts.Add(t);
                }
            }
            foreach (var i in page.Images)
                if (!i.Locked && page.IsEditable(i.Layer) && PointInPolygon(lasso, i.Bounds.CenterX, i.Bounds.CenterY)) into.Images.Add(i);
        }
        finally
        {
            strokes.Clear();
            texts.Clear();
        }
        // Keep paint order stable for copy/paste.
        into.Strokes.Sort(static (a, b) => a.Z.CompareTo(b.Z));
        into.Texts.Sort(static (a, b) => a.Z.CompareTo(b.Z));
    }

    private static void BuildLassoBands(
        ReadOnlySpan<Vector2> lasso, float bTop, float invBandH,
        out LassoEdge[] bandEdges, out int[] bandOffsets, out int[] bandCounts)
    {
        int n = lasso.Length;
        if (t_rawEdges is null || t_rawEdges.Length < n) t_rawEdges = new LassoEdge[Math.Max(n, 256)];
        var raw = t_rawEdges;
        bandOffsets = t_bandOffsets ??= new int[LassoBands];
        bandCounts = t_bandCounts ??= new int[LassoBands];
        Array.Clear(bandCounts, 0, LassoBands);

        int edgeCount = 0;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var a = lasso[i];
            var b = lasso[j];
            if (a.Y == b.Y) continue;
            LassoEdge e;
            if (a.Y < b.Y)
            {
                e.Ax = a.X; e.Ay = a.Y; e.By = b.Y;
                e.Dx = b.X - a.X; e.Dy = b.Y - a.Y;
            }
            else
            {
                e.Ax = b.X; e.Ay = b.Y; e.By = a.Y;
                e.Dx = a.X - b.X; e.Dy = a.Y - b.Y;
            }
            if (a.X < b.X) { e.MinX = a.X; e.MaxX = b.X; }
            else { e.MinX = b.X; e.MaxX = a.X; }
            raw[edgeCount++] = e;

            int b0 = Math.Clamp((int)((e.Ay - bTop) * invBandH), 0, LassoBands - 1);
            int b1 = Math.Clamp((int)((e.By - bTop) * invBandH), 0, LassoBands - 1);
            for (int k = b0; k <= b1; k++) bandCounts[k]++;
        }

        int total = 0;
        for (int k = 0; k < LassoBands; k++)
        {
            bandOffsets[k] = total;
            total += bandCounts[k];
            bandCounts[k] = 0;
        }

        if (t_bandEdges is null || t_bandEdges.Length < total) t_bandEdges = new LassoEdge[Math.Max(total, 1024)];
        bandEdges = t_bandEdges;

        for (int i = 0; i < edgeCount; i++)
        {
            ref readonly var e = ref raw[i];
            int b0 = Math.Clamp((int)((e.Ay - bTop) * invBandH), 0, LassoBands - 1);
            int b1 = Math.Clamp((int)((e.By - bTop) * invBandH), 0, LassoBands - 1);
            for (int k = b0; k <= b1; k++)
            {
                bandEdges[bandOffsets[k] + bandCounts[k]++] = e;
            }
        }
    }

    private static bool PointInBands(
        LassoEdge[] bandEdges, int[] bandOffsets, int[] bandCounts,
        float bTop, float invBandH, float x, float y)
    {
        int band = (int)((y - bTop) * invBandH);
        if ((uint)band >= LassoBands) band = band < 0 ? 0 : LassoBands - 1;
        int start = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bandOffsets), band);
        int count = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bandCounts), band);
        ref LassoEdge edgeRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bandEdges), start);
        bool inside = false;
        for (int i = 0; i < count; i++)
        {
            ref readonly var e = ref Unsafe.Add(ref edgeRef, i);
            if (y < e.Ay || y >= e.By) continue;
            if (x >= e.MaxX) continue;
            if (x < e.MinX) { inside = !inside; continue; }
            if ((x - e.Ax) * e.Dy < e.Dx * (y - e.Ay)) inside = !inside;
        }
        return inside;
    }

    /// <summary>Even-odd point-in-polygon test.</summary>
    public static bool PointInPolygon(ReadOnlySpan<Vector2> poly, float x, float y)
    {
        bool inside = false;
        int len = poly.Length;
        for (int i = 0, j = len - 1; i < len; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            bool ay = a.Y > y;
            if (ay == (b.Y > y)) continue;
            if (a.X <= x && b.X <= x) continue;
            if (a.X > x && b.X > x) { inside = !inside; continue; }
            float dy = b.Y - a.Y;
            float lhs = (x - a.X) * dy;
            float rhs = (b.X - a.X) * (y - a.Y);
            if (dy > 0f ? lhs < rhs : lhs > rhs) inside = !inside;
        }
        return inside;
    }

    /// <summary>Builds the command that applies a similarity transform to the selection.</summary>
    public static IUndoCommand Transform(Selection sel, Matrix3x2 m, string name)
    {
        var cmd = new CompositeCommand(name);
        if (sel.Strokes.Count > 0)
        {
            var moved = new Stroke[sel.Strokes.Count];
            for (int i = 0; i < moved.Length; i++) moved[i] = sel.Strokes[i].Transformed(m);
            cmd.Add(new StrokesCommand(name, sel.Strokes.ToArray(), moved));
        }
        foreach (var t in sel.Texts) cmd.Add(new TextCommand(name, t, Transformed(t, m)));
        foreach (var i in sel.Images) cmd.Add(new ImageCommand(name, i, i.Transformed(m)));
        return cmd;
    }

    /// <summary>Colors the ink of the selection; with <paramref name="tape"/> set its tape instead.</summary>
    public static IUndoCommand Recolor(Selection sel, uint color, bool tape = false)
    {
        var old = sel.Strokes.FindAll(s => s.IsTape == tape);
        return new StrokesCommand(tape ? "Tape color" : "Recolor", old.ToArray(), old.ConvertAll(s => s.WithColor(color)).ToArray());
    }

    /// <summary>The writing on a sticky note: it moves and goes away with the note.</summary>
    public static List<Stroke> WritingOn(Page page, TextContainer note)
    {
        var hits = new List<Stroke>();
        if (!note.IsNote) return hits;
        var paper = note.NoteRect;
        page.StrokeIndex.Query(paper, hits);
        hits.RemoveAll(s => s.Z < note.Z || s.Layer != note.Layer || !paper.Contains(s.Bounds.CenterX, s.Bounds.CenterY)
            || s.Bounds.Width > paper.Width * 1.2f || s.Bounds.Height > paper.Height * 1.2f);
        hits.Sort(static (a, b) => a.Z.CompareTo(b.Z));
        return hits;
    }

    /// <summary>Everything on the page that can be changed.</summary>
    public static void SelectAll(Page page, Selection into)
    {
        into.Clear();
        foreach (var s in page.Strokes) if (page.IsEditable(s.Layer)) into.Strokes.Add(s);
        foreach (var t in page.Texts) if (page.IsEditable(t.Layer)) into.Texts.Add(t);
        foreach (var i in page.Images) if (!i.Locked && page.IsEditable(i.Layer)) into.Images.Add(i);
    }

    public static IUndoCommand Delete(Selection sel)
    {
        var cmd = new CompositeCommand("Delete");
        if (sel.Strokes.Count > 0) cmd.Add(new StrokesCommand("Delete", sel.Strokes.ToArray(), null));
        foreach (var t in sel.Texts) cmd.Add(new TextCommand("Delete", t, null));
        foreach (var i in sel.Images) cmd.Add(new ImageCommand("Delete", i, null));
        return cmd;
    }

    /// <summary>Text under a move, resize or turn: the corner follows, the box and its note grow, the letters keep their size.</summary>
    public static TextContainer Transformed(TextContainer t, Matrix3x2 m)
    {
        float scale = MathF.Sqrt(MathF.Abs(m.M11 * m.M22 - m.M12 * m.M21));
        bool sameSize = MathF.Abs(scale - 1f) < 1e-4f;
        if (!t.IsNote)
        {
            var at = Vector2.Transform(new Vector2(t.X, t.Y), m);
            return t.With(at.X, at.Y, t.Width * scale, measuredHeight: sameSize ? t.MeasuredHeight : 0);
        }
        // The paper scales, not the margin inside it.
        var r = t.NoteRect;
        var corner = Vector2.Transform(new Vector2(r.Left, r.Top), m);
        float w = MathF.Max(r.Width * scale, 72f), h = MathF.Max((t.MinHeight + 2 * TextContainer.NotePadY) * scale, 56f);
        return t.With(corner.X + TextContainer.NotePadX, corner.Y + TextContainer.NotePadY, w - 2 * TextContainer.NotePadX,
            measuredHeight: sameSize ? t.MeasuredHeight : 0, minHeight: h - 2 * TextContainer.NotePadY);
    }

    /// <summary>Puts the selection above or below everything else on the page; imported PDF pages stay at the very back.</summary>
    public static IUndoCommand? Restack(Page page, Selection sel, bool front)
    {
        if (sel.IsEmpty) return null;
        var all = new List<(long Z, object Item)>();
        foreach (var s in sel.Strokes) all.Add((s.Z, s));
        foreach (var t in sel.Texts) all.Add((t.Z, t));
        foreach (var i in sel.Images) all.Add((i.Z, i));
        all.Sort(static (a, b) => a.Z.CompareTo(b.Z));
        long low = long.MaxValue, floor = long.MinValue;
        foreach (var s in page.Strokes) low = Math.Min(low, s.Z);
        foreach (var t in page.Texts) low = Math.Min(low, t.Z);
        foreach (var i in page.Images) if (!i.Locked) low = Math.Min(low, i.Z); else floor = Math.Max(floor, i.Z);
        // Equal z is fine: pictures and notes cover ink of the same z, and locked pages are painted first.
        long z = low - all.Count;
        var cmd = new CompositeCommand(front ? "Bring to front" : "Send to back");
        foreach (var (_, item) in all)
        {
            long to = front ? page.NextZ() : Math.Max(z++, floor == long.MinValue ? long.MinValue : floor);
            cmd.Add(item switch
            {
                Stroke s => new StrokesCommand(cmd.Name, new[] { s }, new[] { s.WithZ(to) }),
                TextContainer t => new TextCommand(cmd.Name, t, t.With(z: to)),
                _ => new ImageCommand(cmd.Name, (ImageItem)item, ((ImageItem)item).With(z: to)),
            });
        }
        return cmd;
    }

    /// <summary>Moves the selection to another layer; it keeps its look and its order within the layer.</summary>
    public static IUndoCommand ToLayer(Selection sel, int layer)
    {
        var cmd = new CompositeCommand("Move to layer");
        if (sel.Strokes.Count > 0) cmd.Add(new StrokesCommand("Move to layer", sel.Strokes.ToArray(), sel.Strokes.ConvertAll(s => s.WithLayer(layer))));
        foreach (var t in sel.Texts) cmd.Add(new TextCommand("Move to layer", t, t.With(layer: layer)));
        foreach (var i in sel.Images) cmd.Add(new ImageCommand("Move to layer", i, i.With(layer: layer)));
        return cmd;
    }

    /// <summary>Copies of the selection with fresh ids on the active layer, new Z on top, offset by (dx, dy). Used by paste and duplicate.</summary>
    public static IUndoCommand PasteCopies(Page page, IReadOnlyList<Stroke> strokes, IReadOnlyList<TextContainer> texts, float dx, float dy,
        IReadOnlyList<ImageItem>? images = null, string name = "Paste")
    {
        var cmd = new CompositeCommand(name);
        int layer = page.ActiveLayer;
        foreach (var i in images ?? Array.Empty<ImageItem>())
            cmd.Add(new ImageCommand(name, null, i.With(frame: i.Frame.Offset(dx, dy), id: IdGenerator.Next(), z: page.NextZ(), layer: layer)));
        var m = Matrix3x2.CreateTranslation(dx, dy);
        if (strokes.Count > 0)
        {
            var copies = new Stroke[strokes.Count];
            for (int i = 0; i < copies.Length; i++)
                copies[i] = strokes[i].Transformed(m, IdGenerator.Next(), page.NextZ()).WithLayer(layer);
            cmd.Add(new StrokesCommand(name, null, copies));
        }
        foreach (var t in texts)
            cmd.Add(new TextCommand(name, null, t.With(t.X + dx, t.Y + dy, id: IdGenerator.Next(), z: page.NextZ(), layer: layer)));
        return cmd;
    }

    /// <summary>Distance between copies pasted on the same spot, so that each one stays visible.</summary>
    public const float PasteStep = 16f;

    /// <summary>
    /// How far to move the copied ink (whose bounds are <paramref name="bounds"/>) to paste it at <paramref name="at"/>:
    /// one step further for each repeat, and never exactly on top of the original.
    /// </summary>
    public static Vector2 PasteOffset(RectF bounds, Vector2 at, int repeat)
    {
        var d = new Vector2(at.X - bounds.Left, at.Y - bounds.Top);
        if (MathF.Abs(d.X) < PasteStep * 0.5f && MathF.Abs(d.Y) < PasteStep * 0.5f) repeat++;
        return d + new Vector2(PasteStep * Math.Max(repeat, 0));
    }

    /// <summary>
    /// <paramref name="last"/> if it is in view (NaN: there is none), else a point near the top left of the part of the page
    /// that is in view.
    /// </summary>
    public static Vector2 InsertionPoint(Vector2 last, RectF visible, PageLayout layout)
    {
        if (visible.Contains(last.X, last.Y)) return last;
        var area = visible;
        if (layout.Mode == PageMode.Fixed)
        {
            var onSheet = visible.Intersect(layout.Bounds);
            if (!onSheet.IsEmpty) area = onSheet;
        }
        return new Vector2(area.Left + MathF.Min(96f, area.Width * 0.15f), area.Top + MathF.Min(96f, area.Height * 0.15f));
    }

    /// <summary>
    /// Insert Space: everything whose top (or left, for horizontal) is past <paramref name="at"/> moves by
    /// <paramref name="delta"/>. Negative delta pulls content back (never past the line).
    /// </summary>
    public static IUndoCommand? InsertSpace(Page page, float at, float delta, bool vertical)
    {
        if (!float.IsFinite(at) || !float.IsFinite(delta) || MathF.Abs(delta) < 0.5f) return null;
        if (delta < 0f)
        {
            // Pulling content back must never cross the insertion line `at`.
            float earliest = float.PositiveInfinity;
            foreach (var s in page.Strokes)
            {
                if (!page.IsEditable(s.Layer)) continue;
                float start = vertical ? s.Bounds.Top : s.Bounds.Left;
                if (start >= at && start < earliest) earliest = start;
            }
            foreach (var t in page.Texts)
            {
                if (!page.IsEditable(t.Layer)) continue;
                float start = vertical ? t.Y : t.X;
                if (start >= at && start < earliest) earliest = start;
            }
            foreach (var i in page.Images)
            {
                if (i.Locked || !page.IsEditable(i.Layer)) continue;
                float start = vertical ? i.Bounds.Top : i.Bounds.Left;
                if (start >= at && start < earliest) earliest = start;
            }
            if (!float.IsFinite(earliest)) return null;
            delta = MathF.Max(delta, at - earliest);
            if (MathF.Abs(delta) < 0.5f) return null;
        }
        int estCap = Math.Min(page.Strokes.Count, Math.Max(16, page.Strokes.Count / 2));
        var movedOld = new List<Stroke>(estCap);
        var movedNew = new List<Stroke>(estCap);
        var m = vertical ? Matrix3x2.CreateTranslation(0, delta) : Matrix3x2.CreateTranslation(delta, 0);
        foreach (var s in page.Strokes)
        {
            float start = vertical ? s.Bounds.Top : s.Bounds.Left;
            if (start < at || !page.IsEditable(s.Layer)) continue;
            movedOld.Add(s);
            movedNew.Add(s.Transformed(m));
        }
        var cmd = new CompositeCommand("Insert space");
        if (movedOld.Count > 0) cmd.Add(new StrokesCommand("Insert space", movedOld, movedNew));
        foreach (var t in page.Texts)
        {
            float start = vertical ? t.Y : t.X;
            if (start < at || !page.IsEditable(t.Layer)) continue;
            cmd.Add(new TextCommand("Insert space", t, vertical ? t.MovedTo(t.X, t.Y + delta) : t.MovedTo(t.X + delta, t.Y)));
        }
        foreach (var i in page.Images)
        {
            if (i.Locked || (vertical ? i.Bounds.Top : i.Bounds.Left) < at || !page.IsEditable(i.Layer)) continue;
            cmd.Add(new ImageCommand("Insert space", i, i.Transformed(m)));
        }
        return cmd.Count > 0 ? cmd : null;
    }

    /// <summary>Uniform scale around an anchor, as produced by dragging a corner handle.</summary>
    public static Matrix3x2 ScaleAround(Vector2 anchor, float scale) =>
        Matrix3x2.CreateTranslation(-anchor) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(anchor);

    public static Matrix3x2 RotateAround(Vector2 center, float radians) =>
        Matrix3x2.CreateTranslation(-center) * Matrix3x2.CreateRotation(radians) * Matrix3x2.CreateTranslation(center);
}
