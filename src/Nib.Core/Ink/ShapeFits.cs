using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

/// <summary>The different ways to read a stroke. Each offers clean shapes; the one closest to what was drawn wins.</summary>
public static partial class ShapeRecognizer
{
    /// <summary>Points a stroke is compared with a clean shape at.</summary>
    private const int Samples = 96;
    /// <summary>Further off than this (as a share of the shape's size) nothing is recognized.</summary>
    private const float WorstFit = 0.04f;

    public static string NameOf(ShapeKind kind) => kind switch
    {
        ShapeKind.None => "Shape",
        ShapeKind.RoundedRectangle => "Rounded rectangle",
        ShapeKind.BlockArrow => "Block arrow",
        ShapeKind.HalfCircle => "Half circle",
        ShapeKind.SpeechBubble => "Speech bubble",
        ShapeKind.CurvedArrow => "Curved arrow",
        _ => kind.ToString(),
    };

    /// <summary>Keeps the shape that lies closest to the drawn stroke. A prior is how much closer a less likely shape has to be.</summary>
    private sealed class Best
    {
        private readonly Vector2[] _drawn = new Vector2[Samples], _shape = new Vector2[Samples];
        private readonly float _size;
        private readonly bool _closed;
        public ShapeResult Shape = ShapeResult.None;
        public float Cost = float.MaxValue;

        public Best(ReadOnlySpan<Vector2> drawn, bool closed)
        {
            _closed = closed;
            ShapeCatalog.Resample(drawn, closed, _drawn);
            var (min, max) = Extent(drawn);
            _size = MathF.Max(1, Vector2.Distance(min, max));
        }

        public ReadOnlySpan<Vector2> Drawn => _drawn;
        public float Size => _size;

        public float Offer(ShapeKind kind, Vector2[]? path, float prior, Vector2[]? instead = null)
        {
            if (path is null || path.Length < 2) return float.MaxValue;
            foreach (var v in path) if (!float.IsFinite(v.X) || !float.IsFinite(v.Y)) return float.MaxValue;
            ShapeCatalog.Resample(path, _closed, _shape);
            // Both ways: a part of the shape that was never drawn counts as much as a drawn part the shape lacks.
            float cost = MathF.Max(Apart(_drawn, path, _closed), Apart(_shape, _drawn, _closed)) / _size + prior;
            if (cost < Cost) { Cost = cost; Shape = new ShapeResult(kind, instead ?? path, _closed); }
            return cost;
        }

        /// <summary>Root mean square distance of points to a path.</summary>
        private static float Apart(Vector2[] points, Vector2[] path, bool closed)
        {
            float sum = 0;
            int segments = closed ? path.Length : path.Length - 1;
            foreach (var p in points)
            {
                float best = float.MaxValue;
                for (int i = 0; i < segments; i++) best = MathF.Min(best, ToSegmentSquared(p, path[i], path[i + 1 < path.Length ? i + 1 : 0]));
                sum += best;
            }
            return MathF.Sqrt(sum / points.Length);
        }
    }

    private static float ToSegmentSquared(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 d = b - a, q = p - a;
        float l2 = d.LengthSquared();
        if (l2 > 1e-9f) q -= d * Math.Clamp(Vector2.Dot(q, d) / l2, 0f, 1f);
        return q.LengthSquared();
    }

    private static (Vector2 Min, Vector2 Max) Extent(ReadOnlySpan<Vector2> p)
    {
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var v in p) { min = Vector2.Min(min, v); max = Vector2.Max(max, v); }
        return (min, max);
    }

    private static float LengthOf(ReadOnlySpan<Vector2> p)
    {
        float l = 0;
        for (int i = 1; i < p.Length; i++) l += Vector2.Distance(p[i - 1], p[i]);
        return l;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    // ---------------------------------------------------------------- closed

    private static ShapeResult RecognizeClosed(List<Vector2> p, Vector2 size, bool snapAngles)
    {
        // A line drawn out and back is not a loop.
        if (MathF.Min(size.X, size.Y) < 0.1f * MathF.Max(size.X, size.Y) && MathF.Min(size.X, size.Y) < 18f) return ShapeResult.None;

        var all = p.ToArray();
        if (Spiral(all) is { } spiral && spiral.Cost < WorstFit) return spiral.Shape;

        var ring = TrimLoop(all);
        var best = new Best(ring, true);
        if (FitEllipse(p, out var center, out float a, out float b, out float theta))
        {
            var round = MakeEllipse(center, a, b, theta, snapAngles, Roundness(p, center) >= CircleRoundness);
            best.Offer(round.Kind, round.Vertices, 0);
            if (round.Kind == ShapeKind.Circle)
            {
                // A hand's circle is often a little oval: what counts is how round it was drawn.
                best.Offer(ShapeKind.Circle, MakeEllipse(center, a, b, theta, false, false).Vertices, 0.002f, round.Vertices);
                // Around the middle of the whole way: one end that misses hardly moves it.
                var middle = MeanOf(best.Drawn);
                float r = 0;
                foreach (var v in best.Drawn) r += Vector2.Distance(v, middle) / Samples;
                best.Offer(ShapeKind.Circle, MakeEllipse(middle, r, r, 0, snapAngles, true).Vertices, 0);
            }
        }
        OfferRoundedRectangle(best, snapAngles);
        var matches = OfferCatalog(best, ShapeCatalog.Closed, true, snapAngles);
        OfferPolygons(best, ring, matches, snapAngles);
        OfferCloud(best);
        return best.Cost < WorstFit ? best.Shape : ShapeResult.None;
    }

    /// <summary>Cuts off what was drawn past the start (or before the end), so the loop closes cleanly.</summary>
    private static Vector2[] TrimLoop(Vector2[] p)
    {
        float length = LengthOf(p), reach = 0.14f * length;
        int first = 0, last = p.Length - 1;
        float best = Vector2.Distance(p[0], p[^1]), from = 0;
        for (int i = 0; i < p.Length / 2 && from <= reach; i++)
        {
            float back = 0;
            for (int j = p.Length - 1; j > p.Length / 2 && from + back <= reach; j--)
            {
                // Every cut has to bring the ends clearly closer together.
                float d = Vector2.Distance(p[i], p[j]) + 0.25f * (from + back);
                if (d < best) { best = d; first = i; last = j; }
                back += Vector2.Distance(p[j], p[j - 1]);
            }
            from += Vector2.Distance(p[i], p[i + 1]);
        }
        if (Vector2.Distance(p[first], p[last]) < 0.5f && last - first > 4) last--;
        return p[first..(last + 1)];
    }

    private static ShapeMatch.Result[] OfferCatalog(Best best, ShapeCatalog.Set set, bool closed, bool snapAngles)
    {
        var drawn = new double[2 * ShapeMatch.N];
        var center = ShapeCatalog.Centered(best.Drawn, closed, drawn);
        var results = new ShapeMatch.Result[set.Outlines.Length];
        ShapeMatch.Find(drawn, set.Samples, set.MinCos, closed, results);
        var order = new int[results.Length];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (x, y) => results[x].Err != results[y].Err ? results[x].Err.CompareTo(results[y].Err) : x.CompareTo(y));
        for (int n = 0; n < Math.Min(6, order.Length); n++)
        {
            var r = results[order[n]];
            if (r.Err > 0.06) break;
            var o = set.Outlines[order[n]];
            float sx = (float)r.Sx, sy = (float)r.Sy, even = MathF.Sqrt(sx * sy);
            Vector2 turn = new((float)r.Ux, (float)r.Uy), straight = snapAngles ? SnapDirection(turn, 90) : turn;
            // Evenly stretched and upright when that is nearly what was drawn.
            if (MathF.Abs(sx - sy) < 0.2f * even) best.Offer(o.Kind, Place(o, straight, even, even, center), o.Prior - 0.003f);
            best.Offer(o.Kind, Place(o, straight, sx, sy, center), o.Prior);
        }
        return results;
    }

    private static Vector2[] Place(ShapeCatalog.Outline o, Vector2 turn, float sx, float sy, Vector2 center)
    {
        var p = new Vector2[o.Path.Length];
        for (int i = 0; i < p.Length; i++)
        {
            var v = (o.Path[i] - o.Center) * new Vector2(sx, sy);
            p[i] = center + new Vector2(v.X * turn.X - v.Y * turn.Y, v.X * turn.Y + v.Y * turn.X);
        }
        return p;
    }

    /// <summary>The direction, or the nearest multiple of <paramref name="step"/> degrees when it is close to it.</summary>
    private static Vector2 SnapDirection(Vector2 d, float step)
    {
        double angle = Math.Atan2(d.Y, d.X) * 180 / Math.PI, snapped = Math.Round(angle / step) * step;
        if (Math.Abs(angle - snapped) > AngleSnapDegrees) return d;
        double r = snapped * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return new Vector2(Math.Abs(c) < 1e-6 ? 0 : (float)c, Math.Abs(s) < 1e-6 ? 0 : (float)s) * d.Length();
    }

    // ---- rounded rectangles ----

    private static void OfferRoundedRectangle(Best best, bool snapAngles)
    {
        var p = best.Drawn;
        // The turn whose box is smallest.
        float theta = 0, area = float.MaxValue;
        for (float deg = -45; deg < 45; deg += 3)
        {
            (float s, float c) = MathF.SinCos(deg * Deg2Rad);
            var (lo, hi) = Box(p, c, s);
            float a = (hi.X - lo.X) * (hi.Y - lo.Y) * (deg == 0 ? 0.97f : 1); // upright when it makes no difference
            if (a < area) { area = a; theta = deg; }
        }
        if (snapAngles && MathF.Abs(theta) <= AngleSnapDegrees) theta = 0;
        (float sin, float cos) = MathF.SinCos(theta * Deg2Rad);
        var (min, max) = Box(p, cos, sin);
        Span<float> v = stackalloc float[] { min.X, min.Y, max.X, max.Y, 0.3f * MathF.Min(max.X - min.X, max.Y - min.Y) };
        float step = 0.04f * best.Size, off = Off(p, v, cos, sin);
        while (step > 0.003f * best.Size)
        {
            bool better = false;
            for (int i = 0; i < 10; i++)
            {
                float was = v[i / 2];
                v[i / 2] += i % 2 == 0 ? step : -step;
                float o = Off(p, v, cos, sin);
                if (o < off) { off = o; better = true; }
                else v[i / 2] = was;
            }
            if (!better) step /= 2;
        }
        float w = v[2] - v[0], h = v[3] - v[1], half = MathF.Min(w, h) / 2, r = v[4];
        if (!(half > 2) || r < 0.28f * half) return;
        if (r > 0.85f * half) r = half; // a pill
        if (r > 0.7f * half && MathF.Max(w, h) < 2.6f * half) return; // a circle or an ellipse
        if (MathF.Abs(w - h) < 0.08f * MathF.Max(w, h))
        {
            float s = (w + h) / 2, cx = (v[0] + v[2]) / 2, cy = (v[1] + v[3]) / 2;
            v[0] = cx - s / 2; v[2] = cx + s / 2; v[1] = cy - s / 2; v[3] = cy + s / 2;
        }
        var path = ShapeCatalog.Join(ShapeCatalog.Arc(new(v[0] + r, v[1] + r), r, 180, 270), ShapeCatalog.Arc(new(v[2] - r, v[1] + r), r, 270, 360),
            ShapeCatalog.Arc(new(v[2] - r, v[3] - r), r, 0, 90), ShapeCatalog.Arc(new(v[0] + r, v[3] - r), r, 90, 180));
        for (int i = 0; i < path.Length; i++) path[i] = new Vector2(path[i].X * cos - path[i].Y * sin, path[i].X * sin + path[i].Y * cos);
        best.Offer(ShapeKind.RoundedRectangle, path, 0.006f);

        static (Vector2, Vector2) Box(ReadOnlySpan<Vector2> p, float c, float s)
        {
            Vector2 lo = new(float.MaxValue), hi = new(float.MinValue);
            foreach (var q in p)
            {
                var t = new Vector2(q.X * c + q.Y * s, -q.X * s + q.Y * c);
                lo = Vector2.Min(lo, t);
                hi = Vector2.Max(hi, t);
            }
            return (lo, hi);
        }

        static float Off(ReadOnlySpan<Vector2> p, ReadOnlySpan<float> v, float c, float s)
        {
            float hw = (v[2] - v[0]) / 2, hh = (v[3] - v[1]) / 2, r = v[4], sum = 0;
            if (r < 0 || hw < 1 || hh < 1 || r > MathF.Min(hw, hh)) return float.MaxValue;
            float cx = (v[0] + v[2]) / 2, cy = (v[1] + v[3]) / 2;
            foreach (var q in p)
            {
                float x = MathF.Abs(q.X * c + q.Y * s - cx) - hw + r, y = MathF.Abs(-q.X * s + q.Y * c - cy) - hh + r;
                float ox = MathF.Max(x, 0), oy = MathF.Max(y, 0);
                float d = MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(x, y), 0) - r;
                sum += d * d;
            }
            return sum;
        }
    }

    // ---- polygons ----

    private static void OfferPolygons(Best best, Vector2[] ring, ShapeMatch.Result[] matches, bool snapAngles)
    {
        // Start far out: that is a corner, or close to one.
        var mean = MeanOf(best.Drawn);
        int start = 0;
        for (int i = 1; i < ring.Length; i++)
            if (Vector2.DistanceSquared(ring[i], mean) > Vector2.DistanceSquared(ring[start], mean)) start = i;
        var p = new Vector2[ring.Length + 1];
        for (int i = 0; i < p.Length; i++) p[i] = ring[(start + i) % ring.Length];

        var seen = new List<int>();
        foreach (float eps in new[] { 0.085f, 0.06f, 0.042f, 0.03f })
        {
            var at = Corners(p, eps * best.Size, best.Size);
            if (at.Count is < 3 or > 16 || seen.Contains(at.Count)) continue;
            seen.Add(at.Count);
            // With as many corners as a known outline, and much like it, it is one of those with proportions of its own.
            var known = ShapeKind.None;
            double near = at.Count < 8 ? 0.011 : 0.025;
            for (int i = 0; i < matches.Length; i++)
                if (matches[i].Err < near && ShapeCatalog.Closed.Outlines[i].Path.Length == at.Count) { near = matches[i].Err; known = ShapeCatalog.Closed.Outlines[i].Kind; }
            OfferPolygon(best, Sharpen(p, at, best.Size), known, snapAngles);
        }
    }

    /// <summary>Indices of the corners of a loop whose last point is its first.</summary>
    private static List<int> Corners(Vector2[] p, float eps, float size)
    {
        int far = 0;
        for (int i = 1; i < p.Length; i++)
            if (Vector2.DistanceSquared(p[0], p[i]) > Vector2.DistanceSquared(p[0], p[far])) far = i;
        var keep = new bool[p.Length];
        keep[0] = keep[far] = true;
        Rdp(p, 0, far, eps * eps, keep);
        Rdp(p, far, p.Length - 1, eps * eps, keep);
        var at = new List<int>();
        for (int i = 0; i < p.Length - 1; i++) if (keep[i]) at.Add(i);
        // Corners that hardly turn, and two where one was meant.
        while (at.Count > 3)
        {
            int worst = -1;
            float least = float.MaxValue;
            for (int i = 0; i < at.Count; i++)
            {
                Vector2 a = p[at[(i + at.Count - 1) % at.Count]], b = p[at[i]], c = p[at[(i + 1) % at.Count]];
                float off = ToSegmentSquared(b, a, c);
                float edge = MathF.Min(Vector2.Distance(a, b), Vector2.Distance(b, c));
                if ((AngleAt(a, b, c) > 158f || edge < 0.05f * size) && off < least) { least = off; worst = i; }
            }
            if (worst < 0) break;
            at.RemoveAt(worst);
        }
        return at;
    }

    /// <summary>The corners where the lines through the sides meet, instead of where the pen happened to turn.</summary>
    private static Vector2[] Sharpen(Vector2[] p, List<int> at, float size)
    {
        int n = at.Count, m = p.Length - 1;
        var mid = new Vector2[n];
        var dir = new Vector2[n];
        for (int e = 0; e < n; e++)
        {
            int from = at[e], to = at[(e + 1) % n];
            if (to <= from) to += m;
            int skip = (to - from) / 6;
            FitLine(p, from + skip, to - skip, m, out mid[e], out dir[e]);
        }
        var corners = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            var drawn = p[at[i]];
            int j = (i + n - 1) % n;
            corners[i] = Meet(mid[j], dir[j], mid[i], dir[i]) is { } v && Vector2.Distance(v, drawn) < 0.09f * size ? v : drawn;
        }
        return corners;
    }

    private static void FitLine(ReadOnlySpan<Vector2> p, int from, int to, int wrap, out Vector2 mid, out Vector2 dir)
    {
        // Weighted by length, because a slow pen leaves more points.
        double w = 0, mx = 0, my = 0, xx = 0, yy = 0, xy = 0;
        for (int i = from; i < to; i++)
        {
            Vector2 a = p[i % wrap], b = p[(i + 1) % wrap], c = (a + b) / 2;
            double l = Vector2.Distance(a, b);
            w += l; mx += c.X * l; my += c.Y * l;
        }
        if (w <= 0) { mid = p[from % wrap]; dir = Vector2.UnitX; return; }
        mx /= w; my /= w;
        for (int i = from; i < to; i++)
        {
            Vector2 a = p[i % wrap], b = p[(i + 1) % wrap], c = (a + b) / 2;
            double l = Vector2.Distance(a, b), x = c.X - mx, y = c.Y - my;
            xx += x * x * l; yy += y * y * l; xy += x * y * l;
        }
        mid = new Vector2((float)mx, (float)my);
        double t = 0.5 * Math.Atan2(2 * xy, xx - yy);
        dir = new Vector2((float)Math.Cos(t), (float)Math.Sin(t));
        if (Vector2.Dot(dir, p[to % wrap] - p[from % wrap]) < 0) dir = -dir;
    }

    /// <summary>Where two lines meet, or null when they are nearly parallel.</summary>
    private static Vector2? Meet(Vector2 a, Vector2 da, Vector2 b, Vector2 db)
    {
        float d = Cross(da, db);
        return MathF.Abs(d) < 0.2f ? null : a + da * (Cross(b - a, db) / d);
    }

    private static void OfferPolygon(Best best, Vector2[] v, ShapeKind known, bool snapAngles)
    {
        int n = v.Length;
        var regular = n switch { 3 => ShapeKind.Triangle, 5 => ShapeKind.Pentagon, 6 => ShapeKind.Hexagon, 7 => ShapeKind.Heptagon, 8 => ShapeKind.Octagon, _ => ShapeKind.Polygon };
        ShapeKind Kind(Vector2[] q) => n switch { 3 => ShapeKind.Triangle, 4 => QuadKind(q), _ => known == ShapeKind.None ? ShapeKind.Polygon : known }; // only regular ones are named after their corners
        // More corners can follow any wobble.
        float each = n == 4 ? 0 : known == ShapeKind.House ? 0 : known != ShapeKind.None ? -0.004f : 0.0012f * n;
        if (n == 4)
        {
            var quad = MakeQuad(v, snapAngles);
            if (quad.IsShape) best.Offer(quad.Kind, quad.Vertices, 0);
        }
        // Every side and angle the same; with every second corner further in, a star.
        if (n != 4) best.Offer(regular, Regular(v, 1, 1, snapAngles), n switch { 3 => 0.001f, 5 => -0.006f, 6 => -0.004f, 8 => -0.003f, _ => 0.002f });
        if (n is 5 or 7) for (int turns = 2; turns <= n / 2; turns++) best.Offer(ShapeKind.Star, Regular(v, 1, turns, snapAngles), 0.002f);
        if (n >= 8 && n % 2 == 0) best.Offer(ShapeKind.Star, Regular(v, 2, 1, snapAngles), 0.003f);

        if (Mirrored(v, snapAngles) is { } even) best.Offer(Kind(even), even, (n == 4 ? 0.004f : 0.008f) + each);
        if (n % 2 == 0 && HalfTurned(v) is { } turned)
        {
            if (snapAngles && SnapSides(turned) is { } level) turned = level;
            best.Offer(Kind(turned), turned, 0.0085f + each);
        }
        if (snapAngles && SnapSides(v) is { } snapped) best.Offer(Kind(snapped), snapped, 0.01f + each);
        best.Offer(Kind(v), v, 0.012f + each);
    }

    private static ShapeKind QuadKind(Vector2[] q)
    {
        Vector2 a = q[1] - q[0], b = q[2] - q[1], c = q[3] - q[2], d = q[0] - q[3];
        static bool Parallel(Vector2 a, Vector2 b) => MathF.Abs(Cross(a, b)) < 0.1f * a.Length() * b.Length();
        static bool Same(Vector2 a, Vector2 b, float by = 0.12f) => MathF.Abs(a.Length() - b.Length()) < by * MathF.Max(a.Length(), b.Length());
        bool one = Parallel(a, c), two = Parallel(b, d);
        if (one && two && MathF.Abs(Vector2.Dot(a, b)) < 0.14f * a.Length() * b.Length()) return Same(a, b) ? ShapeKind.Square : ShapeKind.Rectangle;
        if (one && two) return Same(a, b) ? ShapeKind.Diamond : ShapeKind.Parallelogram;
        if (one || two) return ShapeKind.Trapezoid;
        return Same(a, b, 0.2f) && Same(c, d, 0.2f) || Same(b, c, 0.2f) && Same(d, a, 0.2f) ? ShapeKind.Kite : ShapeKind.Polygon;
    }

    private static Vector2 MeanOf(ReadOnlySpan<Vector2> v)
    {
        var m = Vector2.Zero;
        foreach (var q in v) m += q;
        return m / v.Length;
    }

    private static Vector2 Times(Vector2 a, Vector2 b) => new(a.X * b.X - a.Y * b.Y, a.X * b.Y + a.Y * b.X);

    private static Vector2 Direction(float angle) { (float s, float c) = MathF.SinCos(angle); return new Vector2(c, s); }

    /// <summary>
    /// The corners as they would be with the same step from every <paramref name="group"/>-th to the next: a regular polygon (1),
    /// or a star whose inner corners lie halfway (2). Two <paramref name="turns"/> make the star drawn in one go across itself.
    /// </summary>
    private static Vector2[]? Regular(Vector2[] v, int group, int turns, bool snapAngles)
    {
        int n = v.Length, m = n / group;
        var c = MeanOf(v);
        float area = 0;
        for (int i = 0; i < n; i++) area += Cross(v[i] - c, v[(i + 1) % n] - c);
        float way = MathF.Tau * turns / m * MathF.Sign(area);
        Vector2 outer = Average(0), inner = group == 2 ? Average(1) : default;
        if (outer.Length() < 1) return null;
        int first = 0;
        if (group == 2)
        {
            if (inner.Length() > outer.Length()) { (outer, inner) = (inner, outer); first = 1; }
            if (inner.Length() > 0.85f * outer.Length()) return null;
            // The inner corners exactly between their neighbors.
            inner = Times(outer, Direction(way / 2)) * (inner.Length() / outer.Length());
        }
        if (snapAngles)
        {
            // Upright: a corner or the middle of a side exactly on top.
            float angle = MathF.Atan2(outer.Y, outer.X), step = MathF.PI / m;
            float from = MathF.Round((angle + MathF.PI / 2) / step) * step - MathF.PI / 2;
            if (MathF.Abs(angle - from) <= MathF.Min(AngleSnapDegrees, 70f / m) * Deg2Rad)
            {
                outer = Times(outer, Direction(from - angle));
                inner = Times(inner, Direction(from - angle));
            }
        }
        var r = new Vector2[n];
        for (int i = 0; i < n; i++) r[(i + first) % n] = c + Times(i % group == 0 ? outer : inner, Direction(way * (i / group)));
        return r;

        Vector2 Average(int first)
        {
            var sum = Vector2.Zero;
            for (int i = 0; i < m; i++) sum += Times(v[i * group + first] - c, Direction(-way * i));
            return sum / m;
        }
    }

    /// <summary>The polygon with two halves that mirror each other, or null when no axis comes close.</summary>
    private static Vector2[]? Mirrored(Vector2[] v, bool snapAngles)
    {
        int n = v.Length, pairing = -1;
        var c = MeanOf(v);
        float size = 0, most = 0;
        foreach (var q in v) size += (q - c).LengthSquared();
        Vector2 turn = default;
        for (int k = 0; k < n; k++)
        {
            var sum = Vector2.Zero;
            for (int i = 0; i < n; i++) sum += Times(v[i] - c, v[(k - i + n) % n] - c);
            if (sum.Length() > most) { most = sum.Length(); pairing = k; turn = sum; }
        }
        if (pairing < 0 || most < 0.965f * size) return null;
        // That sum points at twice the angle of the axis.
        float axis = MathF.Atan2(turn.Y, turn.X) / 2, by = 0;
        if (snapAngles)
        {
            float near = MathF.Round(axis / (MathF.PI / 4)) * (MathF.PI / 4);
            if (MathF.Abs(axis - near) <= AngleSnapDegrees * Deg2Rad) by = near - axis;
        }
        var r = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            Vector2 a = v[i] - c, b = v[(pairing - i + n) % n] - c;
            r[i] = c + Times((a + Times(Direction(2 * axis), new(b.X, -b.Y))) / 2, Direction(by));
        }
        return r;
    }

    /// <summary>The polygon that looks the same upside down, or null when that is not close.</summary>
    private static Vector2[]? HalfTurned(Vector2[] v)
    {
        int n = v.Length;
        var c = MeanOf(v);
        float size = 0, off = 0;
        for (int i = 0; i < n; i++)
        {
            size += (v[i] - c).LengthSquared();
            off += (v[i] + v[(i + n / 2) % n] - 2 * c).LengthSquared();
        }
        if (off > 0.05f * size) return null;
        var r = new Vector2[n];
        for (int i = 0; i < n; i++) r[i] = c + (v[i] - v[(i + n / 2) % n]) / 2;
        return r;
    }

    /// <summary>Sides close to level, upright or 45 degrees made exactly so; null when there are none or neighbors would be parallel.</summary>
    private static Vector2[]? SnapSides(Vector2[] v)
    {
        int n = v.Length;
        var dir = new Vector2[n];
        bool any = false;
        for (int i = 0; i < n; i++)
        {
            var e = v[(i + 1) % n] - v[i];
            dir[i] = SnapSide(e);
            any |= dir[i] != e;
            dir[i] /= MathF.Max(1e-3f, e.Length());
        }
        if (!any) return null;
        var r = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            int j = (i + n - 1) % n;
            if (Meet((v[j] + v[i]) / 2, dir[j], (v[i] + v[(i + 1) % n]) / 2, dir[i]) is not { } at) return null;
            r[i] = at;
        }
        return r;
    }

    private static Vector2 SnapSide(Vector2 e) => SnapDirection(e, 90) is var level && level != e ? level : SnapDirection(e, 45);

    // ---- clouds and flowers ----

    /// <summary>A loop of round bumps with notches between them.</summary>
    private static void OfferCloud(Best best)
    {
        var p = best.Drawn;
        int n = p.Length;
        const int reach = 4;
        float area = 0;
        for (int i = 0; i < n; i++) area += Cross(p[i] - p[0], p[(i + 1) % n] - p[0]);
        int way = MathF.Sign(area);
        var turn = new float[n];
        for (int i = 0; i < n; i++)
        {
            Vector2 a = p[i] - p[(i + n - reach) % n], b = p[(i + reach) % n] - p[i];
            turn[i] = MathF.Atan2(Cross(a, b), Vector2.Dot(a, b)) * way;
        }
        var notches = new List<int>();
        for (int i = 0; i < n; i++)
        {
            if (turn[i] > -30 * Deg2Rad) continue;
            bool lowest = true;
            for (int k = 1; k <= reach; k++) lowest &= turn[i] <= turn[(i + k) % n] && turn[i] < turn[(i + n - k) % n];
            if (lowest) notches.Add(i);
        }
        if (notches.Count is < 3 or > 12) return;

        int m = notches.Count;
        var at = new Vector2[m];
        var bulge = new float[m];
        float full = 0;
        for (int k = 0; k < m; k++) at[k] = p[notches[k]];
        for (int k = 0; k < m; k++)
        {
            Vector2 a = at[k], d = at[(k + 1) % m] - a;
            float l = d.Length();
            if (l < 1) return;
            var side = new Vector2(d.Y, -d.X) / l;
            int to = notches[(k + 1) % m];
            if (to <= notches[k]) to += n;
            float far = 0, sum = 0;
            for (int i = notches[k]; i <= to; i++)
            {
                float h = Vector2.Dot(p[i % n] - a, side);
                sum += h;
                if (MathF.Abs(h) > MathF.Abs(far)) far = h;
            }
            full += far == 0 ? 0 : sum / (to - notches[k] + 1) / far / m;
            if (far * way < 0.08f * l) return; // a straight or hollow part
            bulge[k] = far;
        }
        // Round bumps are fuller than the points of a star: about 0.7 of their height on average, not 0.5.
        float prior = full > 0.6f && m > 3 ? -0.008f : 0.007f;
        best.Offer(ShapeKind.Cloud, Bumps(at, bulge), prior);
        if (m >= 4 && Regular(at, 1, 1, false) is { } even)
        {
            float mean = 0;
            foreach (float h in bulge) mean += h / m;
            Array.Fill(bulge, mean);
            best.Offer(ShapeKind.Flower, Bumps(even, bulge), prior - (m >= 5 ? 0.009f : 0));
        }

        static Vector2[] Bumps(Vector2[] at, float[] bulge)
        {
            var parts = new Vector2[at.Length][];
            for (int k = 0; k < at.Length; k++) parts[k] = ShapeCatalog.Bulge(at[k], at[(k + 1) % at.Length], bulge[k]);
            return ShapeCatalog.Join(parts);
        }
    }

    // ---------------------------------------------------------------- open

    private static ShapeResult RecognizeOpenPath(List<Vector2> list, bool snapAngles)
    {
        var p = list.ToArray();
        // With a head at the end, what comes before it is recognized on its own.
        if (HeadAt(p) is { } tip)
        {
            var shaft = p[..(tip + 1)];
            var points = new List<Vector2>(shaft);
            float chord = Vector2.Distance(shaft[0], shaft[^1]), off = MaxDeviationFromChord(points);
            if (chord > 3 * MinSize && off < 0.09f * chord && (off < 0.045f * chord || ShallowArc(points, snapAngles) is null))
                return new ShapeResult(ShapeKind.Arrow, new[] { shaft[0], SnapEndpoint(shaft[0], shaft[^1], snapAngles) }, false);
            if (LengthOf(shaft) >= 3 * MinSize && BestPath(shaft, snapAngles) is { Cost: < WorstFit } found)
                return new ShapeResult(ShapeKind.CurvedArrow, found.Shape.Vertices, false);
        }
        var best = BestPath(p, snapAngles);
        return best.Cost < WorstFit ? best.Shape : ShapeResult.None;
    }

    private static Best BestPath(Vector2[] p, bool snapAngles)
    {
        var best = new Best(p, false);
        OfferArc(best, snapAngles);
        OfferAngles(best, p, snapAngles);
        OfferWave(best, snapAngles);
        OfferCurve(best, p);
        OfferCatalog(best, ShapeCatalog.Open, false, snapAngles);
        return Spiral(p) is { } spiral && spiral.Cost < best.Cost ? spiral : best;
    }

    /// <summary>A line that is bent on purpose, when an arc follows it much better.</summary>
    private static ShapeResult? ShallowArc(List<Vector2> list, bool snapAngles)
    {
        var p = list.ToArray();
        var best = new Best(p, false);
        float line = best.Offer(ShapeKind.Line, new[] { p[0], p[^1] }, 0);
        best.Cost = float.MaxValue;
        best.Shape = ShapeResult.None;
        OfferArc(best, snapAngles);
        return best.Shape.IsShape && best.Cost < 0.3f * line ? best.Shape : null;
    }

    /// <summary>Where the head of an arrow starts (its tip), when the stroke ends by going back on both sides of one.</summary>
    private static int? HeadAt(Vector2[] p)
    {
        float total = LengthOf(p), done = 0;
        for (int i = 1; i < p.Length - 2; i++)
        {
            done += Vector2.Distance(p[i - 1], p[i]);
            if (done < 0.45f * total) continue;
            int before = i, after = i;
            float back = 0, on = 0, span = 0.1f * done;
            while (before > 0 && back < span) { back += Vector2.Distance(p[before], p[before - 1]); before--; }
            while (after < p.Length - 1 && on < 0.6f * span) { on += Vector2.Distance(p[after], p[after + 1]); after++; }
            Vector2 way = Vector2.Normalize(p[i] - p[before]), next = Vector2.Normalize(p[after] - p[i]);
            if (!(Vector2.Dot(way, next) < -0.3f)) continue;
            var side = new Vector2(-way.Y, way.X);
            float left = 0, right = 0, far = 0, ahead = 0;
            for (int k = i + 1; k < p.Length; k++)
            {
                var d = p[k] - p[i];
                left = MathF.Min(left, Vector2.Dot(d, side));
                right = MathF.Max(right, Vector2.Dot(d, side));
                ahead = MathF.Max(ahead, Vector2.Dot(d, way));
                far = MathF.Max(far, d.Length());
            }
            float least = MathF.Max(3f, 0.04f * done);
            if (-left < least || right < least || far > 0.42f * done || ahead > 0.6f * MathF.Min(-left, right)) continue;
            // The furthest point nearby.
            int tip = i;
            for (int k = i; k < p.Length - 2 && Vector2.Distance(p[k], p[i]) < 0.04f * done; k++)
                if (Vector2.Dot(p[k] - p[i], way) > Vector2.Dot(p[tip] - p[i], way)) tip = k;
            return tip;
        }
        return null;
    }

    private static void OfferArc(Best best, bool snapAngles)
    {
        // Least squares circle.
        var s = best.Drawn;
        double mx = 0, my = 0;
        foreach (var v in s) { mx += v.X; my += v.Y; }
        mx /= s.Length; my /= s.Length;
        double uu = 0, vv = 0, uv = 0, a = 0, b = 0, q = 0;
        foreach (var t in s)
        {
            double u = t.X - mx, v = t.Y - my, w = u * u + v * v;
            uu += u * u; vv += v * v; uv += u * v; a += u * w; b += v * w; q += w;
        }
        double det = uu * vv - uv * uv;
        if (Math.Abs(det) < 1e-9 * (uu + vv) * (uu + vv)) return;
        double cu = (a * vv - b * uv) / det / 2, cv = (b * uu - a * uv) / det / 2;
        double r = Math.Sqrt(cu * cu + cv * cv + q / s.Length);
        if (!(r < 12 * best.Size)) return;
        var c = new Vector2((float)(mx + cu), (float)(my + cv));
        float sweep = 0;
        for (int i = 1; i < s.Length; i++) sweep += MathF.Atan2(Cross(s[i - 1] - c, s[i] - c), Vector2.Dot(s[i - 1] - c, s[i] - c));
        float from = MathF.Atan2(s[0].Y - c.Y, s[0].X - c.X) / Deg2Rad;
        sweep /= Deg2Rad;
        if (MathF.Abs(sweep) is < 15 or > 345) return;
        if (snapAngles)
        {
            // A quarter, half or three quarters of a circle, and ends that lie level or upright from the middle.
            float whole = MathF.Round(sweep / 90) * 90;
            if (whole != 0 && MathF.Abs(sweep - whole) <= 1.5f * AngleSnapDegrees) { from += (sweep - whole) / 2; sweep = whole; }
            float start = MathF.Round(from / 45) * 45;
            if (MathF.Abs(from - start) <= AngleSnapDegrees && sweep % 45 == 0) from = start;
        }
        best.Offer(ShapeKind.Arc, ShapeCatalog.Arc(c, (float)r, from, from + sweep), 0.001f);
    }

    /// <summary>Straight pieces with corners between them: an angle, a connector, stairs, a tick.</summary>
    private static void OfferAngles(Best best, Vector2[] p, bool snapAngles)
    {
        int last = 0;
        foreach (float eps in new[] { 0.1f, 0.06f, 0.04f })
        {
            var keep = new bool[p.Length];
            keep[0] = keep[^1] = true;
            Rdp(p, 0, p.Length - 1, eps * eps * best.Size * best.Size, keep);
            var at = new List<int>();
            for (int i = 0; i < p.Length; i++) if (keep[i]) at.Add(i);
            // The little hook where the pen landed or left is not a piece.
            while (at.Count > 2 && Vector2.Distance(p[at[0]], p[at[1]]) < 0.06f * best.Size) at.RemoveAt(1);
            while (at.Count > 2 && Vector2.Distance(p[at[^1]], p[at[^2]]) < 0.06f * best.Size) at.RemoveAt(at.Count - 2);
            int n = at.Count;
            if (n is < 3 or > 9 || n == last) continue;
            last = n;
            var mid = new Vector2[n - 1];
            var dir = new Vector2[n - 1];
            for (int e = 0; e + 1 < n; e++)
            {
                int skip = (at[e + 1] - at[e]) / 6;
                FitLine(p, at[e] + skip, at[e + 1] - skip, p.Length, out mid[e], out dir[e]);
            }
            Offer(false);
            if (snapAngles) Offer(true);

            void Offer(bool snap)
            {
                var d = (Vector2[])dir.Clone();
                if (snap) for (int e = 0; e < d.Length; e++) d[e] = SnapSide(d[e]);
                var v = new Vector2[n];
                v[0] = mid[0] + d[0] * Vector2.Dot(p[at[0]] - mid[0], d[0]);
                v[^1] = mid[^1] + d[^1] * Vector2.Dot(p[at[^1]] - mid[^1], d[^1]);
                for (int i = 1; i < n - 1; i++)
                    v[i] = Meet(mid[i - 1], d[i - 1], mid[i], d[i]) is { } m && Vector2.Distance(m, p[at[i]]) < 0.12f * best.Size ? m : p[at[i]];
                best.Offer(ShapeKind.Angle, v, 0.004f * (n - 2) + (snap ? 0 : 0.002f));
            }
        }
    }

    /// <summary>A smooth curve (a cubic Bezier) between the ends.</summary>
    private static void OfferCurve(Best best, Vector2[] p)
    {
        var s = best.Drawn.ToArray();
        int n = s.Length;
        var t = new float[n];
        for (int i = 0; i < n; i++) t[i] = i / (float)(n - 1);
        Vector2 a = p[0], d = p[^1], b = a, c = d;
        for (int round = 0; round < 8; round++)
        {
            double bb = 0, cc = 0, bc = 0, bx = 0, by = 0, cx = 0, cy = 0;
            for (int i = 0; i < n; i++)
            {
                float u = t[i], w = 1 - u, fb = 3 * w * w * u, fc = 3 * w * u * u;
                var rest = s[i] - a * (w * w * w) - d * (u * u * u);
                bb += fb * fb; cc += fc * fc; bc += fb * fc;
                bx += fb * rest.X; by += fb * rest.Y; cx += fc * rest.X; cy += fc * rest.Y;
            }
            double det = bb * cc - bc * bc;
            if (Math.Abs(det) < 1e-9) return;
            b = new Vector2((float)((bx * cc - cx * bc) / det), (float)((by * cc - cy * bc) / det));
            c = new Vector2((float)((cx * bb - bx * bc) / det), (float)((cy * bb - by * bc) / det));
            // Move every point to the nearest place on the curve.
            for (int i = 1; i < n - 1; i++)
            {
                float u = t[i], w = 1 - u;
                var at = a * (w * w * w) + b * (3 * w * w * u) + c * (3 * w * u * u) + d * (u * u * u) - s[i];
                var v1 = 3 * (w * w * (b - a) + 2 * w * u * (c - b) + u * u * (d - c));
                var v2 = 6 * (w * (c - 2 * b + a) + u * (d - 2 * c + b));
                float f = Vector2.Dot(at, v1), g = v1.LengthSquared() + Vector2.Dot(at, v2);
                if (g > 1e-6f) t[i] = Math.Clamp(u - f / g, t[i - 1], 1);
            }
        }
        best.Offer(ShapeKind.Curve, ShapeCatalog.Bezier(a, b, c, d, 48), 0.012f);
    }

    /// <summary>A wave or a zigzag along a straight line, with even steps.</summary>
    private static void OfferWave(Best best, bool snapAngles)
    {
        var p = best.Drawn;
        FitLine(p, 0, p.Length - 1, p.Length, out var mid, out var dir);
        for (int pass = 0; pass < 2; pass++)
        {
            if (snapAngles) dir = Vector2.Normalize(SnapDirection(dir, 90));
            var side = new Vector2(-dir.Y, dir.X);
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (var v in p) { float h = Vector2.Dot(v - mid, side); lo = MathF.Min(lo, h); hi = MathF.Max(hi, h); }
            // The turning points: where it goes back by a good part of the height.
            float back = 0.4f * (hi - lo), top = float.MinValue, low = float.MaxValue;
            int topAt = 0, lowAt = 0, going = 0;
            var turns = new List<int>();
            for (int i = 0; i < p.Length; i++)
            {
                float h = Vector2.Dot(p[i] - mid, side);
                if (h > top) { top = h; topAt = i; }
                if (h < low) { low = h; lowAt = i; }
                if (going >= 0 && h < top - back) { if (topAt > 2) turns.Add(topAt); going = -1; low = h; lowAt = i; }
                else if (going <= 0 && h > low + back) { if (lowAt > 2) turns.Add(lowAt); going = 1; top = h; topAt = i; }
            }
            int n = turns.Count;
            if (n < 3) return;
            // The line runs through the middle between the turns.
            Vector2 first = (p[turns[0]] + p[turns[1]]) / 2, end = (p[turns[^2]] + p[turns[^1]]) / 2;
            if (pass == 0)
            {
                dir = Vector2.Normalize(n > 3 ? end - first : p[turns[2]] - p[turns[0]]);
                mid = n > 3 ? (first + end) / 2 : (p[turns[1]] + (p[turns[0]] + p[turns[2]]) / 2) / 2;
                continue;
            }
            float x0 = Vector2.Dot(p[turns[0]] - mid, dir), step = (Vector2.Dot(p[turns[^1]] - mid, dir) - x0) / (n - 1);
            if (!(step > 2)) return;
            float odd = 0, even = 0;
            for (int i = 0; i < n; i++)
            {
                if (MathF.Abs(Vector2.Dot(p[turns[i]] - mid, dir) - x0 - i * step) > 0.45f * step) return; // uneven
                float h = Vector2.Dot(p[turns[i]] - mid, side);
                if (i % 2 == 0) even += h / ((n + 1) / 2); else odd += h / (n / 2);
            }
            float height = (even - odd) / 2, middle = (even + odd) / 2;
            if (MathF.Abs(height) < 0.12f * step) return; // a shaky line
            float from = Vector2.Dot(p[0] - mid, dir), to = Vector2.Dot(p[^1] - mid, dir);

            // A wave lingers at its turns, a zigzag passes every height equally fast: 0.64 and 0.5 of the height on average.
            float lingers = 0;
            for (int i = turns[0]; i < turns[^1]; i++) lingers += MathF.Abs((Vector2.Dot(p[i] - mid, side) - middle) / height) * Vector2.Dot(p[i + 1] - p[i], dir) / (step * (n - 1));
            const float prior = -0.012f;
            int steps = Math.Clamp((int)((to - from) / step * 16), 16, 400);
            var wave = new Vector2[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float x = from + (to - from) * i / steps;
                wave[i] = mid + dir * x + side * (middle + height * MathF.Cos((x - x0) / step * MathF.PI));
            }
            if (lingers >= 0.575f) best.Offer(ShapeKind.Wave, wave, prior);

            var zigzag = new List<Vector2> { At(from) };
            for (int i = (int)MathF.Ceiling((from - x0) / step + 0.12f); x0 + i * step < to - 0.12f * step; i++) zigzag.Add(At(x0 + i * step));
            zigzag.Add(At(to));
            if (lingers < 0.575f) best.Offer(ShapeKind.Zigzag, zigzag.ToArray(), prior);

            Vector2 At(float x)
            {
                float u = MathF.Abs((x - x0) / step) % 2; // 0 at a turn of the first kind, 1 at the other
                return mid + dir * x + side * (middle + height * (u <= 1 ? 1 - 2 * u : 2 * u - 3));
            }
        }
    }

    /// <summary>A spiral with even distances between its turns, from about one and a half turns.</summary>
    private static Best? Spiral(Vector2[] p)
    {
        // Wound up enough at all? Turning is counted on the way itself, so the middle need not be known.
        var s = new Vector2[Samples];
        ShapeCatalog.Resample(p, false, s);
        float turned = 0;
        for (int i = 2; i < s.Length; i++) turned += MathF.Atan2(Cross(s[i - 1] - s[i - 2], s[i] - s[i - 1]), Vector2.Dot(s[i - 1] - s[i - 2], s[i] - s[i - 1]));
        if (MathF.Abs(turned) < 1.45f * MathF.Tau) return null;

        var (min, max) = Extent(s);
        float size = Vector2.Distance(min, max);
        // Walk to the middle that makes the distance grow most evenly with the turn.
        var c = (min + max) / 2;
        double off = Fit(c, out _, out _, out _, out _);
        for (float step = size / 8; step > size / 400;)
        {
            var was = c;
            for (int k = 0; k < 4; k++)
            {
                var at = was + (k % 2 == 0 ? new Vector2(step, 0) : new Vector2(0, step)) * (k < 2 ? 1 : -1);
                double o = Fit(at, out _, out _, out _, out _);
                if (o < off) { off = o; c = at; }
            }
            if (c == was) step /= 2;
        }
        Fit(c, out double a, out double b, out double sweep, out double from);
        float r0 = (float)a, r1 = (float)(a + b * sweep);
        if (Math.Abs(sweep) < 1.45 * Math.Tau || MathF.Min(r0, r1) < -0.1f * size || MathF.Abs(r1 - r0) < 0.45f * MathF.Max(r0, r1)) return null;
        if (MathF.Min(r0, r1) < 0.06f * size) { if (r0 < r1) r0 = 0; else r1 = 0; }
        int n = Math.Clamp((int)(Math.Abs(sweep) / (6 * Deg2Rad)), 24, 600);
        var path = new Vector2[n + 1];
        for (int i = 0; i <= n; i++)
        {
            float t = i / (float)n;
            path[i] = c + Direction((float)(from + sweep * t)) * (r0 + (r1 - r0) * t);
        }
        var best = new Best(p, false);
        best.Offer(ShapeKind.Spiral, path, 0.002f);
        return best;

        // Least squares distance = a + b * turn around a middle; the direction is taken halfway, where it is certain.
        double Fit(Vector2 at, out double a, out double b, out double sweep, out double from)
        {
            double n = s.Length, st = 0, sr = 0, stt = 0, str = 0, srr = 0, angle = 0, half = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0) angle += Math.Atan2(Cross(s[i - 1] - at, s[i] - at), Vector2.Dot(s[i - 1] - at, s[i] - at));
                if (i == s.Length / 2) half = angle;
                double r = Vector2.Distance(s[i], at);
                st += angle; sr += r; stt += angle * angle; str += angle * r; srr += r * r;
            }
            var m = s[s.Length / 2] - at;
            from = Math.Atan2(m.Y, m.X) - half;
            sweep = angle;
            double det = n * stt - st * st;
            b = det < 1e-9 ? 0 : (n * str - st * sr) / det;
            a = (sr - b * st) / n;
            double off = (srr - a * sr - b * str) / n;
            return Math.Abs(angle) < 1.3 * Math.Tau ? off + size * size : off; // the middle has to lie inside
        }
    }

    // ---------------------------------------------------------------- arrow heads on any path

    /// <summary>A path with arrow heads, drawn without lifting the pen. Heads grow with the pen, like those of <see cref="LinePath"/>.</summary>
    public static Vector2[] WithHeads(Vector2[] path, LineEnds ends, float penWidth)
    {
        if (ends == LineEnds.None || path.Length < 2) return path;
        if (path.Length == 2) return LinePath(path[0], path[1], ends, penWidth);
        float head = MathF.Min(MathF.Max(penWidth, 0f) * 3.2f + 9f, 0.3f * LengthOf(path));
        var r = new List<Vector2>(path.Length + 6);
        if (ends == LineEnds.Both)
        {
            var (a, b) = Head(path, head, true);
            r.Add(a); r.Add(path[0]); r.Add(b);
        }
        r.AddRange(path);
        var (c, d) = Head(path, head, false);
        r.Add(c); r.Add(path[^1]); r.Add(d);
        return r.ToArray();

        static (Vector2, Vector2) Head(Vector2[] path, float head, bool atStart)
        {
            Vector2 tip = atStart ? path[0] : path[^1], from = tip;
            for (int i = 1; i < path.Length && Vector2.Distance(from, tip) < 0.8f * head; i++) from = atStart ? path[i] : path[^(i + 1)];
            var along = Vector2.Normalize(tip - from);
            var back = tip - along * (head * 0.87f);
            var side = new Vector2(-along.Y, along.X) * (head * 0.5f);
            return (back + side, back - side);
        }
    }
}
