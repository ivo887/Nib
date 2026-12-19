using System;
using System.Linq;
using Nib.Core.Ink;
using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

public class OutlineMergerTests
{
    /// <summary>Sends a stroke's figures through the merger into <paramref name="target"/>.</summary>
    private sealed class Merged(CoverageSink target) : IStrokeRunSink
    {
        private readonly OutlineMerger _merger = new();
        public IPathSink BeginRun(in StrokeRun run) => _merger.Begin(target.BeginRun(run));
        public void EndRun() { _merger.Finish(); target.EndRun(); }
    }

    private static (CoverageSink Plain, CoverageSink Joined) Both(Stroke s)
    {
        var plain = new CoverageSink();
        var joined = new CoverageSink();
        new StrokeGeometryBuilder().Build(s, plain);
        new StrokeGeometryBuilder().Build(s, new Merged(joined));
        return (plain, joined);
    }

    /// <summary>Same filled area: a point may only differ when the plain outline's own edge is within <paramref name="edge"/>.</summary>
    private static void AssertSameArea(Stroke s, string what, float edge = 0.045f, int samples = 12_000)
    {
        var (plain, joined) = Both(s);
        var b = s.Bounds.Inflate(1f);
        var rnd = new Random(7);
        var pts = s.Points;
        int wrong = 0;
        string first = "";
        for (int i = 0; i < samples; i++)
        {
            float x, y;
            if (i % 3 == 0) { x = b.Left + b.Width * rnd.NextSingle(); y = b.Top + b.Height * rnd.NextSingle(); }
            else
            {
                var p = pts[rnd.Next(pts.Length)];
                float reach = s.Width * 1.6f;
                x = p.X + (rnd.NextSingle() * 2 - 1) * reach;
                y = p.Y + (rnd.NextSingle() * 2 - 1) * reach;
            }
            bool was = plain.Winding(x, y) != 0, now = joined.Winding(x, y) != 0;
            if (was == now) continue;
            bool nearEdge = false;
            for (int ring = 1; ring <= 3 && !nearEdge; ring++)
                for (int k = 0; k < 16 && !nearEdge; k++)
                {
                    var (sin, cos) = MathF.SinCos(k * MathF.PI / 8);
                    nearEdge = (plain.Winding(x + cos * edge * ring / 3, y + sin * edge * ring / 3) != 0) == now;
                }
            if (!nearEdge && wrong++ == 0) first = $"at {x}, {y}: was {(was ? "ink" : "paper")}, winding {plain.Winding(x, y)} -> {joined.Winding(x, y)}";
        }
        Assert.True(wrong == 0, $"{what}: {wrong} points changed, first {first}");
    }

    public static TheoryData<PenKind> Kinds()
    {
        var d = new TheoryData<PenKind>();
        foreach (var k in Enum.GetValues<PenKind>()) d.Add(k);
        return d;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Joined_outlines_fill_the_same_area(PenKind kind)
    {
        foreach (float width in new[] { 0.8f, 2f, 6f, 18f })
        {
            AssertSameArea(TestStrokes.Make(TestStrokes.Handwriting(10, 10, 90), kind, width, StrokeFlags.HasPressure | StrokeFlags.HasTilt), $"{kind} {width} handwriting");
            AssertSameArea(TestStrokes.Make(TestStrokes.Scribble(10, 10, 60), kind, width, StrokeFlags.HasPressure | StrokeFlags.HasTilt), $"{kind} {width} scribble");
            AssertSameArea(TestStrokes.Make(TestStrokes.Line(0, 0, 40, 7, 12), kind, width), $"{kind} {width} line");
        }
    }

    /// <summary>A pen that doubles straight back: the round end of the nib at the turn must stay, however thin the line is.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void Doubling_back_keeps_the_round_end(PenKind kind)
    {
        for (int angle = 0; angle < 180; angle += 15)
        {
            var (sin, cos) = MathF.SinCos(angle * MathF.PI / 180);
            var pts = new InkPoint[12];
            for (int i = 0; i < pts.Length; i++)
            {
                float along = (i < 6 ? i : 11.4f - i) * 0.9f;
                pts[i] = new InkPoint(20 + cos * along, 20 + sin * along, 0.5f, 0, 0, i * 8);
            }
            AssertSameArea(TestStrokes.Make(pts, kind, 1.1f), $"{kind} {angle} degrees", edge: 0.025f);
        }
    }

    [Fact]
    public void Sharp_turns_and_loops_tighter_than_the_nib_keep_their_area()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var rnd = new Random(seed);
            var pts = new InkPoint[40];
            float x = 50, y = 50, dir = 0;
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = new InkPoint(x, y, 0.1f + 0.9f * rnd.NextSingle(), 0, 0, -1, i * 4);
                dir += (rnd.NextSingle() - 0.5f) * (seed % 4 == 0 ? 6f : 1.6f);
                float step = 0.1f + rnd.NextSingle() * (seed % 3 == 0 ? 1f : 4f);
                x += MathF.Cos(dir) * step;
                y += MathF.Sin(dir) * step;
            }
            AssertSameArea(TestStrokes.Make(pts, seed % 2 == 0 ? PenKind.Ballpoint : PenKind.Fountain, 1f + seed % 7), $"seed {seed}", samples: 3000);
        }
    }

    [Fact]
    public void Handwriting_becomes_a_few_outlines()
    {
        int before = 0, after = 0;
        for (int i = 0; i < 10; i++)
        {
            var (plain, joined) = Both(TestStrokes.Make(TestStrokes.Handwriting(10, 10 + i, 150), PenKind.Ballpoint, 2f));
            before += plain.FigureCount;
            after += joined.FigureCount;
        }
        Assert.True(after * 10 < before, $"{before} figures became {after}");
    }

    [Fact]
    public void A_dot_and_a_fill_pass_through()
    {
        var (_, dot) = Both(TestStrokes.Make(TestStrokes.Line(5, 5, 5, 5, 1)));
        Assert.Equal(1, dot.FigureCount);
        Assert.True(dot.Winding(5, 5) > 0);
    }
}
