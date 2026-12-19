using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.Core.Editing;

/// <summary>
/// Stroke eraser (removes whole strokes it touches) and pixel eraser (cuts strokes where the eraser
/// passes, interpolating exact cut points). The eraser is swept as a capsule from its previous to its
/// current position, so fast eraser motion never skips over ink. Candidate strokes come from the
/// spatial index, so cost is O(strokes near the eraser).
/// </summary>
public sealed class StrokeEraser
{
    private readonly List<Stroke> _candidates = new(64);
    private readonly List<InkPoint> _piece = new(256);

    /// <summary>Strokes touched by the eraser capsule (a→b, radius r). Results are appended.</summary>
    public void FindTouched(Page page, float ax, float ay, float bx, float by, float radius, List<Stroke> results)
    {
        if (!(radius >= 0f) || !float.IsFinite(radius)) return;
        _candidates.Clear();
        var query = new RectF(MathF.Min(ax, bx), MathF.Min(ay, by), MathF.Max(ax, bx), MathF.Max(ay, by)).Inflate(radius);
        page.StrokeIndex.Query(query, _candidates);
        for (int i = 0; i < _candidates.Count; i++)
        {
            var s = _candidates[i];
            if (page.IsEditable(s.Layer) && Touches(s, ax, ay, bx, by, radius) && !page.IsCovered(s.Z, s.Layer, bx, by)) results.Add(s);
        }
    }

    /// <summary>True if the stroke's ink (centerline plus local nib radius) intersects the capsule.</summary>
    public static unsafe bool Touches(Stroke s, float ax, float ay, float bx, float by, float radius)
    {
        if (!(radius >= 0f) || !float.IsFinite(radius)) return false;
        if (s.IsFill) return TouchesFill(s, ax, ay, bx, by, radius);
        var pts = s.Points;
        if (Native.NibNative.IsAvailable)
        {
            fixed (InkPoint* pPts = pts)
                return Native.NibNative.nib_eraser_touches(pPts, pts.Length, s.Width, ax, ay, bx, by, radius) != 0;
        }
        float nib = s.Width * 0.5f;
        float reach = radius + nib;
        var cap = new Capsule(ax, ay, bx, by, reach);
        if (pts.Length == 1) return cap.ContainsPoint(pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Length; i++)
        {
            ref readonly var p0 = ref pts[i - 1];
            ref readonly var p1 = ref pts[i];
            if (cap.OverlapsSegmentAabb(p0.X, p0.Y, p1.X, p1.Y)
                && SegmentCapsuleDistanceSquared(p0.X, p0.Y, p1.X, p1.Y, in cap) <= cap.Reach2)
                return true;
        }
        return false;
    }

    /// <summary>
    /// A fill is erased only by rubbing inside it: the eraser's center must be inside the area and clear of its edge by half
    /// the eraser (or a quarter of the fill's size, for fills smaller than the eraser). Fill edges run along the strokes
    /// that bound them, so erasing an outline never takes the fill with it.
    /// </summary>
    private static bool TouchesFill(Stroke s, float ax, float ay, float bx, float by, float radius)
    {
        var b = s.Bounds;
        // Tape is no background of something else: touching it anywhere is enough.
        float margin = s.IsTape ? 0f : MathF.Min(radius * 0.5f, 0.25f * MathF.Min(b.Width, b.Height));
        // Sample the sweep so a fast eraser stroke across a fill still counts.
        float len = MathF.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        int steps = Math.Clamp((int)(len / MathF.Max(radius, 0.5f)) + 1, 1, 64);
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float x = ax + (bx - ax) * t, y = ay + (by - ay) * t;
            if (FillShape.Contains(s, x, y) && FillShape.EdgeDistance(s, x, y) >= margin) return true;
        }
        return false;
    }

    /// <summary>
    /// Pixel eraser: returns the pieces left after cutting away everything within <paramref name="radius"/>
    /// of the capsule, or null if the stroke is untouched. Pieces get fresh ids and keep the original Z.
    /// A fill is never cut into pieces: when touched it is removed whole (an empty list).
    /// </summary>
    public unsafe List<Stroke>? Cut(Stroke s, float ax, float ay, float bx, float by, float radius)
    {
        if (!(radius >= 0f) || !float.IsFinite(radius)) return null;
        if (s.IsFill) return TouchesFill(s, ax, ay, bx, by, radius) ? new List<Stroke>(0) : null;
        var pts = s.Points;
        if (Native.NibNative.IsAvailable)
        {
            fixed (InkPoint* pPts = pts)
            {
                var res = Native.NibNative.nib_eraser_cut(pPts, pts.Length, s.Width, ax, ay, bx, by, radius);
                if (res.Untouched != 0) return null;
                var outPieces = new List<Stroke>(res.PieceCount);
                for (int i = 0; i < res.PieceCount; i++)
                {
                    ref readonly var pc = ref res.Pieces[i];
                    var arr = new InkPoint[pc.Count];
                    new ReadOnlySpan<InkPoint>(res.Points + pc.Start, pc.Count).CopyTo(arr);
                    outPieces.Add(s.WithPoints(arr, IdGenerator.Next()));
                }
                return outPieces;
            }
        }
        var cap = new Capsule(ax, ay, bx, by, radius);
        bool any = false;
        for (int i = 0; i < pts.Length; i++)
            if (cap.ContainsPoint(pts[i].X, pts[i].Y)) { any = true; break; }
        if (!any)
        {
            // The eraser can still slice through a long segment between two outside points.
            bool crosses = false;
            for (int i = 1; i < pts.Length && !crosses; i++)
            {
                ref readonly var p0 = ref pts[i - 1];
                ref readonly var p1 = ref pts[i];
                if (cap.OverlapsSegmentAabb(p0.X, p0.Y, p1.X, p1.Y))
                    crosses = SegmentCapsuleDistanceSquared(p0.X, p0.Y, p1.X, p1.Y, in cap) <= cap.Reach2;
            }
            if (!crosses) return null;
        }

        var pieces = new List<Stroke>(2);
        _piece.Clear();
        bool prevInside = cap.ContainsPoint(pts[0].X, pts[0].Y);
        if (!prevInside) _piece.Add(pts[0]);
        for (int i = 1; i < pts.Length; i++)
        {
            var p0 = pts[i - 1];
            var p1 = pts[i];
            bool inside = cap.ContainsPoint(p1.X, p1.Y);
            if (!prevInside && !inside)
            {
                // Both outside: the segment may still pass through the eraser.
                if (cap.OverlapsSegmentAabb(p0.X, p0.Y, p1.X, p1.Y)
                    && SegmentCapsuleDistanceSquared(p0.X, p0.Y, p1.X, p1.Y, in cap) <= cap.Reach2)
                {
                    float tIn = FindBoundary(p0, p1, in cap, entering: true);
                    float tOut = FindBoundary(p0, p1, in cap, entering: false);
                    _piece.Add(Lerp(p0, p1, tIn));
                    Flush(s, pieces);
                    _piece.Add(Lerp(p0, p1, tOut));
                }
                _piece.Add(p1);
            }
            else if (!prevInside && inside)
            {
                _piece.Add(Lerp(p0, p1, FindBoundary(p0, p1, in cap, entering: true)));
                Flush(s, pieces);
            }
            else if (prevInside && !inside)
            {
                _piece.Add(Lerp(p0, p1, FindBoundary(p0, p1, in cap, entering: false)));
                _piece.Add(p1);
            }
            prevInside = inside;
        }
        Flush(s, pieces);
        return pieces;
    }

    private readonly struct Capsule
    {
        public readonly double Ax, Ay, Vx, Vy, InvLen2, Reach2;
        public readonly float AxF, AyF, BxF, ByF;
        public readonly float MinX, MinY, MaxX, MaxY;

        public Capsule(float ax, float ay, float bx, float by, float reach)
        {
            Ax = ax; Ay = ay;
            AxF = ax; AyF = ay; BxF = bx; ByF = by;
            double vx = (double)bx - ax, vy = (double)by - ay;
            Vx = vx; Vy = vy;
            double len2 = vx * vx + vy * vy;
            InvLen2 = len2 > 0.0 ? 1.0 / len2 : 0.0;
            Reach2 = (double)reach * reach;
            MinX = MathF.Min(ax, bx) - reach;
            MinY = MathF.Min(ay, by) - reach;
            MaxX = MathF.Max(ax, bx) + reach;
            MaxY = MathF.Max(ay, by) + reach;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool OverlapsSegmentAabb(float x0, float y0, float x1, float y1)
        {
            float sx0, sx1;
            if (x0 < x1) { sx0 = x0; sx1 = x1; } else { sx0 = x1; sx1 = x0; }
            if (sx1 < MinX || sx0 > MaxX) return false;
            float sy0, sy1;
            if (y0 < y1) { sy0 = y0; sy1 = y1; } else { sy0 = y1; sy1 = y0; }
            return sy1 >= MinY && sy0 <= MaxY;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double DistanceSquared(double px, double py)
        {
            double t = InvLen2 > 0.0 ? ((px - Ax) * Vx + (py - Ay) * Vy) * InvLen2 : 0.0;
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;
            double dx = Ax + t * Vx - px, dy = Ay + t * Vy - py;
            return dx * dx + dy * dy;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsPoint(float px, float py) =>
            px >= MinX && px <= MaxX && py >= MinY && py <= MaxY && DistanceSquared(px, py) <= Reach2;
    }

    private void Flush(Stroke original, List<Stroke> pieces)
    {
        if (_piece.Count >= 2)
        {
            // Drop slivers shorter than a fraction of the nib: they would read as stray dots.
            float minLen = original.Width * 0.25f;
            float len = 0;
            bool longEnough = minLen <= 0f;
            if (!longEnough)
            {
                for (int i = 1; i < _piece.Count; i++)
                {
                    float dx = _piece[i].X - _piece[i - 1].X, dy = _piece[i].Y - _piece[i - 1].Y;
                    len += MathF.Sqrt(dx * dx + dy * dy);
                    if (len >= minLen) { longEnough = true; break; }
                }
            }
            if (longEnough)
                pieces.Add(original.WithPoints(_piece.ToArray(), IdGenerator.Next()));
        }
        _piece.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SegmentCapsuleDistanceSquared(float p1x, float p1y, float p2x, float p2y, in Capsule cap)
    {
        if (SegmentsIntersect(p1x, p1y, p2x, p2y, cap.AxF, cap.AyF, cap.BxF, cap.ByF)) return 0.0;
        double d = Math.Min(cap.DistanceSquared(p1x, p1y), cap.DistanceSquared(p2x, p2y));
        d = Math.Min(d, Stroke.SegmentDistanceSquared(cap.AxF, cap.AyF, p1x, p1y, p2x, p2y));
        d = Math.Min(d, Stroke.SegmentDistanceSquared(cap.BxF, cap.ByF, p1x, p1y, p2x, p2y));
        return d;
    }

    /// <summary>Bisection for the parameter where the segment p0→p1 crosses the capsule boundary.</summary>
    private static float FindBoundary(in InkPoint p0, in InkPoint p1, in Capsule cap, bool entering)
    {
        // For a both-outside segment, analytically locate the exact closest parameter on p0→p1 to capsule a→b
        // (guaranteed inside the capsule regardless of segment length).
        float lo = 0f, hi = 1f;
        bool startInside = cap.DistanceSquared(p0.X, p0.Y) <= cap.Reach2;
        bool endInside = cap.DistanceSquared(p1.X, p1.Y) <= cap.Reach2;
        if (!startInside && !endInside)
        {
            float best = ClosestParamOnFirst(p0.X, p0.Y, p1.X, p1.Y, in cap);
            if (entering) hi = best; else lo = best;
            startInside = !entering;
        }
        // Invariant: Inside(lo) == startInside, Inside(hi) != startInside. 14 steps → < 1e-4 precision even on long segments.
        float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
        for (int iter = 0; iter < 14; iter++)
        {
            float mid = (lo + hi) * 0.5f;
            float x = p0.X + dx * mid, y = p0.Y + dy * mid;
            bool mi = cap.DistanceSquared(x, y) <= cap.Reach2;
            if (mi == startInside) lo = mid; else hi = mid;
        }
        return entering ? lo : hi;
    }

    /// <summary>Exact parameter t ∈ [0,1] along p0→p1 closest to segment a→b.</summary>
    private static float ClosestParamOnFirst(float p0x, float p0y, float p1x, float p1y, in Capsule cap)
    {
        double vx = (double)p1x - p0x, vy = (double)p1y - p0y;
        double len2 = vx * vx + vy * vy;
        if (len2 <= 1e-12) return 0f;

        // If the two segments intersect, return the exact intersection parameter on p0→p1.
        double denom = vx * cap.Vy - vy * cap.Vx;
        if (Math.Abs(denom) > 1e-12)
        {
            double rx = cap.Ax - p0x, ry = cap.Ay - p0y;
            double t = (rx * cap.Vy - ry * cap.Vx) / denom;
            double u = (rx * vy - ry * vx) / denom;
            if (t >= 0.0 && t <= 1.0 && u >= 0.0 && u <= 1.0) return (float)t;
        }

        // Non-intersecting segments attain their minimum distance at an endpoint-to-segment projection.
        float bestT = 0f;
        double bestD = cap.DistanceSquared(p0x, p0y);

        double d1 = cap.DistanceSquared(p1x, p1y);
        if (d1 < bestD) { bestD = d1; bestT = 1f; }

        double ta = Math.Clamp(((cap.Ax - p0x) * vx + (cap.Ay - p0y) * vy) / len2, 0.0, 1.0);
        double da = cap.DistanceSquared(p0x + ta * vx, p0y + ta * vy);
        if (da < bestD) { bestD = da; bestT = (float)ta; }

        double tb = Math.Clamp(((cap.BxF - p0x) * vx + (cap.ByF - p0y) * vy) / len2, 0.0, 1.0);
        double db = cap.DistanceSquared(p0x + tb * vx, p0y + tb * vy);
        if (db < bestD) bestT = (float)tb;

        return bestT;
    }

    private static InkPoint Lerp(in InkPoint a, in InkPoint b, float t)
    {
        float twist;
        if (a.Twist < 0f || b.Twist < 0f) twist = t < 0.5f ? a.Twist : b.Twist;
        else
        {
            float d = ((b.Twist - a.Twist) % 360f + 540f) % 360f - 180f;
            twist = (a.Twist + d * t + 360f) % 360f;
        }
        return new(
            a.X + (b.X - a.X) * t,
            a.Y + (b.Y - a.Y) * t,
            a.Pressure + (b.Pressure - a.Pressure) * t,
            a.TiltX + (b.TiltX - a.TiltX) * t,
            a.TiltY + (b.TiltY - a.TiltY) * t,
            twist,
            a.TimeMs + (int)((b.TimeMs - a.TimeMs) * t));
    }

    /// <summary>Squared distance between segments p1→p2 and q1→q2.</summary>
    public static float SegmentSegmentDistanceSquared(float p1x, float p1y, float p2x, float p2y, float q1x, float q1y, float q2x, float q2y)
    {
        if (SegmentsIntersect(p1x, p1y, p2x, p2y, q1x, q1y, q2x, q2y)) return 0f;
        float d = Stroke.SegmentDistanceSquared(p1x, p1y, q1x, q1y, q2x, q2y);
        d = MathF.Min(d, Stroke.SegmentDistanceSquared(p2x, p2y, q1x, q1y, q2x, q2y));
        d = MathF.Min(d, Stroke.SegmentDistanceSquared(q1x, q1y, p1x, p1y, p2x, p2y));
        d = MathF.Min(d, Stroke.SegmentDistanceSquared(q2x, q2y, p1x, p1y, p2x, p2y));
        return d;
    }

    private static bool SegmentsIntersect(float ax, float ay, float bx, float by, float cx, float cy, float dx, float dy)
    {
        float d1 = Orient(cx, cy, dx, dy, ax, ay);
        float d2 = Orient(cx, cy, dx, dy, bx, by);
        float d3 = Orient(ax, ay, bx, by, cx, cy);
        float d4 = Orient(ax, ay, bx, by, dx, dy);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static float Orient(float ax, float ay, float bx, float by, float cx, float cy) =>
        (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
}
