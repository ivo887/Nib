using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

/// <summary>The outlines that are recognized by how they look as a whole. Drawn in a unit square, y down.</summary>
internal static class ShapeCatalog
{
    /// <summary><paramref name="Path"/> is the clean outline; <paramref name="MinCos"/> how far it may be turned (-1: freely).</summary>
    public sealed record Outline(ShapeKind Kind, Vector2[] Path, float MinCos, float Prior)
    {
        public Vector2 Center;
    }

    public sealed class Set
    {
        public readonly Outline[] Outlines;
        public readonly double[] Samples, MinCos;

        public Set(List<Outline> outlines, bool closed)
        {
            Outlines = outlines.ToArray();
            Samples = new double[Outlines.Length * 2 * ShapeMatch.N];
            MinCos = new double[Outlines.Length];
            for (int i = 0; i < Outlines.Length; i++)
            {
                var o = Outlines[i];
                MinCos[i] = o.MinCos;
                o.Center = Centered(o.Path, closed, Samples.AsSpan(i * 2 * ShapeMatch.N, 2 * ShapeMatch.N));
            }
        }
    }

    public static readonly Set Closed = new(MakeClosed(), true);
    public static readonly Set Open = new(MakeOpen(), false);

    /// <summary>N points at equal distances along the path, around their mean, which is returned.</summary>
    public static Vector2 Centered(ReadOnlySpan<Vector2> path, bool closed, Span<double> to)
    {
        Span<Vector2> s = stackalloc Vector2[ShapeMatch.N];
        Resample(path, closed, s);
        double mx = 0, my = 0;
        foreach (var v in s) { mx += v.X; my += v.Y; }
        mx /= s.Length;
        my /= s.Length;
        for (int i = 0; i < s.Length; i++) { to[2 * i] = s[i].X - mx; to[2 * i + 1] = s[i].Y - my; }
        return new Vector2((float)mx, (float)my);
    }

    /// <summary>Points at equal distances along a path (around a closed one, without repeating the start).</summary>
    public static void Resample(ReadOnlySpan<Vector2> path, bool closed, Span<Vector2> to)
    {
        int segments = closed ? path.Length : path.Length - 1;
        float length = 0;
        for (int i = 0; i < segments; i++) length += Vector2.Distance(path[i], path[(i + 1) % path.Length]);
        float step = length / (closed ? to.Length : to.Length - 1), done = 0;
        int n = 0;
        for (int i = 0; i < segments && n < to.Length; i++)
        {
            Vector2 a = path[i], b = path[(i + 1) % path.Length];
            float l = Vector2.Distance(a, b);
            while (n < to.Length && n * step <= done + l)
            {
                to[n] = l > 0 ? Vector2.Lerp(a, b, (n * step - done) / l) : a;
                n++;
            }
            done += l;
        }
        while (n < to.Length) to[n++] = closed ? path[0] : path[^1];
    }

    // ---------------------------------------------------------------- closed

    private const float Free = -2f, Upright = 0.95f;

    private static List<Outline> MakeClosed()
    {
        var all = new List<Outline>();
        void Add(ShapeKind kind, Vector2[] path, float minCos = Free, float prior = 0.004f) => all.Add(new Outline(kind, path, minCos, prior));

        Add(ShapeKind.Heart, Path(50, t =>
        {
            float a = t * MathF.Tau, s = MathF.Sin(a);
            return new(16 * s * s * s, -(13 * MathF.Cos(a) - 5 * MathF.Cos(2 * a) - 2 * MathF.Cos(3 * a) - MathF.Cos(4 * a)));
        }));
        // Two half rounds on straight sides that meet in a point, as most people draw it.
        Add(ShapeKind.Heart, Join(Bezier(new(0.5f, 0.28f), new(0.42f, 0f), new(0f, 0f), new(0f, 0.34f)), Bezier(new(0f, 0.34f), new(0f, 0.6f), new(0.3f, 0.78f), new(0.5f, 1f)),
            Bezier(new(0.5f, 1f), new(0.7f, 0.78f), new(1f, 0.6f), new(1f, 0.34f)), Bezier(new(1f, 0.34f), new(1f, 0f), new(0.58f, 0f), new(0.5f, 0.28f))));

        foreach (var (tip, depth) in new[] { (50f, 0.35f), (50f, 0f), (50f, -0.35f), (62f, 0.15f), (62f, -0.1f), (62f, -0.35f), (62f, -0.6f), (76f, -0.1f), (76f, -0.35f), (76f, -0.6f) })
            Add(ShapeKind.Moon, Moon(tip, depth));
        foreach (float reach in new[] { 1.7f, 2.2f, 2.9f }) Add(ShapeKind.Teardrop, Teardrop(reach));
        Add(ShapeKind.HalfCircle, Arc(Vector2.Zero, 1, 0, 180));
        Add(ShapeKind.Pie, Join(new[] { Vector2.Zero }, Arc(Vector2.Zero, 1, 0, 90)), prior: 0.007f);
        Add(ShapeKind.Pie, Join(new[] { Vector2.Zero }, Arc(Vector2.Zero, 1, 0, 60)), prior: 0.007f);
        Add(ShapeKind.Pie, Join(new[] { Vector2.Zero }, Arc(Vector2.Zero, 1, 45, 315)), prior: 0.007f);
        Add(ShapeKind.Pie, Join(new[] { Vector2.Zero }, Arc(Vector2.Zero, 1, 0, 270)), prior: 0.007f);
        foreach (float half in new[] { 45f, 60f }) Add(ShapeKind.Leaf, Leaf(half), prior: 0.007f);
        Add(ShapeKind.Infinity, Path(64, t =>
        {
            float a = t * MathF.Tau, d = 1 + MathF.Sin(a) * MathF.Sin(a);
            return new(MathF.Cos(a) / d, 1.25f * MathF.Sin(a) * MathF.Cos(a) / d);
        }));
        Add(ShapeKind.Shield, Join(new Vector2[] { new(0, 0), new(1, 0) }, Bezier(new(1, 0.55f), new(1, 0.85f), new(0.72f, 1.05f), new(0.5f, 1.2f)), Bezier(new(0.5f, 1.2f), new(0.28f, 1.05f), new(0, 0.85f), new(0, 0.55f))), prior: 0.007f);

        foreach (float at in new[] { 60f, 90f, 120f })
        {
            Add(ShapeKind.SpeechBubble, Bubble(at, 1.35f), Upright, 0.005f);
            Add(ShapeKind.SpeechBubble, Bubble(at, 1.6f), Upright, 0.005f);
        }
        foreach (float at in new[] { 0.28f, 0.5f, 0.72f })
            foreach (float lean in new[] { -0.12f, 0.12f })
            {
                Add(ShapeKind.SpeechBubble, BoxBubble(at, lean), Upright, 0.005f);
                float x = at * 1.5f;
                Add(ShapeKind.SpeechBubble, new Vector2[] { new(0, 0), new(1.5f, 0), new(1.5f, 0.8f), new(x + 0.13f, 0.8f), new(x + lean, 1.15f), new(x - 0.13f, 0.8f), new(0, 0.8f) }, Upright, 0.003f);
            }

        foreach (var (m, inner) in new[] { (5, 0.382f), (5, 0.52f), (4, 0.36f), (4, 0.52f), (6, 0.577f), (8, 0.62f) })
            Add(ShapeKind.Star, Star(m, inner));
        foreach (float arm in new[] { 0.16f, 0.24f, 0.34f })
            Add(ShapeKind.Cross, new Vector2[]
            {
                new(0.5f - arm / 1, 0), new(0.5f + arm / 1, 0), new(0.5f + arm, 0.5f - arm), new(1, 0.5f - arm), new(1, 0.5f + arm), new(0.5f + arm, 0.5f + arm),
                new(0.5f + arm, 1), new(0.5f - arm, 1), new(0.5f - arm, 0.5f + arm), new(0, 0.5f + arm), new(0, 0.5f - arm), new(0.5f - arm, 0.5f - arm),
            }, prior: 0.002f);
        foreach (float neck in new[] { 0.4f, 0.55f, 0.68f })
            foreach (float shaft in new[] { 0.16f, 0.25f })
                Add(ShapeKind.BlockArrow, new Vector2[] { new(0, 0.5f - shaft), new(neck, 0.5f - shaft), new(neck, 0), new(1, 0.5f), new(neck, 1), new(neck, 0.5f + shaft), new(0, 0.5f + shaft) }, prior: 0.003f);
        foreach (float neck in new[] { 0.22f, 0.32f })
            foreach (float shaft in new[] { 0.16f, 0.25f })
                Add(ShapeKind.BlockArrow, new Vector2[]
                {
                    new(0, 0.5f), new(neck, 0), new(neck, 0.5f - shaft), new(1 - neck, 0.5f - shaft), new(1 - neck, 0), new(1, 0.5f),
                    new(1 - neck, 1), new(1 - neck, 0.5f + shaft), new(neck, 0.5f + shaft), new(neck, 1),
                }, prior: 0.003f);
        foreach (float roof in new[] { 0.35f, 0.5f })
            Add(ShapeKind.House, new Vector2[] { new(0.5f, 0), new(1, roof), new(1, 1), new(0, 1), new(0, roof) }, prior: 0.005f);
        Add(ShapeKind.Chevron, new Vector2[] { new(0, 0), new(0.65f, 0), new(1, 0.5f), new(0.65f, 1), new(0, 1), new(0.35f, 0.5f) }, prior: 0.003f);
        foreach (bool mirrored in new[] { false, true })
        {
            var bolt = new Vector2[] { new(0.62f, 0), new(0.12f, 0.56f), new(0.46f, 0.56f), new(0.32f, 1), new(0.9f, 0.4f), new(0.55f, 0.4f), new(0.85f, 0) };
            var thin = new Vector2[] { new(0.6f, 0), new(0.15f, 0.56f), new(0.47f, 0.56f), new(0.35f, 1), new(0.85f, 0.42f), new(0.52f, 0.42f) };
            foreach (var b in new[] { bolt, thin })
            {
                if (mirrored) for (int i = 0; i < b.Length; i++) b[i].X = 1 - b[i].X;
                Add(ShapeKind.Lightning, b, 0.8f, 0.003f);
            }
        }
        return all;
    }

    private static List<Outline> MakeOpen()
    {
        var all = new List<Outline>();
        foreach (float m in new[] { 1f, -1f })
        {
            Vector2 V(float x, float y) => new(x * m, y);
            all.Add(new Outline(ShapeKind.Brace, Join(
                Bezier(V(0.3f, 0), V(0.12f, 0), V(0.16f, 0.12f), V(0.16f, 0.25f)), Bezier(V(0.16f, 0.25f), V(0.16f, 0.42f), V(0.12f, 0.48f), V(0, 0.5f)),
                Bezier(V(0, 0.5f), V(0.12f, 0.52f), V(0.16f, 0.58f), V(0.16f, 0.75f)), Bezier(V(0.16f, 0.75f), V(0.16f, 0.88f), V(0.12f, 1), V(0.3f, 1))), Free, -0.004f));
        }
        return all;
    }

    private static Vector2[] Path(int n, Func<float, Vector2> at)
    {
        var p = new Vector2[n];
        for (int i = 0; i < n; i++) p[i] = at(i / (float)n);
        return p;
    }

    internal static Vector2[] Join(params Vector2[][] parts)
    {
        var p = new List<Vector2>();
        foreach (var part in parts)
            foreach (var v in part)
                if (p.Count == 0 || Vector2.DistanceSquared(p[^1], v) > 1e-9f) p.Add(v);
        if (Vector2.DistanceSquared(p[0], p[^1]) < 1e-9f) p.RemoveAt(p.Count - 1);
        return p.ToArray();
    }

    internal static Vector2[] Bezier(Vector2 a, Vector2 b, Vector2 c, Vector2 d, int n = 24)
    {
        var p = new Vector2[n + 1];
        for (int i = 0; i <= n; i++)
        {
            float t = i / (float)n, s = 1 - t;
            p[i] = a * (s * s * s) + b * (3 * s * s * t) + c * (3 * s * t * t) + d * (t * t * t);
        }
        return p;
    }

    /// <summary>Part of a circle from one angle to another, in degrees, both ends included.</summary>
    internal static Vector2[] Arc(Vector2 c, float r, float from, float to)
    {
        int n = Math.Max(2, (int)MathF.Ceiling(MathF.Abs(to - from) / 4f));
        var p = new Vector2[n + 1];
        for (int i = 0; i <= n; i++)
        {
            (float s, float k) = MathF.SinCos((from + (to - from) * i / n) * MathF.PI / 180f);
            p[i] = new Vector2(c.X + r * k, c.Y + r * s);
        }
        return p;
    }

    /// <summary>The arc from a to b that bulges by h to the left of the way (negative: to the right), b included.</summary>
    internal static Vector2[] Bulge(Vector2 a, Vector2 b, float h)
    {
        var d = b - a;
        float l = d.Length();
        if (MathF.Abs(h) < 0.02f * l || l < 1e-6f) return new[] { a, b };
        var side = new Vector2(d.Y, -d.X) / l;
        float r = (l * l / 4 + h * h) / (2 * h);
        var c = (a + b) / 2 + side * (h - r);
        float from = MathF.Atan2(a.Y - c.Y, a.X - c.X), sweep = 4 * MathF.Atan(2 * h / l);
        var p = Arc(c, MathF.Abs(r), from * 180 / MathF.PI, (from + sweep) * 180 / MathF.PI);
        p[0] = a;
        p[^1] = b;
        return p;
    }

    /// <summary>A crescent with its tips <paramref name="tip"/> degrees above and below; the inner edge crosses the middle at <paramref name="depth"/>.</summary>
    private static Vector2[] Moon(float tip, float depth)
    {
        var outer = Arc(Vector2.Zero, 1, tip, 360 - tip);
        Vector2 a = outer[^1], b = outer[0];
        return Join(outer, Bulge(a, b, depth - a.X));
    }

    private static Vector2[] Teardrop(float reach)
    {
        float at = MathF.Acos(1 / reach) * 180 / MathF.PI; // where a line from the tip touches the circle
        return Join(new[] { new Vector2(0, -reach) }, Arc(Vector2.Zero, 1, -90 + at, 270 - at));
    }

    private static Vector2[] Leaf(float half)
    {
        (float s, float c) = MathF.SinCos(half * MathF.PI / 180);
        return Join(Arc(new(0, c), 1, -90 - half, -90 + half), Arc(new(0, -c), 1, 90 - half, 90 + half));
    }

    internal static Vector2[] Star(int tips, float inner)
    {
        var p = new Vector2[2 * tips];
        for (int i = 0; i < p.Length; i++)
        {
            (float s, float c) = MathF.SinCos(i * MathF.PI / tips);
            p[i] = new Vector2(s, -c) * (i % 2 == 0 ? 1 : inner);
        }
        return p;
    }

    private static Vector2[] Bubble(float at, float reach)
    {
        var round = Arc(Vector2.Zero, 1, at + 12, at + 348);
        for (int i = 0; i < round.Length; i++) round[i].X *= 1.4f;
        (float s, float c) = MathF.SinCos((at + (at > 90 ? 8 : at < 90 ? -8 : 0)) * MathF.PI / 180);
        return Join(round, new[] { new Vector2(c * 1.4f * reach, s * reach) });
    }

    private static Vector2[] BoxBubble(float at, float lean)
    {
        const float r = 0.16f, w = 1.4f, h = 0.8f;
        float x = at * w;
        return Join(Arc(new(r, r), r, 180, 270), Arc(new(w - r, r), r, 270, 360), Arc(new(w - r, h - r), r, 0, 90),
            new Vector2[] { new(x + 0.12f, h), new(x + lean, h + 0.3f), new(x - 0.12f, h) }, Arc(new(r, h - r), r, 90, 180));
    }
}
