using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Nib.Core.Ink;
using Nib.Core.Input;
using Xunit;

namespace Nib.Core.Tests;

public class RulerArrowTests
{
    private const float Deg = MathF.PI / 180f;

    // ---- ruler

    [Fact]
    public void A_stroke_next_to_an_edge_follows_it_and_the_middle_moves_the_ruler()
    {
        var r = new Ruler(new Vector2(500, 400), 0);
        Assert.Equal(-1, r.EdgeAt(new Vector2(300, 400 - Ruler.HalfWidth - 10)));
        Assert.Equal(1, r.EdgeAt(new Vector2(300, 400 + Ruler.HalfWidth + 10)));
        Assert.Equal(0, r.EdgeAt(new Vector2(300, 400)));
        Assert.Equal(0, r.EdgeAt(new Vector2(300, 400 - Ruler.HalfWidth - 40)));
        Assert.True(r.Contains(new Vector2(300, 400)));
        Assert.False(r.Contains(new Vector2(300, 480)));
    }

    [Fact]
    public void Points_along_a_turned_edge_are_exactly_on_one_line()
    {
        var r = new Ruler(new Vector2(500, 400), 30 * Deg);
        var on = r.EdgePoint(1, 2);
        var rng = new Random(3);
        for (int i = 0; i < 200; i++)
        {
            var p = Ruler.Project(new Vector2(rng.Next(1000), rng.Next(1000)), on, r.Along);
            Assert.Equal(Ruler.HalfWidth + 2, Vector2.Dot(p - r.Center, r.Across), 2);
        }
    }

    [Fact]
    public void Turning_clicks_at_45_degree_steps_and_numbers_stay_upright()
    {
        var r = new Ruler(new Vector2(500, 400), 0);
        Assert.Equal(45 * Deg, r.Turned(44 * Deg, r.Center, snap: true).Angle, 4);
        Assert.Equal(40 * Deg, r.Turned(40 * Deg, r.Center, snap: true).Angle, 4);
        Assert.Equal(44 * Deg, r.Turned(44 * Deg, r.Center, snap: false).Angle, 4);
        for (int d = -720; d <= 720; d += 7)
        {
            float a = r.Turned(d * Deg, r.Center, snap: false).Angle;
            Assert.InRange(a, -90.1f * Deg, 90.1f * Deg);
            Assert.Equal(0, MathF.Sin(a - d * Deg), 3);
        }
        Assert.Equal(new[] { 45, 90, -45, 0 }, Enumerable.Range(1, 4).Select(n => { var x = r; for (int i = 0; i < n; i++) x = x.NextAngle(); return (int)MathF.Round(x.Angle / Deg); }));
    }

    [Fact]
    public void Turning_about_a_finger_keeps_that_point_of_the_ruler_under_it()
    {
        var r = new Ruler(new Vector2(500, 400), 0);
        var finger = new Vector2(300, 400);
        var t = r.Turned(30 * Deg, finger, snap: false);
        Assert.Equal(200, Vector2.Distance(t.Center, finger), 2);
        Assert.Equal(0, Vector2.Dot(finger - t.Center, t.Across), 2);
    }

    [Fact]
    public void The_ruler_cannot_be_lost_off_screen()
    {
        var r = new Ruler(new Vector2(-900, 5000), 0).Within(1000, 700);
        Assert.Equal(new Vector2(40, 660), r.Center);
        Assert.True(float.IsFinite(new Ruler(default, 0).Within(10, 10).Center.X));
    }

    // ---- arrows

    private static InkPoint[] Path(params (float X, float Y)[] corners)
    {
        var list = new List<InkPoint>();
        for (int i = 1; i < corners.Length; i++)
        {
            var a = new Vector2(corners[i - 1].X, corners[i - 1].Y);
            var b = new Vector2(corners[i].X, corners[i].Y);
            int n = Math.Max(2, (int)(Vector2.Distance(a, b) / 3));
            for (int k = i == 1 ? 0 : 1; k <= n; k++)
            {
                var p = Vector2.Lerp(a, b, k / (float)n);
                list.Add(new InkPoint(p.X + MathF.Sin(list.Count * 1.7f) * 0.4f, p.Y + MathF.Cos(list.Count * 2.3f) * 0.4f, 0.5f, 0, 0, -1, list.Count * 5));
            }
        }
        return list.ToArray();
    }

    [Fact]
    public void An_arrow_drawn_in_one_go_is_recognized()
    {
        var s = ShapeRecognizer.Recognize(Path((100, 100), (260, 103), (235, 88), (260, 103), (236, 120)));
        Assert.Equal(ShapeKind.Arrow, s.Kind);
        Assert.Equal(2, s.Vertices.Length);
        Assert.Equal(s.Vertices[0].Y, s.Vertices[1].Y, 1); // level, like a snapped line
        Assert.InRange(s.Vertices[1].X, 255, 265);
        var down = ShapeRecognizer.Recognize(Path((100, 100), (180, 230), (185, 195), (180, 230), (150, 212)));
        Assert.Equal(ShapeKind.Arrow, down.Kind);
    }

    [Fact]
    public void Lines_hooks_and_zigzags_are_not_arrows()
    {
        Assert.Equal(ShapeKind.Line, ShapeRecognizer.Recognize(Path((100, 100), (260, 103))).Kind);
        Assert.NotEqual(ShapeKind.Arrow, ShapeRecognizer.Recognize(Path((100, 100), (260, 103), (235, 85))).Kind);        // only one side
        Assert.NotEqual(ShapeKind.Arrow, ShapeRecognizer.Recognize(Path((100, 100), (130, 160), (220, 40))).Kind);        // a tick
        Assert.NotEqual(ShapeKind.Arrow, ShapeRecognizer.Recognize(Path((100, 100), (160, 60), (220, 100), (280, 60))).Kind);
    }

    [Theory]
    [InlineData(LineEnds.End, 5)]
    [InlineData(LineEnds.Both, 8)]
    [InlineData(LineEnds.None, 2)]
    public void Arrow_heads_are_symmetric_and_shorter_than_the_line(LineEnds ends, int count)
    {
        var a = new Vector2(10, 20);
        foreach (float length in new[] { 12f, 60f, 800f })
        {
            var b = a + new Vector2(length * 0.6f, length * 0.8f);
            var p = ShapeRecognizer.LinePath(a, b, ends, 3f);
            Assert.Equal(count, p.Length);
            Assert.Contains(a, p);
            Assert.Contains(b, p);
            if (ends == LineEnds.None) continue;
            Assert.Equal(Vector2.Distance(p[^1], b), Vector2.Distance(p[^3], b), 2);
            Assert.True(Vector2.Distance(p[^1], b) < length * 0.65f);
        }
        Assert.Equal(2, ShapeRecognizer.LinePath(a, a, ends, 3f).Length);
    }
}
