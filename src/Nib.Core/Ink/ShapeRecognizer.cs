using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

public enum ShapeKind : byte { None = 0, Line, Ellipse, Circle, Triangle, Rectangle, Square, Polygon }

/// <summary>A recognized shape: its corner points (or ellipse outline samples) and whether it is closed.</summary>
public readonly record struct ShapeResult(ShapeKind Kind, Vector2[] Vertices, bool Closed)
{
    public static readonly ShapeResult None = new(ShapeKind.None, Array.Empty<Vector2>(), false);
    public bool IsShape => Kind != ShapeKind.None;
}

/// <summary>
/// Turns a hand-drawn stroke into a clean shape ("hold at the end to snap"): straight line (with 0/45/90 degree
/// angle snapping), circle, ellipse, triangle, rectangle or square. Pure geometry in page units, no UI.
/// A stroke that does not clearly match any shape is left alone (result <see cref="ShapeKind.None"/>).
/// </summary>
public static class ShapeRecognizer
{
    /// <summary>Marks smaller than this (page units) are dots or ticks, not shapes.</summary>
    public const float MinSize = 14f;
    /// <summary>Lines and rectangles within this many degrees of horizontal, vertical (or 45) snap exactly.</summary>
    public const float AngleSnapDegrees = 8f;
    /// <summary>
    /// Loops at least this round (minor/major axis ratio, see <see cref="Roundness"/>) become circles. Hand-drawn circles
    /// typically come out 0.80-0.95 round; ellipses drawn on purpose are 0.75 or flatter.
    /// </summary>
    public const float CircleRoundness = 0.82f;
    private const float Deg2Rad = MathF.PI / 180f;

    [ThreadStatic] private static List<Vector2>? t_dedupe;
    [ThreadStatic] private static List<Vector2>? t_ring;
    [ThreadStatic] private static bool[]? t_keep;

    public static ShapeResult Recognize(ReadOnlySpan<InkPoint> points, bool snapAngles = true)
    {
        var p = Dedupe(points);
        if (p.Count < 4) return ShapeResult.None;

        float length = PathLength(p);
        Bounds(p, out var min, out var max);
        var size = max - min;
        if (size.Length() < MinSize) return ShapeResult.None;

        float chord = Vector2.Distance(p[0], p[^1]);
        if (chord > 0.2f * length) return RecognizeOpen(p, length, chord, snapAngles);
        return RecognizeClosed(p, length, size, snapAngles);
    }

    // ---- open strokes: lines -------------------------------------------------------------------

    private static ShapeResult RecognizeOpen(List<Vector2> p, float length, float chord, bool snapAngles)
    {
        if (chord < 0.8f * length) return ShapeResult.None;
        float dev = MaxDeviationFromChord(p);
        if (dev > 0.09f * chord) return ShapeResult.None;
        var end = SnapEndpoint(p[0], p[^1], snapAngles);
        return new ShapeResult(ShapeKind.Line, new[] { p[0], end }, false);
    }

    /// <summary>Snaps the direction from <paramref name="a"/> to <paramref name="b"/> to the nearest multiple of 45 degrees when close.</summary>
    public static Vector2 SnapEndpoint(Vector2 a, Vector2 b, bool enabled)
    {
        if (!enabled || !float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y)) return b;
        double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) return b;
        double angle = Math.Atan2(dy, dx) / Deg2Rad;
        double snapped = Math.Round(angle / 45.0) * 45.0;
        if (Math.Abs(angle - snapped) > AngleSnapDegrees) return b;
        double r = snapped * Deg2Rad;
        // Exact zeros for horizontal and vertical (no float noise leaving a 1e-6 slope).
        double cos = Math.Abs(Math.Cos(r)) < 1e-6 ? 0.0 : Math.Cos(r);
        double sin = Math.Abs(Math.Sin(r)) < 1e-6 ? 0.0 : Math.Sin(r);
        return new Vector2((float)(a.X + cos * len), (float)(a.Y + sin * len));
    }

    // ---- closed strokes: ellipse, triangle, rectangle ------------------------------------------

    private static ShapeResult RecognizeClosed(List<Vector2> p, float length, Vector2 size, bool snapAngles)
    {
        // A line drawn out and back is not a loop.
        if (MathF.Min(size.X, size.Y) < 0.1f * MathF.Max(size.X, size.Y) && MathF.Min(size.X, size.Y) < 18f) return ShapeResult.None;

        var ring = SimplifyRing(p, length);
        float errPoly = ring.Count is 3 or 4 ? MeanDistanceToPolygon(p, ring) / length : float.MaxValue;

        bool haveEllipse = FitEllipse(p, out var center, out float a, out float b, out float theta);
        float errEllipse = haveEllipse ? MeanDistanceToEllipse(p, center, a, b, theta) / length : float.MaxValue;

        if (ring.Count is 3 or 4 && errPoly < 0.022f && errPoly <= errEllipse * 1.1f)
            return ring.Count == 3 ? new ShapeResult(ShapeKind.Triangle, ring.ToArray(), true) : MakeQuad(ring, snapAngles);

        if (haveEllipse && errEllipse < 0.03f) return MakeEllipse(center, a, b, theta, snapAngles, Roundness(p, center) >= CircleRoundness);
        return ShapeResult.None;
    }

    private static ShapeResult MakeQuad(List<Vector2> q, bool snapAngles)
    {
        // Right angles on all four corners: a rectangle (axis-aligned when close to it).
        for (int i = 0; i < 4; i++)
        {
            float angle = AngleAt(q[(i + 3) % 4], q[i], q[(i + 1) % 4]);
            if (MathF.Abs(angle - 90f) > 22f) return new ShapeResult(ShapeKind.Polygon, q.ToArray(), true);
        }
        // Mean edge direction folded to a quarter turn (circular mean of 4*angle).
        float sx = 0, sy = 0;
        for (int i = 0; i < 4; i++)
        {
            var e = q[(i + 1) % 4] - q[i];
            float t = MathF.Atan2(e.Y, e.X) * 4f;
            (float st, float ct) = MathF.SinCos(t);
            sx += ct; sy += st;
        }
        float theta = MathF.Atan2(sy, sx) / 4f;
        if (snapAngles && MathF.Abs(theta / Deg2Rad) <= AngleSnapDegrees) theta = 0f;

        (float sin, float cos) = MathF.SinCos(theta);
        float uMin = float.MaxValue, uMax = float.MinValue, vMin = float.MaxValue, vMax = float.MinValue;
        foreach (var v in q)
        {
            float u = v.X * cos + v.Y * sin, w = -v.X * sin + v.Y * cos;
            uMin = MathF.Min(uMin, u); uMax = MathF.Max(uMax, u); vMin = MathF.Min(vMin, w); vMax = MathF.Max(vMax, w);
        }
        float width = uMax - uMin, height = vMax - vMin;
        bool square = MathF.Abs(width - height) <= 0.1f * MathF.Max(width, height);
        if (square)
        {
            float s = (width + height) * 0.5f, cu = (uMin + uMax) * 0.5f, cv = (vMin + vMax) * 0.5f;
            uMin = cu - s / 2; uMax = cu + s / 2; vMin = cv - s / 2; vMax = cv + s / 2;
        }
        Vector2 At(float u, float w) => new(u * cos - w * sin, u * sin + w * cos);
        var corners = new[] { At(uMin, vMin), At(uMax, vMin), At(uMax, vMax), At(uMin, vMax) };
        return new ShapeResult(square ? ShapeKind.Square : ShapeKind.Rectangle, corners, true);
    }

    private static ShapeResult MakeEllipse(Vector2 center, float a, float b, float theta, bool snapAngles, bool circle)
    {
        if (circle) { a = b = (a + b) * 0.5f; theta = 0f; }
        else if (snapAngles)
        {
            // Principal axis close to horizontal or vertical: make it exact.
            float deg = theta / Deg2Rad;
            if (MathF.Abs(deg) <= AngleSnapDegrees) theta = 0f;
            else if (MathF.Abs(MathF.Abs(deg) - 90f) <= AngleSnapDegrees) { (a, b) = (b, a); theta = 0f; }
        }
        int n = Math.Clamp((int)(MathF.Tau * MathF.Max(a, b) / 3f), 48, 240);
        var pts = new Vector2[n + 1];
        (float sin, float cos) = MathF.SinCos(theta);
        (float ds, float dc) = MathF.SinCos(MathF.Tau / n);
        float aCos = a * cos, aSin = a * sin, bSin = b * sin, bCos = b * cos;
        float ct = 1f, st = 0f;
        for (int i = 0; i < n; i++)
        {
            pts[i] = new Vector2(center.X + aCos * ct - bSin * st, center.Y + aSin * ct + bCos * st);
            float nextCt = ct * dc - st * ds;
            float nextSt = st * dc + ct * ds;
            ct = nextCt;
            st = nextSt;
        }
        pts[n] = pts[0];
        return new ShapeResult(circle ? ShapeKind.Circle : ShapeKind.Ellipse, pts, true);
    }

    // ---- fitting helpers -----------------------------------------------------------------------

    /// <summary>Principal-axis ellipse: orientation from the point covariance, axes from the extents along it.</summary>
    private static bool FitEllipse(List<Vector2> p, out Vector2 center, out float a, out float b, out float theta)
    {
        var mean = Vector2.Zero;
        foreach (var v in p) mean += v;
        mean /= p.Count;
        float sxx = 0, syy = 0, sxy = 0;
        foreach (var v in p) { var d = v - mean; sxx += d.X * d.X; syy += d.Y * d.Y; sxy += d.X * d.Y; }
        theta = 0.5f * MathF.Atan2(2 * sxy, sxx - syy);
        (float sin, float cos) = MathF.SinCos(theta);
        float uMin = float.MaxValue, uMax = float.MinValue, vMin = float.MaxValue, vMax = float.MinValue;
        foreach (var pt in p)
        {
            float u = (pt.X - mean.X) * cos + (pt.Y - mean.Y) * sin;
            float w = -(pt.X - mean.X) * sin + (pt.Y - mean.Y) * cos;
            uMin = MathF.Min(uMin, u); uMax = MathF.Max(uMax, u); vMin = MathF.Min(vMin, w); vMax = MathF.Max(vMax, w);
        }
        a = (uMax - uMin) * 0.5f; b = (vMax - vMin) * 0.5f;
        float cu = (uMin + uMax) * 0.5f, cv = (vMin + vMax) * 0.5f;
        center = new Vector2(mean.X + cu * cos - cv * sin, mean.Y + cu * sin + cv * cos);
        return a > 4f && b > 4f && MathF.Min(a, b) >= 0.08f * MathF.Max(a, b);
    }

    /// <summary>
    /// How round a loop is: minor/major axis ratio (0..1) from the length-weighted second moments of one revolution, closed
    /// across any gap. The extents used for the ellipse's size judged this badly: one bulge, the landing hook or the part
    /// that overlaps the start stretched an axis, so most hand-drawn circles came out as ellipses. Here each piece counts
    /// by its length, the overlap is cut off and the wobble of the hand mostly averages out.
    /// </summary>
    private static float Roundness(List<Vector2> p, Vector2 center)
    {
        // One revolution around the centre: what follows overlaps the start and would count twice.
        int end = p.Count - 1;
        float turned = 0;
        for (int i = 1; i < p.Count; i++)
        {
            Vector2 u = p[i - 1] - center, v = p[i] - center;
            turned += MathF.Atan2(u.X * v.Y - u.Y * v.X, Vector2.Dot(u, v));
            if (MathF.Abs(turned) >= MathF.Tau) { end = i; break; }
        }

        // Length-weighted mean and covariance of the segment midpoints of the closed loop p[0..end].
        int segments = end + 1; // the last segment closes the loop back to p[0]
        Span<float> midX = segments <= 256 ? stackalloc float[segments] : new float[segments];
        Span<float> midY = segments <= 256 ? stackalloc float[segments] : new float[segments];
        Span<float> segLen = segments <= 256 ? stackalloc float[segments] : new float[segments];
        double w = 0, mx = 0, my = 0;
        for (int i = 0; i < segments; i++)
        {
            Vector2 s = p[i], e = i < end ? p[i + 1] : p[0];
            float mx0 = (s.X + e.X) * 0.5f, my0 = (s.Y + e.Y) * 0.5f;
            float dx0 = e.X - s.X, dy0 = e.Y - s.Y;
            float len = MathF.Sqrt(dx0 * dx0 + dy0 * dy0);
            midX[i] = mx0; midY[i] = my0; segLen[i] = len;
            w += len; mx += mx0 * len; my += my0 * len;
        }
        if (w <= 0) return 0;
        mx /= w; my /= w;
        double sxx = 0, syy = 0, sxy = 0;
        for (int i = 0; i < segments; i++)
        {
            float len = segLen[i];
            double dx = midX[i] - mx, dy = midY[i] - my;
            sxx += dx * dx * len; syy += dy * dy * len; sxy += dx * dy * len;
        }

        // Eigenvalues of the 2x2 covariance; their square-root ratio is the axis ratio.
        double half = (sxx + syy) * 0.5, disc = Math.Sqrt(Math.Max(0, half * half - (sxx * syy - sxy * sxy)));
        double major = half + disc, minor = half - disc;
        return major > 0 ? (float)Math.Sqrt(Math.Max(0, minor) / major) : 0;
    }

    private static float MeanDistanceToEllipse(List<Vector2> p, Vector2 c, float a, float b, float theta)
    {
        (float sin, float cos) = MathF.SinCos(theta);
        float invA2 = 1f / (a * a), invB2 = 1f / (b * b);
        float scale = (a + b) * 0.5f, sum = 0;
        for (int i = 0; i < p.Count; i++)
        {
            var pt = p[i];
            float dx = pt.X - c.X, dy = pt.Y - c.Y;
            float u = dx * cos + dy * sin;
            float w = -dx * sin + dy * cos;
            sum += MathF.Abs(MathF.Sqrt(u * u * invA2 + w * w * invB2) - 1f) * scale;
        }
        return sum / p.Count;
    }

    private static float MeanDistanceToPolygon(List<Vector2> p, List<Vector2> poly)
    {
        float sum = 0;
        int pc = poly.Count;
        Span<float> ex = pc <= 16 ? stackalloc float[pc] : new float[pc];
        Span<float> ey = pc <= 16 ? stackalloc float[pc] : new float[pc];
        Span<float> edx = pc <= 16 ? stackalloc float[pc] : new float[pc];
        Span<float> edy = pc <= 16 ? stackalloc float[pc] : new float[pc];
        Span<float> einv = pc <= 16 ? stackalloc float[pc] : new float[pc];
        for (int i = 0; i < pc; i++)
        {
            var a = poly[i];
            var b = poly[i + 1 < pc ? i + 1 : 0];
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float l2 = dx * dx + dy * dy;
            ex[i] = a.X; ey[i] = a.Y; edx[i] = dx; edy[i] = dy;
            einv[i] = l2 >= 1e-9f ? 1f / l2 : 0f;
        }
        for (int k = 0; k < p.Count; k++)
        {
            var pt = p[k];
            float best = float.MaxValue;
            for (int i = 0; i < pc; i++)
            {
                float px = pt.X - ex[i], py = pt.Y - ey[i];
                float invL2 = einv[i];
                float d2;
                if (invL2 == 0f)
                {
                    d2 = px * px + py * py;
                }
                else
                {
                    float t = Math.Clamp((px * edx[i] + py * edy[i]) * invL2, 0f, 1f);
                    float rx = px - edx[i] * t, ry = py - edy[i] * t;
                    d2 = rx * rx + ry * ry;
                }
                if (d2 < best) best = d2;
            }
            sum += MathF.Sqrt(best);
        }
        return sum / p.Count;
    }

    /// <summary>Corner points of a closed stroke: Ramer-Douglas-Peucker on both halves, then drop near-straight and tiny corners.</summary>
    private static List<Vector2> SimplifyRing(List<Vector2> p, float length)
    {
        int pivot = 0;
        float far = -1;
        for (int i = 1; i < p.Count; i++)
        {
            float d = Vector2.DistanceSquared(p[0], p[i]);
            if (d > far) { far = d; pivot = i; }
        }
        float eps = 0.03f * length;
        float eps2 = eps * eps;
        if (t_keep is null || t_keep.Length < p.Count) t_keep = new bool[Math.Max(p.Count, 256)];
        var keep = t_keep;
        Array.Clear(keep, 0, p.Count);
        keep[0] = keep[pivot] = true;
        Rdp(p, 0, pivot, eps2, keep);
        Rdp(p, pivot, p.Count - 1, eps2, keep);
        var ring = t_ring ??= new List<Vector2>(32);
        ring.Clear();
        for (int i = 0; i < p.Count - 1; i++) if (keep[i]) ring.Add(p[i]); // the last point closes onto the first

        float tinyThresh = 0.07f * length;
        float tinyThresh2 = tinyThresh * tinyThresh;
        bool changed = true;
        while (changed && ring.Count > 3)
        {
            changed = false;
            for (int i = 0; i < ring.Count && ring.Count > 3; i++)
            {
                var prev = ring[(i + ring.Count - 1) % ring.Count];
                var next = ring[(i + 1) % ring.Count];
                bool straight = AngleAt(prev, ring[i], next) > 155f;
                bool tiny = Vector2.DistanceSquared(ring[i], next) < tinyThresh2;
                if (straight || tiny) { ring.RemoveAt(i); changed = true; break; }
            }
        }
        return ring;
    }

    private static void Rdp(List<Vector2> p, int first, int last, float eps2, bool[] keep)
    {
        if (last <= first + 1) return;
        float best = -1; int idx = -1;
        var a = p[first];
        var b = p[last];
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float l2 = dx * dx + dy * dy;
        float invL2 = l2 >= 1e-9f ? 1f / l2 : 0f;
        for (int i = first + 1; i < last; i++)
        {
            var pt = p[i];
            float px = pt.X - a.X, py = pt.Y - a.Y;
            float d;
            if (invL2 == 0f)
            {
                d = px * px + py * py;
            }
            else
            {
                float t = Math.Clamp((px * dx + py * dy) * invL2, 0f, 1f);
                float rx = px - dx * t, ry = py - dy * t;
                d = rx * rx + ry * ry;
            }
            if (d > best) { best = d; idx = i; }
        }
        if (best <= eps2) return;
        keep[idx] = true;
        Rdp(p, first, idx, eps2, keep);
        Rdp(p, idx, last, eps2, keep);
    }

    // ---- geometry ------------------------------------------------------------------------------

    private static List<Vector2> Dedupe(ReadOnlySpan<InkPoint> pts)
    {
        var r = t_dedupe ??= new List<Vector2>(256);
        r.Clear();
        if (r.Capacity < pts.Length) r.Capacity = pts.Length;
        for (int i = 0; i < pts.Length; i++)
        {
            var v = new Vector2(pts[i].X, pts[i].Y);
            if (r.Count == 0 || Vector2.DistanceSquared(r[^1], v) >= 0.25f) r.Add(v);
        }
        return r;
    }

    private static float PathLength(List<Vector2> p)
    {
        float l = 0;
        for (int i = 1; i < p.Count; i++) l += Vector2.Distance(p[i - 1], p[i]);
        return l;
    }

    private static void Bounds(List<Vector2> p, out Vector2 min, out Vector2 max)
    {
        min = new Vector2(float.MaxValue); max = new Vector2(float.MinValue);
        foreach (var v in p) { min = Vector2.Min(min, v); max = Vector2.Max(max, v); }
    }

    private static float MaxDeviationFromChord(List<Vector2> p)
    {
        var a = p[0];
        var b = p[^1];
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6f)
        {
            float bestSq = 0;
            for (int i = 1; i < p.Count - 1; i++)
                bestSq = MathF.Max(bestSq, Vector2.DistanceSquared(p[i], a));
            return MathF.Sqrt(bestSq);
        }
        float invLen = 1f / len;
        float best = 0;
        for (int i = 1; i < p.Count - 1; i++)
        {
            var pt = p[i];
            float d = MathF.Abs(dx * (pt.Y - a.Y) - dy * (pt.X - a.X)) * invLen;
            if (d > best) best = d;
        }
        return best;
    }

    /// <summary>Interior angle at <paramref name="b"/> in degrees (0..180).</summary>
    private static float AngleAt(Vector2 a, Vector2 b, Vector2 c)
    {
        var u = Vector2.Normalize(a - b); var v = Vector2.Normalize(c - b);
        return MathF.Acos(Math.Clamp(Vector2.Dot(u, v), -1f, 1f)) / Deg2Rad;
    }

    // ---- turning a result back into ink --------------------------------------------------------

    /// <summary>
    /// Samples the shape as ink points about <paramref name="spacing"/> apart, with the pressure, tilt and speed of the
    /// original stroke, so it is drawn with the same pen but with an even, clean line.
    /// </summary>
    public static InkPoint[] ToInkPoints(in ShapeResult shape, ReadOnlySpan<InkPoint> original, float spacing = 2.5f)
    {
        var verts = shape.Vertices;
        if (verts is null || verts.Length == 0) return Array.Empty<InkPoint>();
        if (!float.IsFinite(spacing) || spacing < 0.05f) spacing = 2.5f;
        bool closeLoop = shape.Closed && shape.Kind is not (ShapeKind.Ellipse or ShapeKind.Circle);
        int segCount = closeLoop ? verts.Length : verts.Length - 1;

        float pressure = 0.5f, tx = 0, ty = 0, speed = 0.4f; // page units per ms
        if (original.Length > 0)
        {
            float sp = 0, stx = 0, sty = 0, len = 0;
            for (int i = 0; i < original.Length; i++)
            {
                sp += original[i].Pressure; stx += original[i].TiltX; sty += original[i].TiltY;
                if (i > 0)
                {
                    float dx = original[i].X - original[i - 1].X, dy = original[i].Y - original[i - 1].Y;
                    len += MathF.Sqrt(dx * dx + dy * dy);
                }
            }
            float invLen = 1f / original.Length;
            pressure = Math.Clamp(sp * invLen, 0.2f, 1f);
            tx = stx * invLen; ty = sty * invLen;
            int ms = Math.Max(1, original[^1].TimeMs - original[0].TimeMs);
            speed = Math.Clamp(len / ms, 0.05f, 4f);
        }

        float invSpacing = 1f / spacing;
        float invSpeed = 1f / speed;
        Span<float> segLens = segCount <= 256 ? stackalloc float[segCount] : new float[segCount];
        int totalPoints = 1;
        for (int i = 0; i < segCount; i++)
        {
            var a = verts[i];
            var b = i + 1 < verts.Length ? verts[i + 1] : verts[0];
            float segLen = Vector2.Distance(a, b);
            segLens[i] = segLen;
            totalPoints += Math.Clamp((int)MathF.Ceiling(segLen * invSpacing), 1, 100_000);
        }

        var result = new InkPoint[totalPoints];
        int outIdx = 0;
        float t = 0;
        result[outIdx++] = new InkPoint(verts[0].X, verts[0].Y, pressure, tx, ty, -1, 0);
        for (int i = 0; i < segCount; i++)
        {
            var a = verts[i];
            var b = i + 1 < verts.Length ? verts[i + 1] : verts[0];
            float segLen = segLens[i];
            int steps = Math.Clamp((int)MathF.Ceiling(segLen * invSpacing), 1, 100_000);
            float invSteps = 1f / steps;
            float dtPerStep = segLen * invSteps * invSpeed;
            for (int s = 1; s <= steps; s++)
            {
                var v = Vector2.Lerp(a, b, s * invSteps);
                t += dtPerStep;
                result[outIdx++] = new InkPoint(v.X, v.Y, pressure, tx, ty, -1, (int)t);
            }
        }
        return result;
    }
}
