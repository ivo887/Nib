using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Model;
using Xunit;
using Xunit.Abstractions;

namespace Nib.Core.Tests;

/// <summary>
/// Benchmarks for the per-frame and per-keystroke paths the main suite (PerformanceBenchmarkTests) does not cover:
/// live wet-ink building while writing, palette search while typing, scroll/view math every scroll frame, and the
/// accent-theme recompute. Each prints a BENCH line (median of several runs, allocations) and asserts a budget that is
/// generous (≈10× the dev-box median) so CI noise never flakes, but a real regression or a new per-frame allocation fails.
/// </summary>
public sealed class PerformanceHotPathTests
{
    private readonly ITestOutputHelper _out;
    public PerformanceHotPathTests(ITestOutputHelper output) => _out = output;

    private readonly record struct Result(double MedianMs, double BestMs, long BytesPerRun);

    private Result Measure(string name, Func<long> workload, int runs = 9, string? unit = null, double perUnitDivisor = 0)
    {
        long sink = workload(); // JIT + tiered warmup
        sink += workload();
        var times = new double[runs];
        long bytes = 0;
        for (int r = 0; r < runs; r++)
        {
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            sink += workload();
            times[r] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            bytes += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - a0);
        }
        Array.Sort(times);
        var res = new Result(times[runs / 2], times[0], bytes / runs);
        string per = unit is not null && perUnitDivisor > 0
            ? string.Format(CultureInfo.InvariantCulture, " | {0,8:0.000} µs/{1}", res.MedianMs * 1000.0 / perUnitDivisor, unit)
            : "";
        _out.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "BENCH | {0,-44} | med={1,8:0.000} ms | best={2,8:0.000} ms | alloc={3,9:0.0} KB{4}",
            name, res.MedianMs, res.BestMs, res.BytesPerRun / 1024.0, per));
        GC.KeepAlive(sink);
        return res;
    }

    private sealed class NullSink : IStrokeRunSink, IPathSink
    {
        public long Ops;
        public IPathSink BeginRun(in StrokeRun run) => this;
        public void EndRun() { }
        public void BeginFigure(float x, float y) => Ops++;
        public void LineTo(float x, float y) => Ops++;
        public void EndFigure() { }
        public void AddCircle(float cx, float cy, float r) => Ops++;
    }

    [Fact]
    public void Hot01_WetInk_LiveWriting_PerFrame()
    {
        // 8 pens × a 600-sample stroke fed 2 samples per frame (240 Hz digitizer at 120 Hz present), each frame doing
        // exactly what the ink thread does: Advance, bake finished segments, redraw the live tail.
        var pens = new[] { PenKind.Ballpoint, PenKind.Fountain, PenKind.Pencil, PenKind.Brush, PenKind.Calligraphy, PenKind.Highlighter, PenKind.Marker, PenKind.Watercolor };
        var pts = TestStrokes.Handwriting(0, 0, 600);
        var flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt;
        var b = new WetStrokeGeometryBuilder();
        var sink = new NullSink();
        int frames = 0;
        long Run()
        {
            frames = 0;
            foreach (var k in pens)
            {
                var (w, d) = PenPreset.DefaultsFor(k);
                b.Begin(k, 0xFF202020, w, d, flags);
                for (int n = 2; n <= pts.Length; n += 2)
                {
                    b.Advance(flags, pts.AsSpan(0, n));
                    b.BakeAll(sink);
                    b.EmitLiveTail(ReadOnlySpan<Vector2>.Empty, sink);
                    frames++;
                }
            }
            return sink.Ops;
        }
        var r = Measure("Hot01_WetInk_LiveWriting_8pens_x300frames", Run, unit: "frame", perUnitDivisor: 2400);
        double perFrameUs = r.MedianMs * 1000.0 / frames;
        Assert.True(perFrameUs < 250, $"live ink frame {perFrameUs:0.0} µs"); // 120 Hz frame = 8333 µs
        Assert.True(r.BytesPerRun < 64 * 1024, $"live ink allocates {r.BytesPerRun} B per 2400 frames (should be ~0)");
    }

    private static List<PageSummary> MakePages(int n)
    {
        var rng = new Random(3);
        string[] words = { "Discrete", "structures", "Calculus", "midterm", "Java", "lecture", "notes", "Relation", "poset", "graph", "proof", "induction", "week", "exam", "lab", "summary" };
        var list = new List<PageSummary>(n);
        var t0 = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < n; i++)
        {
            string title = i % 17 == 0 ? "" : $"{words[rng.Next(words.Length)]} {words[rng.Next(words.Length)]} {i}";
            list.Add(new PageSummary(i, i / 20, i / 200, $"Notebook {i / 200}", 0xFF336699, $"Section {words[(i / 20) % words.Length]}",
                0xFF884422, title, 0, i % 11 == 0, t0.AddMinutes(i * 37 % 9000), i % 5 == 0 ? t0.AddMinutes(i * 13) : null));
        }
        return list;
    }

    [Fact]
    public void Hot02_QuickSwitch_Search_PerKeystroke()
    {
        // 3,000 pages (a full semester), the palette re-filtering on every keystroke of "discrete struct" + backspaces.
        var pages = MakePages(3000);
        string typed = "discrete struct";
        var queries = new List<string> { "" };
        for (int i = 1; i <= typed.Length; i++) queries.Add(typed[..i]);
        for (int i = typed.Length - 1; i >= 0; i--) queries.Add(typed[..i]);
        long Run()
        {
            long n = 0;
            foreach (var q in queries) n += QuickSwitchFilter.FilterPages(pages, q).Count;
            foreach (var q in queries) n += QuickSwitchFilter.FilterPages(pages, q, sortByRecent: true).Count;
            return n;
        }
        var r = Measure("Hot02_QuickSwitch_3000pages_x62keystrokes", Run, unit: "keystroke", perUnitDivisor: queries.Count * 2);
        Assert.True(r.MedianMs / (queries.Count * 2) < 20, "palette search must stay well under a frame per keystroke");
    }

    [Fact]
    public void Hot03_ScrollState_PerScrollFrame()
    {
        // CanvasScrollMath runs every scroll/zoom frame (it feeds the scrollbars and minimap).
        var fixedLayout = new PageLayout { Mode = PageMode.Fixed, SheetCount = 6 };
        var infLayout = new PageLayout { Mode = PageMode.Infinite };
        var content = new RectF(0, 0, 2400, 9000);
        long Run()
        {
            long acc = 0;
            var ext = RectF.Empty;
            for (int i = 0; i < 50_000; i++)
            {
                var v = new ViewState(0.6f + (i % 50) * 0.03f, -(i % 400), -(i * 3 % 12000));
                var s1 = CanvasScrollMath.Compute(fixedLayout, content, v, 1440, 900, 24, ref ext, false);
                var s2 = CanvasScrollMath.Compute(infLayout, content, v, 1440, 900, 24, ref ext, (i & 7) == 0);
                acc += (long)(s1.Vertical.Value + s2.Vertical.Value);
            }
            return acc;
        }
        var r = Measure("Hot03_CanvasScrollMath_100k", Run, unit: "frame", perUnitDivisor: 50_000);
        Assert.True(r.BytesPerRun < 4096, $"scroll math allocates {r.BytesPerRun} B");
    }

    [Fact]
    public void Hot04_ViewGlide_And_WheelSmoothing()
    {
        // Zoom-preset/scrollbar glides (MotionCurve + ViewState.Interpolate) and notched-wheel smoothing per frame.
        var from = new ViewState(1f, 0, 0);
        var to = new ViewState(2.5f, -900, -4200);
        long Run()
        {
            float acc = 0;
            for (int i = 0; i < 200_000; i++)
            {
                float t = (i % 1000) / 999f;
                var v = ViewState.Interpolate(from, to, 720, 450, MotionCurve.Out.Evaluate(t));
                acc += v.OffsetY;
            }
            var wheel = new WheelScrollAnimator();
            long now = 0;
            for (int i = 0; i < 20_000; i++)
            {
                if (i % 12 == 0) wheel.OnWheel(-120, false, (i & 64) != 0, false, 700, 400, now, true);
                wheel.Step(1f / 120f, out float dx, out float dy, out float zf, out _, out _);
                acc += dx + dy + zf;
                now += 8;
            }
            return (long)acc;
        }
        var r = Measure("Hot04_ViewGlide200k_Wheel20k", Run);
        Assert.True(r.BytesPerRun < 4096, $"view motion allocates {r.BytesPerRun} B");
    }

    [Fact]
    public void Hot05_AccentTheme_Recompute()
    {
        // Runs on every Windows accent / wallpaper / theme change, on the UI thread.
        long Run()
        {
            long acc = 0;
            for (int i = 0; i < 2000; i++)
            {
                uint accent = 0xFF000000u | (uint)(i * 2654435761u >> 8);
                var t = DynamicThemeMath.ComputeUserAccentTheme(accent, (i & 1) == 0 ? 0xFF8899AAu : null, (i & 2) == 0 ? 0xFF224466u : null);
                acc += t.PrimaryLight ^ t.ShellDark;
            }
            return acc;
        }
        var r = Measure("Hot05_AccentTheme_2000", Run, unit: "theme", perUnitDivisor: 2000);
        Assert.True(r.MedianMs / 2000 < 1.0, "a theme recompute must cost well under a millisecond");
    }
}
