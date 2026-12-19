using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Ink;

namespace Nib.Core.Editing;

public enum FillOutcome : byte
{
    /// <summary>A closed area was found; <see cref="FillResult.Contours"/> holds its outline and holes.</summary>
    Filled,
    /// <summary>The area around the tap leaks out to the edge of the search window: it is not closed.</summary>
    NotClosed,
    /// <summary>The tap landed on a line, not inside an area.</summary>
    OnLine,
    /// <summary>The tap is outside the search window (or the input is unusable).</summary>
    Outside,
}

public sealed class FillResult
{
    public FillOutcome Outcome { get; }
    /// <summary>Contours ready for <see cref="FillShape.Create"/> (empty unless <see cref="FillOutcome.Filled"/>).</summary>
    public InkPoint[] Contours { get; }
    /// <summary>Bounds of the outline, page units.</summary>
    public RectF Bounds { get; }
    /// <summary>Grid cell size that was used, page units.</summary>
    public float CellSize { get; }

    internal FillResult(FillOutcome outcome, InkPoint[] contours, RectF bounds, float cell)
    {
        Outcome = outcome;
        Contours = contours;
        Bounds = bounds;
        CellSize = cell;
    }

    internal static FillResult Fail(FillOutcome o, float cell) => new(o, Array.Empty<InkPoint>(), RectF.Empty, cell);
}

/// <summary>
/// Bucket fill on vector ink. The strokes near the tap are drawn into a temporary grid (each one as thick as its nib plus a
/// small gap tolerance, so lines that nearly touch still close an area). The empty cells around the tap are flood-filled;
/// if the flood reaches the edge of the search window the area is open and nothing is filled. Otherwise the area grows
/// into the surrounding ink up to the strokes' centerlines (so no paper shows between fill and ink), and its boundary is
/// traced and simplified back into vector contours: the outline plus any holes (islands such as a ring's inside).
/// Highlighter, watercolor and existing fills are not boundaries. Pure geometry, no UI; safe on any thread.
/// </summary>
public static class RegionFill
{
    /// <summary>Largest grid; bigger windows use coarser cells.</summary>
    public const int MaxCells = 2_500_000;
    private const int MaxGrowCells = 16;

    // Ink: nib plus gap tolerance (blocks the flood). Nib: the nib alone. Core: the centerline.
    private const byte Ink = 1, Core = 2, Region = 4, Grow = 8, Edge = 16, Nib = 32;
    private static readonly int[] Dx = { 1, 0, -1, 0 };
    private static readonly int[] Dy = { 0, 1, 0, -1 };

    /// <param name="strokes">Strokes that may bound the area (fills and background inks are skipped).</param>
    /// <param name="seed">The tap, page units.</param>
    /// <param name="window">Search area, page units. An area that reaches its edge counts as open.</param>
    /// <param name="cell">Grid resolution, page units (about one screen pixel works well).</param>
    /// <param name="gap">Gaps narrower than about twice this (page units) still close an area.</param>
    public static unsafe FillResult Compute(IReadOnlyList<Stroke> strokes, Vector2 seed, RectF window, float cell, float gap)
    {
        if (Native.NibNative.IsAvailable)
            return ComputeNative(strokes, seed, window, cell, gap);
        return ComputeManaged(strokes, seed, window, cell, gap);
    }

    private static unsafe FillResult ComputeNative(IReadOnlyList<Stroke> strokes, Vector2 seed, RectF window, float cell, float gap)
    {
        int n = strokes.Count;
        int totalPts = 0;
        for (int i = 0; i < n; i++)
        {
            var s = strokes[i];
            if (!s.IsBackground) totalPts += s.PointCount;
        }
        var descs = n > 0 ? ArrayPool<Native.NibNative.NativeStrokeDesc>.Shared.Rent(n) : Array.Empty<Native.NibNative.NativeStrokeDesc>();
        var flatPts = totalPts > 0 ? ArrayPool<InkPoint>.Shared.Rent(totalPts) : Array.Empty<InkPoint>();
        try
        {
            fixed (InkPoint* pFlat = flatPts)
            fixed (Native.NibNative.NativeStrokeDesc* pDesc = descs)
            {
                int off = 0;
                for (int i = 0; i < n; i++)
                {
                    var s = strokes[i];
                    var pts = s.Points;
                    if (s.IsBackground || pts.Length == 0)
                    {
                        descs[i] = new Native.NibNative.NativeStrokeDesc { Points = null, Count = 0, Width = s.Width, IsBackground = 1 };
                        continue;
                    }
                    pts.CopyTo(flatPts.AsSpan(off, pts.Length));
                    descs[i] = new Native.NibNative.NativeStrokeDesc
                    {
                        Points = pFlat + off,
                        Count = pts.Length,
                        Width = s.Width,
                        IsBackground = 0,
                    };
                    off += pts.Length;
                }
                var nr = Native.NibNative.nib_region_fill(
                    n > 0 ? pDesc : null, n,
                    seed.X, seed.Y,
                    window.Left, window.Top, window.Right, window.Bottom,
                    cell, gap);
                var outcome = (FillOutcome)nr.Outcome;
                if (outcome != FillOutcome.Filled || nr.PointCount <= 0 || nr.Points == null)
                    return FillResult.Fail(outcome, nr.CellSize);
                var outPts = new InkPoint[nr.PointCount];
                new ReadOnlySpan<InkPoint>(nr.Points, nr.PointCount).CopyTo(outPts);
                return new FillResult(FillOutcome.Filled, outPts, new RectF(nr.BoundsL, nr.BoundsT, nr.BoundsR, nr.BoundsB), nr.CellSize);
            }
        }
        finally
        {
            if (n > 0) ArrayPool<Native.NibNative.NativeStrokeDesc>.Shared.Return(descs);
            if (totalPts > 0) ArrayPool<InkPoint>.Shared.Return(flatPts);
        }
    }

    private static FillResult ComputeManaged(IReadOnlyList<Stroke> strokes, Vector2 seed, RectF window, float cell, float gap)
    {
        if (window.IsEmpty || !float.IsFinite(seed.X) || !float.IsFinite(seed.Y) || !window.Contains(seed.X, seed.Y)
            || !(cell > 0f) || !float.IsFinite(cell))
            return FillResult.Fail(FillOutcome.Outside, cell);
        gap = float.IsFinite(gap) && gap > 0f ? gap : 0f;
        cell = MathF.Max(cell, MathF.Sqrt(window.Width * window.Height / MaxCells));
        float ox = window.Left, oy = window.Top;
        int w = Math.Max(3, (int)MathF.Ceiling(window.Width / cell));
        int h = Math.Max(3, (int)MathF.Ceiling(window.Height / cell));
        while ((long)w * h > MaxCells)
        {
            cell *= 1.05f;
            w = Math.Max(3, (int)MathF.Ceiling(window.Width / cell));
            h = Math.Max(3, (int)MathF.Ceiling(window.Height / cell));
        }

        var mask = new byte[w * h];
        float maxInkRadius = Rasterize(strokes, mask, w, h, ox, oy, cell, gap);

        int si = (int)MathF.Floor((seed.X - ox) / cell), sj = (int)MathF.Floor((seed.Y - oy) / cell);
        si = Math.Clamp(si, 0, w - 1);
        sj = Math.Clamp(sj, 0, h - 1);
        if ((mask[sj * w + si] & Ink) != 0) return FillResult.Fail(FillOutcome.OnLine, cell);

        int[] queue = ArrayPool<int>.Shared.Rent(w * h);
        try
        {
            // 1. Flood the empty cells around the tap (4-connected, so an 8-connected line of ink always seals it).
            int head = 0, tail = 0, edgeCount = 0;
            int minI = si, maxI = si, minJ = sj, maxJ = sj;
            mask[sj * w + si] |= Region;
            queue[tail++] = sj * w + si;
            while (head < tail)
            {
                int c = queue[head++];
                int ci = c % w, cj = c / w;
                if (ci == 0 || cj == 0 || ci == w - 1 || cj == h - 1) return FillResult.Fail(FillOutcome.NotClosed, cell);
                if (ci < minI) minI = ci;
                if (ci > maxI) maxI = ci;
                if (cj < minJ) minJ = cj;
                if (cj > maxJ) maxJ = cj;
                for (int d = 0; d < 4; d++)
                {
                    int n = c + Dx[d] + Dy[d] * w;
                    byte m = mask[n];
                    if ((m & Region) != 0) continue;
                    if ((m & Ink) != 0)
                    {
                        if ((mask[c] & Edge) == 0) { mask[c] |= Edge; edgeCount++; }
                        continue;
                    }
                    mask[n] = (byte)(m | Region);
                    queue[tail++] = n;
                }
            }

            // 2. Grow into the bounding ink up to its centerline (never across it), a few cells at most. Steps are 4-connected,
            //    so reaching around a corner takes up to √2 times the ink radius. The gap-tolerance halo outside the nib is
            //    only crossed as deep as it is thick, so the fill closes a gap up to the line's ends without spilling out of it.
            int grow = Math.Clamp((int)MathF.Ceiling(maxInkRadius * 1.5f) + 2, 2, MaxGrowCells);
            int haloLayers = (int)MathF.Ceiling(gap * 1.42f / cell) + 1;
            var frontier = new List<int>(edgeCount);
            for (int q = 0; q < tail; q++) if ((mask[queue[q]] & Edge) != 0) frontier.Add(queue[q]);
            var reached = new List<int>(frontier);
            var next = new List<int>(edgeCount);
            for (int layer = 0; layer < grow && frontier.Count > 0; layer++)
            {
                next.Clear();
                foreach (int c in frontier)
                {
                    int ci = c % w, cj = c / w;
                    for (int d = 0; d < 4; d++)
                    {
                        int ni = ci + Dx[d], nj = cj + Dy[d];
                        if ((uint)ni >= (uint)w || (uint)nj >= (uint)h) continue;
                        int n = nj * w + ni;
                        byte m = mask[n];
                        if ((m & (Region | Grow | Core)) != 0 || (m & Ink) == 0) continue;
                        if ((m & Nib) == 0 && layer >= haloLayers) continue;
                        mask[n] = (byte)(m | Grow);
                        next.Add(n);
                    }
                }
                reached.AddRange(next);
                (frontier, next) = (next, frontier);
            }
            // Then one cell into the centerline itself, so the edge lies on it rather than at the ink's inner edge.
            foreach (int c in reached)
            {
                int ci = c % w, cj = c / w;
                for (int d = 0; d < 4; d++)
                {
                    int ni = ci + Dx[d], nj = cj + Dy[d];
                    if ((uint)ni >= (uint)w || (uint)nj >= (uint)h) continue;
                    int n = nj * w + ni;
                    if ((mask[n] & (Core | Region | Grow)) == Core) mask[n] |= Grow;
                }
            }
            grow++;
            minI = Math.Max(0, minI - grow); maxI = Math.Min(w - 1, maxI + grow);
            minJ = Math.Max(0, minJ - grow); maxJ = Math.Min(h - 1, maxJ + grow);

            // 3. Trace the boundary and turn it back into vector contours.
            var loops = Trace(mask, w, h, minI, minJ, maxI, maxJ, ox, oy, cell);
            return BuildContours(loops, cell);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
        }
    }

    /// <summary>Marks ink cells (nib + gap), nib cells and core cells (the centerline). Returns the largest ink radius in cells.</summary>
    private static float Rasterize(IReadOnlyList<Stroke> strokes, byte[] mask, int w, int h, float ox, float oy, float cell, float gap)
    {
        float inv = 1f / cell;
        const float coreR = 0.75f; // any cell a line passes through has its center within √½ cell of it
        float maxR = 0f;
        for (int si = 0; si < strokes.Count; si++)
        {
            var s = strokes[si];
            if (s.IsBackground) continue;
            float r = MathF.Max((s.Width * 0.5f + gap) * inv, coreR);
            float nib = MathF.Max(s.Width * 0.5f * inv, coreR);
            if (r > maxR) maxR = r;
            var pts = s.Points;
            float px = (pts[0].X - ox) * inv - 0.5f, py = (pts[0].Y - oy) * inv - 0.5f;
            if (pts.Length == 1) { Capsule(mask, w, h, px, py, px, py, r, nib, coreR); continue; }
            for (int i = 1; i < pts.Length; i++)
            {
                float qx = (pts[i].X - ox) * inv - 0.5f, qy = (pts[i].Y - oy) * inv - 0.5f;
                if (i < pts.Length - 1 && (qx - px) * (qx - px) + (qy - py) * (qy - py) < 0.04f) continue; // sub-cell steps
                Capsule(mask, w, h, px, py, qx, qy, r, nib, coreR);
                px = qx; py = qy;
            }
        }
        return maxR;
    }

    private static void Capsule(byte[] mask, int w, int h, float ax, float ay, float bx, float by, float r, float nib, float coreR)
    {
        int i0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, bx) - r)), i1 = Math.Min(w - 1, (int)MathF.Ceiling(MathF.Max(ax, bx) + r));
        int j0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, by) - r)), j1 = Math.Min(h - 1, (int)MathF.Ceiling(MathF.Max(ay, by) + r));
        if (i0 > i1 || j0 > j1) return;
        float vx = bx - ax, vy = by - ay;
        float len2 = vx * vx + vy * vy;
        float inv = len2 > 1e-12f ? 1f / len2 : 0f;
        float r2 = r * r, n2 = nib * nib, c2 = coreR * coreR;
        for (int j = j0; j <= j1; j++)
        {
            int row = j * w;
            for (int i = i0; i <= i1; i++)
            {
                float t = ((i - ax) * vx + (j - ay) * vy) * inv;
                t = t < 0f ? 0f : t > 1f ? 1f : t;
                float dx = ax + t * vx - i, dy = ay + t * vy - j;
                float d2 = dx * dx + dy * dy;
                if (d2 > r2) continue;
                mask[row + i] |= d2 <= c2 ? (byte)(Ink | Nib | Core) : d2 <= n2 ? (byte)(Ink | Nib) : Ink;
            }
        }
    }

    /// <summary>
    /// Follows the cell edges between filled and empty cells (filled always on the left of travel), returning closed lattice
    /// loops in page units. At a vertex where two filled cells touch only diagonally the loop turns to hug the cell it came
    /// along, keeping 4-connected pieces apart.
    /// </summary>
    private static List<List<Vector2>> Trace(byte[] mask, int w, int h, int minI, int minJ, int maxI, int maxJ, float ox, float oy, float cell)
    {
        int bw = maxI - minI + 1, bh = maxJ - minJ + 1;
        int vw = bw + 1;
        var outBits = new byte[vw * (bh + 1)];
        int total = 0;
        bool Filled(int i, int j) => (uint)i < (uint)w && (uint)j < (uint)h && (mask[j * w + i] & (Region | Grow)) != 0;
        for (int j = minJ; j <= maxJ; j++)
        for (int i = minI; i <= maxI; i++)
        {
            if (!Filled(i, j)) continue;
            int li = i - minI, lj = j - minJ;
            if (!Filled(i, j - 1)) { outBits[lj * vw + li + 1] |= 1 << 2; total++; }       // top: west
            if (!Filled(i, j + 1)) { outBits[(lj + 1) * vw + li] |= 1 << 0; total++; }     // bottom: east
            if (!Filled(i - 1, j)) { outBits[lj * vw + li] |= 1 << 1; total++; }           // left: south
            if (!Filled(i + 1, j)) { outBits[(lj + 1) * vw + li + 1] |= 1 << 3; total++; } // right: north
        }

        var loops = new List<List<Vector2>>();
        for (int pass = 0; pass < 2; pass++)
        {
            for (int v = 0; v < outBits.Length; v++)
            {
                byte bits = outBits[v];
                if (bits == 0 || (pass == 0 && (bits & (bits - 1)) != 0)) continue; // first pass: plain vertices only
                var loop = Follow(outBits, vw, v, ref total);
                if (loop is null) continue;
                var pts = new List<Vector2>(loop.Count);
                foreach (int lv in loop) pts.Add(new Vector2(ox + (minI + lv % vw) * cell, oy + (minJ + lv / vw) * cell));
                loops.Add(pts);
            }
        }
        return loops;
    }

    private static List<int>? Follow(byte[] outBits, int vw, int v0, ref int budget)
    {
        int d = System.Numerics.BitOperations.TrailingZeroCount(outBits[v0]);
        outBits[v0] &= (byte)~(1 << d);
        budget--;
        var corners = new List<int> { v0 };
        int cur = v0 + Dx[d] + Dy[d] * vw;
        int guard = budget + 2;
        while (cur != v0)
        {
            if (guard-- <= 0) return null;
            byte bits = outBits[cur];
            int nd = -1;
            int left = (d + 3) & 3, right = (d + 1) & 3;
            if ((bits & (1 << left)) != 0) nd = left;
            else if ((bits & (1 << d)) != 0) nd = d;
            else if ((bits & (1 << right)) != 0) nd = right;
            if (nd < 0) return null; // cannot happen on a consistent edge set
            outBits[cur] &= (byte)~(1 << nd);
            budget--;
            if (nd != d) corners.Add(cur);
            d = nd;
            cur += Dx[d] + Dy[d] * vw;
        }
        return corners.Count >= 3 ? corners : null;
    }

    private static FillResult BuildContours(List<List<Vector2>> loops, float cell)
    {
        // Filled-on-the-left lattice loops: the outline has negative shoelace area in page coordinates (y down), holes positive.
        int outer = -1;
        double outerArea = 0;
        var areas = new double[loops.Count];
        for (int i = 0; i < loops.Count; i++)
        {
            areas[i] = SignedArea(loops[i]);
            if (areas[i] < outerArea) { outerArea = areas[i]; outer = i; }
        }
        if (outer < 0) return FillResult.Fail(FillOutcome.NotClosed, cell);

        float eps = cell * 0.6f; // the edge sits under the ink's centerline; this keeps it there
        var keep = new List<List<Vector2>> { Simplify(loops[outer], eps) };
        for (int i = 0; i < loops.Count; i++)
        {
            if (i == outer) continue;
            double a = Math.Abs(areas[i]);
            // Holes that are only a stroke's centerline (text written inside the area) lie under the ink: drop them.
            // Real islands (a ring's inside, the counter of an "o") stay.
            if (a < 6.0 * cell * cell || a / Perimeter(loops[i]) < cell) continue;
            if (areas[i] < 0 && a < 0.01 * Math.Abs(outerArea)) continue; // a stray second outline: ignore
            keep.Add(Simplify(loops[i], eps));
        }

        int total = 0;
        foreach (var k in keep) if (k.Count >= 3) total += k.Count;
        if (keep[0].Count < 3) return FillResult.Fail(FillOutcome.NotClosed, cell);
        var pts = new InkPoint[total];
        int idx = 0, contour = 0;
        float l = float.PositiveInfinity, t = float.PositiveInfinity, r = float.NegativeInfinity, b = float.NegativeInfinity;
        foreach (var k in keep)
        {
            if (k.Count < 3) continue;
            // Reverse: the outline becomes positive (the geometry builder's orientation) and holes negative.
            for (int i = k.Count - 1; i >= 0; i--)
            {
                var p = k[i];
                pts[idx++] = new InkPoint(p.X, p.Y, 1f, 0f, 0f, -1f, contour);
                if (contour == 0)
                {
                    if (p.X < l) l = p.X;
                    if (p.X > r) r = p.X;
                    if (p.Y < t) t = p.Y;
                    if (p.Y > b) b = p.Y;
                }
            }
            contour++;
        }
        return new FillResult(FillOutcome.Filled, pts, new RectF(l, t, r, b), cell);
    }

    private static double SignedArea(List<Vector2> p)
    {
        double a = 0;
        for (int i = 0, j = p.Count - 1; i < p.Count; j = i++) a += (double)p[j].X * p[i].Y - (double)p[i].X * p[j].Y;
        return a * 0.5;
    }

    private static double Perimeter(List<Vector2> p)
    {
        double s = 0;
        for (int i = 0, j = p.Count - 1; i < p.Count; j = i++) s += Vector2.Distance(p[i], p[j]);
        return Math.Max(s, 1e-9);
    }

    /// <summary>Douglas-Peucker on a closed loop: split at the point farthest from the first, simplify both halves.</summary>
    private static List<Vector2> Simplify(List<Vector2> loop, float eps)
    {
        int n = loop.Count;
        if (n <= 4) return loop;
        int far = 0;
        float best = -1f;
        for (int i = 1; i < n; i++)
        {
            float d = Vector2.DistanceSquared(loop[0], loop[i]);
            if (d > best) { best = d; far = i; }
        }
        var keep = new bool[n + 1];
        keep[0] = keep[far] = keep[n] = true;
        var ring = new Vector2[n + 1];
        for (int i = 0; i < n; i++) ring[i] = loop[i];
        ring[n] = loop[0];
        Dp(ring, 0, far, eps * eps, keep);
        Dp(ring, far, n, eps * eps, keep);
        var result = new List<Vector2>();
        for (int i = 0; i < n; i++) if (keep[i]) result.Add(ring[i]);
        return result.Count >= 3 ? result : loop;
    }

    private static void Dp(Vector2[] p, int a, int b, float eps2, bool[] keep)
    {
        // Iterative to stay safe on very long boundaries.
        var stack = new Stack<(int, int)>();
        stack.Push((a, b));
        while (stack.Count > 0)
        {
            var (s, e) = stack.Pop();
            if (e - s < 2) continue;
            float best = -1f;
            int idx = -1;
            for (int i = s + 1; i < e; i++)
            {
                float d = Stroke.SegmentDistanceSquared(p[i].X, p[i].Y, p[s].X, p[s].Y, p[e].X, p[e].Y);
                if (d > best) { best = d; idx = i; }
            }
            if (best > eps2)
            {
                keep[idx] = true;
                stack.Push((s, idx));
                stack.Push((idx, e));
            }
        }
    }
}
