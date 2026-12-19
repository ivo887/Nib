using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Nib.Core.Ink;
using Xunit;
using Xunit.Abstractions;

namespace Nib.Core.Tests;

/// <summary>Draws every kind of shape the way a hand does (tilted, stretched, wobbly, ends that miss) and counts what is recognized.</summary>
public sealed class ShapeVarietyTests
{
    [Fact]
    public void Rust_and_managed_shape_matching_agree()
    {
        if (!Nib.Core.Native.NibNative.HasShapeMatch) return;
        var r = new Random(5);
        foreach (var kind in Drawn)
        {
            var (path, closed) = Ideal(kind, r);
            var set = closed ? ShapeCatalog.Closed : ShapeCatalog.Open;
            var drawn = new double[2 * ShapeMatch.N];
            ShapeCatalog.Centered(Draw(path, closed, r).Select(p => new Vector2(p.X, p.Y)).ToArray(), closed, drawn);
            ShapeMatch.Result[] fast = new ShapeMatch.Result[set.Outlines.Length], slow = new ShapeMatch.Result[set.Outlines.Length];
            ShapeMatch.Find(drawn, set.Samples, set.MinCos, closed, fast);
            ShapeMatch.FindManaged(drawn, set.Samples, set.MinCos, closed, slow);
            Assert.Equal(slow, fast);
        }
    }

    private readonly ITestOutputHelper _out;
    public ShapeVarietyTests(ITestOutputHelper output) => _out = output;

    private static Vector2[] P(params float[] xy) => Enumerable.Range(0, xy.Length / 2).Select(i => new Vector2(xy[2 * i], xy[2 * i + 1])).ToArray();

    private static Vector2 Polar(float degrees, float r = 1) => new(r * MathF.Cos(degrees * MathF.PI / 180), r * MathF.Sin(degrees * MathF.PI / 180));

    private static IEnumerable<Vector2> Turn(float from, float to, float r = 1, float cx = 0, float cy = 0) =>
        Enumerable.Range(0, 41).Select(i => new Vector2(cx, cy) + Polar(from + (to - from) * i / 40f, r));

    private static float In(Random r, float a, float b) => a + (float)r.NextDouble() * (b - a);

    /// <summary>The outline somebody has in mind, with the proportions people vary.</summary>
    private static (Vector2[] Path, bool Closed) Ideal(ShapeKind kind, Random r)
    {
        Vector2[] Corners(int n, float turn = -90) => Enumerable.Range(0, n).Select(i => Polar(turn + i * 360f / n)).ToArray();
        switch (kind)
        {
            case ShapeKind.Circle: return (Turn(0, 360).SkipLast(1).ToArray(), true);
            case ShapeKind.Ellipse: { float b = In(r, 0.4f, 0.68f); return (Turn(0, 360).SkipLast(1).Select(v => new Vector2(v.X, v.Y * b)).ToArray(), true); }
            case ShapeKind.Triangle: return (P(In(r, 0.2f, 0.8f), 0, 1, 0.9f, 0, 0.9f), true);
            case ShapeKind.Rectangle: { float h = In(r, 0.35f, 0.7f); return (P(0, 0, 1, 0, 1, h, 0, h), true); }
            case ShapeKind.Square: return (P(0, 0, 1, 0, 1, 1, 0, 1), true);
            case ShapeKind.RoundedRectangle:
            {
                float w = In(r, 1.5f, 2.4f), q = In(r, 0.22f, 0.45f);
                return (Turn(180, 270, q, q, q).Concat(Turn(270, 360, q, w - q, q)).Concat(Turn(0, 90, q, w - q, 1 - q)).Concat(Turn(90, 180, q, q, 1 - q)).ToArray(), true);
            }
            case ShapeKind.Diamond: { float w = In(r, 0.55f, 0.75f); return (P(0.5f, 0, 0.5f + w / 2, 0.5f, 0.5f, 1, 0.5f - w / 2, 0.5f), true); }
            case ShapeKind.Parallelogram: { float s = In(r, 0.3f, 0.5f); return (P(s, 0, 1.4f + s, 0, 1.4f, 0.8f, 0, 0.8f), true); }
            case ShapeKind.Trapezoid: { float s = In(r, 0.2f, 0.35f); return (P(s, 0, 1.3f - s, 0, 1.3f, 0.75f, 0, 0.75f), true); }
            case ShapeKind.Kite: return (P(0.5f, 0, 1, 0.35f, 0.5f, 1.4f, 0, 0.35f), true);
            case ShapeKind.Pentagon: return (Corners(5), true);
            case ShapeKind.Hexagon: return (Corners(6, r.Next(2) * 30), true);
            case ShapeKind.Octagon: return (Corners(8, 22.5f), true);
            case ShapeKind.Star:
            {
                if (r.Next(2) == 0) return (Enumerable.Range(0, 5).Select(i => Polar(-90 + i * 144)).ToArray(), true); // across itself
                int n = r.Next(4, 7);
                float inner = In(r, 0.36f, n == 4 ? 0.45f : 0.52f);
                return (Enumerable.Range(0, 2 * n).Select(i => Polar(-90 + i * 180f / n, i % 2 == 0 ? 1 : inner)).ToArray(), true);
            }
            case ShapeKind.Cross: { float a = In(r, 0.3f, 0.4f), b = 1 - a; return (P(a, 0, b, 0, b, a, 1, a, 1, b, b, b, b, 1, a, 1, a, b, 0, b, 0, a, a, a), true); }
            case ShapeKind.BlockArrow: { float n = In(r, 0.45f, 0.66f), s = In(r, 0.22f, 0.32f); return (P(0, s, n, s, n, 0, 1.1f, 0.5f, n, 1, n, 1 - s, 0, 1 - s), true); }
            case ShapeKind.House: { float q = In(r, 0.35f, 0.5f); return (P(0.5f, 0, 1, q, 1, 1.1f, 0, 1.1f, 0, q), true); }
            case ShapeKind.Chevron: return (P(0, 0, 0.6f, 0, 1, 0.5f, 0.6f, 1, 0, 1, 0.4f, 0.5f), true);
            case ShapeKind.Lightning: return (P(0.6f, 0, 0.1f, 0.58f, 0.45f, 0.58f, 0.3f, 1.05f, 0.9f, 0.42f, 0.53f, 0.42f), true);
            case ShapeKind.Heart:
                // Two arcs, then nearly straight sides to the point.
                return (Turn(-20, -200, 0.5f, -0.46f, 0).Concat(P(-0.6f, 0.6f, 0, 1.15f, 0.6f, 0.6f)).Concat(Turn(20, -160, 0.5f, 0.46f, 0)).ToArray(), true);
            case ShapeKind.Moon:
            {
                float tip = In(r, 55, 75), far = In(r, 0.45f, 0.8f);
                Vector2 a = Polar(tip), b = Polar(-tip);
                float back = Vector2.Distance(a, new Vector2(far, 0)), at = MathF.Atan2(a.Y, a.X - far) * 180 / MathF.PI;
                return (Turn(tip, 360 - tip).Concat(Turn(360 - at, at, back, far, 0)).ToArray(), true);
            }
            case ShapeKind.Teardrop: { float q = In(r, 1.8f, 2.5f); return (P(0, -q).Concat(Turn(-35, 215)).ToArray(), true); }
            case ShapeKind.HalfCircle: return (Turn(180, 360).ToArray(), true);
            case ShapeKind.Pie: return (P(0, 0).Concat(Turn(-90, r.Next(2) * 180)).ToArray(), true);
            case ShapeKind.Leaf: { float h = In(r, 46, 60); float c = MathF.Cos(h * MathF.PI / 180); return (Turn(-90 - h, -90 + h, 1, 0, c).Concat(Turn(90 - h, 90 + h, 1, 0, -c)).ToArray(), true); }
            case ShapeKind.Infinity: return (Enumerable.Range(0, 80).Select(i => i / 80f * MathF.Tau).Select(t => new Vector2(MathF.Sin(t), 0.45f * MathF.Sin(2 * t))).ToArray(), true);
            case ShapeKind.SpeechBubble:
                return r.Next(2) == 0
                    ? (Turn(135, 135 + 330).Select(v => new Vector2(v.X * 1.45f, v.Y)).Append(new Vector2(-1.1f, 1.4f)).ToArray(), true)
                    : (P(0, 0, 1.5f, 0, 1.5f, 0.8f, 0.6f, 0.8f, 0.35f, 1.15f, 0.32f, 0.8f, 0, 0.8f), true);
            case ShapeKind.Cloud:
            {
                // Bumps around an oval, each as wide as it happens to come out.
                int n = r.Next(5, 9);
                var at = new float[n + 1];
                for (int i = 0; i < n; i++) at[i] = i * 360f / n + In(r, -9, 9);
                at[n] = at[0] + 360;
                var p = new List<Vector2>();
                for (int i = 0; i < n; i++)
                {
                    Vector2 a = Polar(at[i]) * new Vector2(1.5f, 0.9f), b = Polar(at[i + 1]) * new Vector2(1.5f, 0.9f);
                    var d = b - a;
                    float high = In(r, 0.32f, 0.5f);
                    for (int k = 0; k < 20; k++) p.Add(a + d * (k / 20f) + new Vector2(d.Y, -d.X) * high * MathF.Sqrt(1 - (k / 10f - 1) * (k / 10f - 1)));
                }
                return (p.ToArray(), true);
            }
            case ShapeKind.Flower:
            {
                int n = r.Next(5, 8);
                return (Enumerable.Range(0, 160).Select(i => Polar(i * 2.25f, 0.62f + 0.38f * MathF.Sqrt(MathF.Abs(MathF.Sin(i * 2.25f * n / 360 * MathF.PI))))).ToArray(), true);
            }
            case ShapeKind.Shield: // straight down to the middle, then a quarter of an ellipse to the point on both sides
                return (P(0, 0, 1, 0).Concat(Enumerable.Range(0, 21).Select(i => Polar(i * 4.5f)).Select(v => new Vector2(0.5f + 0.5f * MathF.Pow(MathF.Max(0, v.X), 1.25f), 0.5f + 0.7f * v.Y)))
                    .Concat(Enumerable.Range(0, 21).Select(i => Polar(90 - i * 4.5f)).Select(v => new Vector2(0.5f - 0.5f * MathF.Pow(MathF.Max(0, v.X), 1.25f), 0.5f + 0.7f * v.Y))).ToArray(), true);
            case ShapeKind.Line: return (P(0, 0, 1, In(r, -1, 1)), false);
            case ShapeKind.Arrow: return (P(0, 0, 1, 0, 0.82f, -0.13f, 1, 0, 0.82f, 0.13f), false);
            case ShapeKind.CurvedArrow: return (Turn(180, 290).Concat(new[] { Polar(290) + new Vector2(-0.3f, 0.02f), Polar(290), Polar(290) + new Vector2(-0.1f, -0.28f) }).ToArray(), false);
            case ShapeKind.Angle: return r.Next(2) == 0 ? (P(0, 0, 0, 1, In(r, 0.7f, 1.2f), 1), false) : (P(0, 0, 0.6f, 0, 0.6f, 0.7f, 1.3f, 0.7f), false);
            case ShapeKind.Arc: { float s = In(r, 90, 220); return (Turn(-90 - s / 2, -90 + s / 2).ToArray(), false); }
            case ShapeKind.Curve: return (Enumerable.Range(0, 60).Select(i => i / 59f).Select(t => new Vector2(t * 1.6f, 0.5f * MathF.Sin(t * MathF.Tau))).ToArray(), false); // one S
            case ShapeKind.Wave: { float n = In(r, 2.2f, 4); return (Enumerable.Range(0, 160).Select(i => i / 159f).Select(t => new Vector2(t * n * 0.6f, 0.2f * MathF.Sin(t * n * MathF.Tau))).ToArray(), false); }
            case ShapeKind.Zigzag: { int n = r.Next(5, 10); return (Enumerable.Range(0, n).Select(i => new Vector2(i * 0.3f, i % 2 * 0.5f)).ToArray(), false); }
            case ShapeKind.Spiral: { float n = In(r, 2, 3.6f); return (Enumerable.Range(0, 200).Select(i => i / 199f).Select(t => Polar(t * n * 360, 0.05f + 0.95f * t)).ToArray(), false); }
            case ShapeKind.Brace:
                return (Turn(-90, -180, 0.15f, 0.3f, 0.15f).Concat(Turn(0, 90, 0.15f, 0, 0.35f)).Concat(Turn(-90, 0, 0.15f, 0, 0.65f)).Concat(Turn(180, 90, 0.15f, 0.3f, 0.85f)).ToArray(), false);
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>What the hand makes of it.</summary>
    internal static InkPoint[] Draw(Vector2[] path, bool closed, Random r, float care = 1)
    {
        // Tilted and stretched a little, at some size, starting anywhere in either direction.
        (float s, float c) = MathF.SinCos(In(r, -6, 6) * care * MathF.PI / 180);
        float size = In(r, 70, 260), wide = In(r, 1 - 0.04f * care, 1 + 0.04f * care);
        var v = path.Select(p => new Vector2(p.X * wide, p.Y / wide)).Select(p => new Vector2(p.X * c - p.Y * s, p.X * s + p.Y * c) * size).ToList();
        if (closed)
        {
            int first = r.Next(v.Count);
            v = v.Skip(first).Concat(v.Take(first + 1)).ToList();
            if (r.Next(2) == 0) v.Reverse();
        }
        // Even steps, corners cut a little, and the whole thing bent by slow waves.
        var even = new Vector2[240];
        ShapeCatalog.Resample(v.ToArray(), false, even);
        var (min, max) = (new Vector2(even.Min(p => p.X), even.Min(p => p.Y)), new Vector2(even.Max(p => p.X), even.Max(p => p.Y)));
        float all = Vector2.Distance(min, max);
        var bend = Enumerable.Range(0, 8).Select(_ => In(r, 0, MathF.Tau)).ToArray();
        var drawn = new List<InkPoint>();
        var miss = new Vector2(In(r, -0.03f, 0.03f), In(r, -0.03f, 0.03f)) * all * care;
        for (int i = 0; i < even.Length; i++)
        {
            var p = (even[Math.Max(0, i - 1)] + even[i] + even[Math.Min(even.Length - 1, i + 1)]) / 3;
            float t = i / 239f;
            var slow = new Vector2(
                MathF.Sin(t * 6.5f + bend[0]) + 0.7f * MathF.Sin(t * 15 + bend[1]) + 0.35f * MathF.Sin(t * 37 + bend[2]),
                MathF.Sin(t * 6.1f + bend[3]) + 0.7f * MathF.Sin(t * 17 + bend[4]) + 0.35f * MathF.Sin(t * 41 + bend[5]));
            p += slow * 0.009f * all * care + miss * t * t + new Vector2(In(r, -0.4f, 0.4f), In(r, -0.4f, 0.4f));
            drawn.Add(new InkPoint(300 + p.X, 300 + p.Y, 0.5f, 0, 0, -1, i * 6));
        }
        return drawn.ToArray();
    }

    public static readonly ShapeKind[] Drawn =
    {
        ShapeKind.Circle, ShapeKind.Ellipse, ShapeKind.Triangle, ShapeKind.Rectangle, ShapeKind.Square, ShapeKind.RoundedRectangle, ShapeKind.Diamond, ShapeKind.Parallelogram,
        ShapeKind.Trapezoid, ShapeKind.Kite, ShapeKind.Pentagon, ShapeKind.Hexagon, ShapeKind.Octagon, ShapeKind.Star, ShapeKind.Cross, ShapeKind.BlockArrow, ShapeKind.House,
        ShapeKind.Chevron, ShapeKind.Lightning, ShapeKind.Heart, ShapeKind.Moon, ShapeKind.Teardrop, ShapeKind.HalfCircle, ShapeKind.Pie, ShapeKind.Leaf, ShapeKind.Infinity,
        ShapeKind.SpeechBubble, ShapeKind.Cloud, ShapeKind.Flower, ShapeKind.Shield, ShapeKind.Line, ShapeKind.Arrow, ShapeKind.CurvedArrow, ShapeKind.Angle, ShapeKind.Arc, ShapeKind.Curve,
        ShapeKind.Wave, ShapeKind.Zigzag, ShapeKind.Spiral, ShapeKind.Brace,
    };

    [Fact]
    public void Hand_drawn_shapes_of_every_kind_are_recognized()
    {
        const int each = 150;
        var report = new StringBuilder();
        var poor = new List<string>();
        int right = 0;
        foreach (var kind in Drawn)
        {
            var r = new Random(1000 + (int)kind);
            var got = new Dictionary<ShapeKind, int>();
            for (int i = 0; i < each; i++)
            {
                var (path, closed) = Ideal(kind, r);
                var k = ShapeRecognizer.Recognize(Draw(path, closed, r)).Kind;
                got[k] = got.GetValueOrDefault(k) + 1;
            }
            int hit = got.GetValueOrDefault(kind);
            right += hit;
            report.AppendLine($"{kind,-18}{100.0 * hit / each,6:0.0}%   {string.Join(", ", got.Where(g => g.Key != kind).OrderByDescending(g => g.Value).Select(g => $"{g.Key} {g.Value}"))}");
            if (hit < 0.9 * each) poor.Add($"{kind} {100.0 * hit / each:0}%");
        }
        report.AppendLine($"all {100.0 * right / (each * Drawn.Length):0.0}%");
        _out.WriteLine(report.ToString());
        Assert.True(poor.Count == 0, string.Join(", ", poor) + "\n" + report);
        Assert.True(right >= 0.96 * each * Drawn.Length, report.ToString());
    }
}
