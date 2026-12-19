using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using Nib.Core.Editing;
using Nib.Core.Export;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Nib.Core.Serialization;
using Nib.Core.Spatial;
using Nib.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Nib.Core.Tests;

/// <summary>
/// Reproducible performance and GC-allocation benchmark suite covering every major feature of Nib.
/// Measures wall time (ms), per-op latency, and managed bytes allocated after JIT warmup.
/// </summary>
public sealed class PerformanceBenchmarkTests
{
    private readonly ITestOutputHelper _out;

    public PerformanceBenchmarkTests(ITestOutputHelper output) => _out = output;

    private readonly record struct BenchResult(double Ms, long Bytes, long Sink);

    private BenchResult Measure(string name, Action warmup, Func<long> workload, int repeats = 1)
    {
        warmup();
        long bestTicks = long.MaxValue;
        long totalTicks = 0;
        long bytes = 0;
        long sink = 0;
        for (int r = 0; r < repeats; r++)
        {
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            long val = workload();
            long dt = Stopwatch.GetTimestamp() - t0;
            long da = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
            sink += val;
            totalTicks += dt;
            if (dt < bestTicks) bestTicks = dt;
            bytes += da;
        }
        double avgMs = (totalTicks / (double)repeats) * 1000.0 / Stopwatch.Frequency;
        double bestMs = bestTicks * 1000.0 / Stopwatch.Frequency;
        long avgBytes = bytes / repeats;
        _out.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "BENCH | {0,-44} | avg={1,8:0.000} ms | best={2,8:0.000} ms | alloc={3,9:0.0} KB",
            name, avgMs, bestMs, avgBytes / 1024.0));
        return new BenchResult(avgMs, avgBytes, sink);
    }

    private static PenKind[] AllPenKinds => new[]
    {
        PenKind.Ballpoint, PenKind.Fountain, PenKind.Pencil, PenKind.Brush,
        PenKind.Calligraphy, PenKind.Highlighter, PenKind.Marker, PenKind.Watercolor,
    };

    private static RawSample[][] BuildRawStrokeBatch(int strokeCount, int ptsPerStroke, int seed = 42)
    {
        var rng = new Random(seed);
        var batch = new RawSample[strokeCount][];
        for (int s = 0; s < strokeCount; s++)
        {
            var arr = new RawSample[ptsPerStroke];
            float y0 = (s % 40) * 60f + 20f;
            float x0 = (s / 40) * 40f + 10f;
            for (int i = 0; i < ptsPerStroke; i++)
            {
                float u = i / (float)(ptsPerStroke - 1);
                float x = x0 + u * 240f + MathF.Sin(u * 12f) * 6f;
                float y = y0 + MathF.Cos(u * 9f) * 8f;
                float p = Math.Clamp(0.15f + 0.8f * MathF.Sin(u * MathF.PI) + (float)(rng.NextDouble() - 0.5) * 0.02f, 0.02f, 1f);
                float tx = 18f + 50f * MathF.Sin(u * MathF.PI);
                float ty = 12f + 20f * MathF.Cos(u * MathF.PI);
                float tw = (s & 1) == 0 ? (u * 180f) : -1f;
                arr[i] = new RawSample(x, y, p, tx, ty, tw, (ulong)i * 4167UL);
            }
            batch[s] = arr;
        }
        return batch;
    }

    private static Stroke[] BuildMixedPageStrokes(int count, int ptsPerStroke, int seed = 7)
    {
        var raw = BuildRawStrokeBatch(count, ptsPerStroke, seed);
        var kinds = AllPenKinds;
        var strokes = new Stroke[count];
        for (int i = 0; i < count; i++)
        {
            var k = kinds[i % kinds.Length];
            var (w, d) = PenPreset.DefaultsFor(k);
            var pts = new InkPoint[ptsPerStroke];
            for (int p = 0; p < ptsPerStroke; p++)
            {
                ref readonly var r = ref raw[i][p];
                pts[p] = new InkPoint(r.X, r.Y, r.Pressure, r.TiltX, r.TiltY, r.Twist, (int)(r.TimestampUs / 1000UL));
            }
            var flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt | (raw[i][0].Twist >= 0 ? StrokeFlags.HasTwist : 0);
            uint col = k == PenKind.Highlighter ? 0xFFFFE135u : 0xFF1A2B3Cu;
            strokes[i] = new Stroke(i + 1, i + 1, k, col, w, d, flags, pts);
        }
        return strokes;
    }

    private sealed class NullCountingSink : IStrokeRunSink, IPathSink
    {
        public long Checksum;
        public IPathSink BeginRun(in StrokeRun run) { Checksum += run.Multiply ? 1 : 2; return this; }
        public void EndRun() { }
        public void BeginFigure(float x, float y) { Checksum++; }
        public void LineTo(float x, float y) { Checksum++; }
        public void EndFigure() { }
        public void AddCircle(float cx, float cy, float r) { Checksum++; }
    }

    private sealed class CountingBackgroundSink : IBackgroundSink
    {
        public long Ops;
        public void FillRect(RectF rect, uint color) => Ops++;
        public void Line(float x0, float y0, float x1, float y1, float width, uint color) => Ops++;
        public void Dot(float cx, float cy, float radius, uint color) => Ops++;
    }

    private sealed class NullGestureHandler : ITouchGestureHandler
    {
        public long Events;
        public void OnPan(float dx, float dy) => Events++;
        public void OnZoom(float factor, float centerX, float centerY) => Events++;
        public void OnPanEnd(float velocityX, float velocityY) => Events++;
        public void OnMultiFingerTap(int fingers) => Events++;
    }

    [Fact]
    public void Bench01_InkProcessor_240Hz_InputPipeline()
    {
        var strokes = BuildRawStrokeBatch(100, 200);
        var tilt = new TiltSettings { Enabled = true, DeadZoneDeg = 4f };
        var proc = new InkProcessor();

        long Run()
        {
            long sum = 0;
            for (int s = 0; s < strokes.Length; s++)
            {
                var pts = strokes[s];
                var (ax0, ay0) = tilt.Apply(pts[0].TiltX, pts[0].TiltY);
                var s0 = new RawSample(pts[0].X, pts[0].Y, pts[0].Pressure, ax0, ay0, pts[0].Twist, pts[0].TimestampUs);
                proc.Begin(in s0, 0.2f, StrokeFlags.HasPressure);
                for (int i = 1; i < pts.Length; i++)
                {
                    var (ax, ay) = tilt.Apply(pts[i].TiltX, pts[i].TiltY);
                    var si = new RawSample(pts[i].X, pts[i].Y, pts[i].Pressure, ax, ay, pts[i].Twist, pts[i].TimestampUs);
                    proc.Add(in si);
                }
                sum += proc.End().Length;
            }
            return sum;
        }

        var res = Measure("Bench01_InkProcessor_240Hz_20kSamples", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench02_NibModel_All8Nibs_Footprints()
    {
        var pts = new InkPoint[10_000];
        for (int i = 0; i < pts.Length; i++)
        {
            float u = (i % 200) / 199f;
            pts[i] = new InkPoint(i * 0.5f, MathF.Sin(u * 6f) * 10f, 0.1f + 0.85f * u, 10f + 70f * u, 25f * MathF.Cos(u * 4f), u * 180f, i * 4);
        }
        var kinds = AllPenKinds;
        var widths = new float[kinds.Length];
        var dyns = new PenDynamics[kinds.Length];
        for (int k = 0; k < kinds.Length; k++) (widths[k], dyns[k]) = PenPreset.DefaultsFor(kinds[k]);

        long Run()
        {
            long sum = 0;
            var speed = new SpeedTracker();
            for (int k = 0; k < kinds.Length; k++)
            {
                var kind = kinds[k];
                float w = widths[k];
                var d = dyns[k];
                for (int i = 0; i < pts.Length; i++)
                {
                    float spd = speed.Next(in pts[i]);
                    NibModel.Compute(kind, w, d, StrokeFlags.HasPressure | StrokeFlags.HasTilt | StrokeFlags.HasTwist, in pts[i], spd, out var fp);
                    sum += (long)(fp.Rx * 10f + fp.Ry * 10f + fp.Angle + fp.Strength * 10f);
                }
            }
            return sum;
        }

        var res = Measure("Bench02_NibModel_80kFootprints_All8Nibs", () => Run(), Run, repeats: 5);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench03_StrokeGeometryBuilder_All8Nibs()
    {
        var strokes = BuildMixedPageStrokes(1600, 120);
        var builder = new StrokeGeometryBuilder();
        var sink = new NullCountingSink();

        long Run()
        {
            sink.Checksum = 0;
            for (int i = 0; i < strokes.Length; i++) builder.Build(strokes[i], sink);
            return sink.Checksum;
        }

        var res = Measure("Bench03_StrokeGeometryBuilder_1600Strokes", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 10000 && res.Sink != 0);
    }

    [Fact]
    public void Bench04_SpatialGrid_10kStrokes_InsertQueryRemove()
    {
        var strokes = BuildMixedPageStrokes(10_000, 12);
        var results = new List<Stroke>(256);

        long Run()
        {
            var grid = new SpatialGrid<Stroke>(256f);
            for (int i = 0; i < strokes.Length; i++) grid.Insert(strokes[i]);

            long sum = 0;
            for (int q = 0; q < 2000; q++)
            {
                results.Clear();
                float qx = (q % 50) * 180f;
                float qy = (q / 50) * 60f;
                grid.Query(new RectF(qx, qy, qx + 512f, qy + 512f), results);
                sum += results.Count;
            }
            for (int i = 0; i < 1000; i++)
            {
                grid.Remove(strokes[i]);
                grid.Insert(strokes[i]);
            }
            return sum + grid.Count;
        }

        var res = Measure("Bench04_SpatialGrid_10kStrokes_Ops", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench05_StrokeEraser_FindTouched_And_PixelCut()
    {
        var strokes = BuildMixedPageStrokes(5000, 120);
        var page = Page.Load(1, 1, "ErasePerf", new PageLayout(), strokes, Array.Empty<TextContainer>());
        var eraser = new StrokeEraser();
        var touched = new List<Stroke>(64);

        long Run()
        {
            long sum = 0;
            for (int i = 0; i < 200; i++)
            {
                touched.Clear();
                float x = (i * 37) % 3000;
                float y = (i * 53) % 2400;
                eraser.FindTouched(page, x, y, x + 28f, y + 18f, 12f, touched);
                sum += touched.Count;
            }
            for (int i = 0; i < 150; i++)
            {
                var s = strokes[i % strokes.Length];
                var c = s.Bounds;
                var cut = eraser.Cut(s, c.CenterX - 5f, c.Top - 10f, c.CenterX + 5f, c.Bottom + 10f, 8f);
                sum += cut?.Count ?? 0;
            }
            return sum;
        }

        var res = Measure("Bench05_StrokeEraser_FindTouched_Cut", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench06_Selection_Lasso_Transform_Paste_InsertSpace()
    {
        var strokes = BuildMixedPageStrokes(5000, 80);
        var page = Page.Load(1, 1, "SelPerf", new PageLayout(), strokes, Array.Empty<TextContainer>());
        var lasso = new Vector2[180];
        for (int i = 0; i < lasso.Length; i++)
        {
            float a = i * (MathF.Tau / lasso.Length);
            lasso[i] = new Vector2(1800f + 1600f * MathF.Cos(a), 1000f + 850f * MathF.Sin(a));
        }
        var sel = new Selection();

        long Run()
        {
            long sum = 0;
            for (int r = 0; r < 10; r++)
            {
                SelectionOps.Select(page, lasso, sel);
                sum += sel.Strokes.Count;
            }
            var tCmd = SelectionOps.Transform(sel, Matrix3x2.CreateTranslation(20f, 35f), "Move");
            var rotCmd = SelectionOps.Transform(sel, SelectionOps.RotateAround(new Vector2(1800f, 1000f), 0.1f), "Rotate");
            var pasteCmd = SelectionOps.PasteCopies(page, sel.Strokes, sel.Texts, 15f, 15f);
            var insCmd = SelectionOps.InsertSpace(page, 800f, 40f, vertical: true);
            var pullCmd = SelectionOps.InsertSpace(page, 800f, -20f, vertical: true);
            return sum + (tCmd != null ? 1 : 0) + (rotCmd != null ? 1 : 0) + (pasteCmd != null ? 1 : 0) + (insCmd != null ? 1 : 0) + (pullCmd != null ? 1 : 0);
        }

        var res = Measure("Bench06_Selection_Lasso_Transform_Space", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench07_Page_BatchedEdits_And_BulkUndoRedo()
    {
        var initial = BuildMixedPageStrokes(5000, 16);
        var bulkOld = initial.Take(1500).ToArray();
        var bulkNew = bulkOld.Select(s => s.WithColor(0xFFCC2211u)).ToArray();

        long Run()
        {
            var page = Page.Load(1, 1, "PagePerf", new PageLayout(), initial, Array.Empty<TextContainer>());
            long sum = 0;

            for (int b = 0; b < 30; b++)
            {
                page.BeginBatch();
                int offset = (b * 40) % 3000;
                for (int i = 0; i < 40; i++)
                {
                    var s = page.Strokes[offset + i];
                    var rep = s.WithColor(0xFF0055AAu);
                    page.ReplaceStrokes(new[] { s }, new[] { rep });
                }
                var (rem, add) = page.EndBatch(new RectF(0, 0, 500, 500));
                sum += rem.Length + add.Length;
            }

            var cmd = new StrokesCommand("BulkRecolor", bulkOld, bulkNew);
            for (int u = 0; u < 5; u++)
            {
                page.Execute(cmd);
                page.UndoLast();
                page.RedoLast();
                page.UndoLast();
            }
            return sum + page.Strokes.Count;
        }

        var res = Measure("Bench07_Page_BatchedEdits_BulkUndoRedo", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench08_ShapeRecognizer_Recognize_And_ToInkPoints()
    {
        var shapes = new InkPoint[500][];
        for (int s = 0; s < shapes.Length; s++)
        {
            var pts = new InkPoint[120];
            int kind = s % 5;
            for (int i = 0; i < pts.Length; i++)
            {
                float u = i / (float)(pts.Length - 1);
                float x, y;
                if (kind == 0) { x = 10f + u * 200f; y = 20f + u * 4f; } // line
                else if (kind == 1) { float a = u * MathF.Tau; x = 100f + 60f * MathF.Cos(a); y = 100f + 60f * MathF.Sin(a); } // circle
                else if (kind == 2) { float a = u * MathF.Tau; x = 100f + 90f * MathF.Cos(a); y = 100f + 40f * MathF.Sin(a); } // ellipse
                else if (kind == 3)
                {
                    // rectangle perimeter
                    float seg = u * 4f;
                    int edge = Math.Min(3, (int)seg);
                    float f = seg - edge;
                    (x, y) = edge switch
                    {
                        0 => (10f + f * 120f, 10f),
                        1 => (130f, 10f + f * 80f),
                        2 => (130f - f * 120f, 90f),
                        _ => (10f, 90f - f * 80f),
                    };
                }
                else { x = u * 200f; y = 50f + MathF.Sin(u * 25f) * 35f; } // scribble
                pts[i] = new InkPoint(x, y, 0.5f, 10f, 5f, -1f, i * 4);
            }
            shapes[s] = pts;
        }

        long Run()
        {
            long sum = 0;
            for (int i = 0; i < shapes.Length; i++)
            {
                var r = ShapeRecognizer.Recognize(shapes[i], snapAngles: true);
                if (r.IsShape) sum += ShapeRecognizer.ToInkPoints(r, shapes[i]).Length;
            }
            return sum;
        }

        var res = Measure("Bench08_ShapeRecognizer_500Shapes", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench09_BackgroundPattern_All5Patterns()
    {
        var kinds = new[] { BackgroundKind.Lined, BackgroundKind.Grid, BackgroundKind.Graph, BackgroundKind.Dots, BackgroundKind.Cornell };
        var layouts = kinds.Select(k => new PageLayout { Mode = PageMode.Fixed, Background = new BackgroundSpec { Kind = k, Spacing = 24f } }).ToArray();
        var infLayouts = kinds.Select(k => new PageLayout { Mode = PageMode.Infinite, Background = new BackgroundSpec { Kind = k, Spacing = 24f } }).ToArray();
        var sink = new CountingBackgroundSink();

        long Run()
        {
            sink.Ops = 0;
            for (int i = 0; i < 250; i++)
            {
                var rect = new RectF(0, (i % 5) * 200f, 512f, (i % 5) * 200f + 512f);
                BackgroundPattern.Emit(layouts[i % layouts.Length], rect, 1f, sink);
                BackgroundPattern.Emit(infLayouts[i % infLayouts.Length], rect, 1f, sink);
            }
            return sink.Ops;
        }

        var res = Measure("Bench09_BackgroundPattern_500Tiles", () => Run(), Run, repeats: 5);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench10_TouchGestures_ViewController_Inertia_TileMath()
    {
        var handler = new NullGestureHandler();
        var gestures = new TouchGestureEngine(handler);
        var vc = new ViewController();
        vc.SetViewport(1920f, 1080f);
        vc.SetPage(new PageLayout { Mode = PageMode.Infinite }, null);
        var inertia = new InertiaAnimator();

        long Run()
        {
            handler.Events = 0;
            RectF infExtent = RectF.Empty;
            var content = new RectF(0, 0, 2400, 4000);
            long sum = 0;

            for (int c = 0; c < 100; c++)
            {
                gestures.Down(1, 300f, 300f, c * 1000L);
                gestures.Down(2, 500f, 300f, c * 1000L + 2);
                for (int t = 1; t <= 100; t++)
                {
                    float d = t * 1.5f;
                    gestures.Move(1, 300f + d, 300f + d * 0.5f, c * 1000L + t * 8L);
                    gestures.Move(2, 500f + d * 1.1f, 300f + d * 0.6f, c * 1000L + t * 8L);
                    vc.Pan(0.5f, -0.3f);
                    vc.ZoomAt(1.001f, 960f, 540f);
                    var ss = CanvasScrollMath.Compute(vc.Layout, content, vc.State, 1920f, 1080f, 24f, ref infExtent, lockExtent: false);
                    TileMath.TileRange(vc.VisiblePageRect, TileMath.PixelsPerUnit(TileMath.ZoomKey(vc.State.Zoom)), out int x0, out int y0, out int x1, out int y1);
                    sum += x1 - x0 + y1 - y0 + (ss.Vertical.Visible ? 1 : 0);
                }
                gestures.Up(2, 610f, 360f, c * 1000L + 900);
                gestures.Up(1, 450f, 350f, c * 1000L + 920);
                inertia.Start(1200f, -800f);
                while (inertia.Step(0.016f, out float dx, out float dy)) sum += (long)(dx + dy);
            }
            return sum + handler.Events;
        }

        var res = Measure("Bench10_TouchGestures_View_TileMath_10k", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench11_RichText_And_TagOps_LCS()
    {
        var paras = ImmutableArray.CreateBuilder<Paragraph>(80);
        for (int i = 0; i < 80; i++)
        {
            string txt = (i % 7 == 0) ? "Repeated action item line with tag" : $"Paragraph line number {i} with rich content";
            paras.Add(new Paragraph
            {
                Kind = i % 5 == 0 ? ParagraphKind.Bullet : ParagraphKind.Normal,
                TagIds = (i % 2 == 0) ? ImmutableArray.Create(TagDefinition.ToDo, (i % 5) + 1) : ImmutableArray<int>.Empty,
                Checked = i % 4 == 0,
                Runs = ImmutableArray.Create(new TextRun(txt, TextStyle.Default)),
            });
        }
        var doc = new RichText { Paragraphs = paras.MoveToImmutable() };
        var container = new TextContainer(1, 1, 10, 20, 400, doc);
        var editedLines = Enumerable.Range(0, 82)
            .Select(i => i == 10 ? "Inserted new line here" : (i > 10 && (i - 1) % 7 == 0 ? "Repeated action item line with tag" : $"Edited paragraph {i}"))
            .ToArray();

        long Run()
        {
            long sum = 0;
            for (int i = 0; i < 500; i++)
                foreach (var item in TagOps.Extract(container)) sum += item.TagId;
            for (int i = 0; i < 200; i++)
                sum += TagOps.CarryTags(doc, editedLines).Length;
            return sum;
        }

        var res = Measure("Bench11_TagOps_Extract500_CarryLCS200", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench12_BinaryCodecs_InkCodec_And_TextCodec()
    {
        var strokes = BuildMixedPageStrokes(5000, 60);
        var encodedStrokes = strokes.Select(InkCodec.Encode).ToArray();
        var texts = new TextContainer[500];
        var rich = RichText.FromPlain("Heading\nLine one\nLine two\nTodo item");
        for (int i = 0; i < texts.Length; i++) texts[i] = new TextContainer(i + 1, i + 1, 10, i * 20, 300, rich);
        var encodedTexts = texts.Select(TextCodec.Encode).ToArray();

        long Run()
        {
            long sum = 0;
            for (int i = 0; i < strokes.Length; i++)
            {
                var bytes = InkCodec.Encode(strokes[i]);
                sum += bytes.Length;
            }
            for (int i = 0; i < encodedStrokes.Length; i++)
            {
                var dec = InkCodec.Decode(i + 1, i + 1, encodedStrokes[i]);
                sum += dec.PointCount;
            }
            for (int i = 0; i < texts.Length; i++)
            {
                var tb = TextCodec.Encode(texts[i]);
                var td = TextCodec.Decode(i + 1, i + 1, encodedTexts[i]);
                sum += tb.Length + td.Text.Paragraphs.Length;
            }
            return sum;
        }

        var res = Measure("Bench12_BinaryCodecs_5kStrokes_500Texts", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 5000 && res.Sink != 0);
    }

    [Fact]
    public void Bench13_SqliteStorage_SaveLoadQuery()
    {
        var strokes = BuildMixedPageStrokes(3000, 40);
        var rich = new RichText
        {
            Paragraphs = ImmutableArray.Create(
                Paragraph.Plain("Action: finish performance pass").WithTag(TagDefinition.ToDo, true),
                Paragraph.Plain("Details line"))
        };
        var texts = Enumerable.Range(0, 100).Select(i => new TextContainer(100_000 + i, 100_000 + i, 20, i * 30, 300, rich)).ToArray();

        long Run()
        {
            string dbPath = Path.Combine(Path.GetTempPath(), $"nib_perf_{Guid.NewGuid():N}.db");
            try
            {
                using var store = new NoteStore(dbPath);
                var nb = store.CreateNotebook("Perf", 0xFF2B6CB0u);
                var sec = store.CreateSection(nb.Id, null, "Bench", 0xFF43A047u);
                long mainPageId = 0;
                for (int i = 0; i < 100; i++)
                {
                    var p = store.CreatePage(sec.Id, $"Page {i}", new PageLayout());
                    if (i == 0) mainPageId = p.Id;
                }
                store.Save(new PageChangeSet
                {
                    PageId = mainPageId,
                    UpsertStrokes = strokes,
                    UpsertTexts = texts,
                });
                store.MarkOpened(mainPageId);
                var listed = store.ListPages(sec.Id);
                var recent = store.RecentPages(20);
                var tags = store.TagSummary(includeChecked: true);
                var loaded = store.LoadPage(mainPageId);
                return (loaded?.Strokes.Count ?? 0) + (loaded?.Texts.Count ?? 0) + listed.Count + recent.Count + tags.Count;
            }
            finally
            {
                foreach (var ext in new[] { "", "-wal", "-shm" })
                {
                    try { if (File.Exists(dbPath + ext)) File.Delete(dbPath + ext); } catch { }
                }
            }
        }

        var res = Measure("Bench13_SqliteStorage_100p_3kSaveLoad", () => { }, Run, repeats: 2);
        Assert.True(res.Ms < 15000 && res.Sink != 0);
    }

    [Fact]
    public void Bench14_VectorExport_Pdf_PageBreaker_And_Svg()
    {
        var strokes = BuildMixedPageStrokes(1500, 40);
        // Spread vertically across an infinite canvas so PageBreaker finds realistic multi-sheet breaks.
        for (int i = 0; i < strokes.Length; i++)
            strokes[i] = strokes[i].Transformed(Matrix3x2.CreateTranslation((i % 5) * 40f, (i / 10) * 65f));
        var layout = new PageLayout { Mode = PageMode.Infinite, Background = new BackgroundSpec { Kind = BackgroundKind.Grid, Spacing = 24f } };
        var page = new ExportPage("Perf Export", layout, strokes, Array.Empty<TextContainer>());
        var breakerItems = Enumerable.Range(0, 3000).Select(i => (i * 8f, i * 8f + 22f)).ToArray();

        long Run()
        {
            var breaks = PageBreaker.FindBreaks(breakerItems, 0f, 24_000f, 950f);
            using var ms = new MemoryStream(256 * 1024);
            int pages = PdfExporter.Export(new[] { page }, ms, new PdfExportOptions { IncludeBackground = true });
            var sheets = PdfExporter.Paginate(page, new PdfExportOptions { IncludeBackground = true });
            using var sw = new StringWriter(CultureInfo.InvariantCulture);
            SvgExporter.WriteSheet(page, sheets[0], includeBackground: true, text: null, sw, page.Title);
            return breaks.Count + pages + ms.Length + sw.GetStringBuilder().Length;
        }

        var res = Measure("Bench14_VectorExport_PageBreaker_Pdf_Svg", () => Run(), Run, repeats: 2);
        Assert.True(res.Ms < 20000 && res.Sink != 0);
    }

    [Fact]
    public void Bench15_RegionFill_Flood_Trace_Simplify()
    {
        // Closed loops + inner islands on a dense region (200x200..600x600) at 1 px resolution.
        var loops = new List<Stroke>();
        for (int k = 0; k < 12; k++)
        {
            float cx = 180f + (k % 4) * 220f, cy = 180f + (k / 4) * 220f, r = 85f;
            var pts = new InkPoint[72];
            for (int i = 0; i < pts.Length; i++)
            {
                float a = i * (MathF.Tau / (pts.Length - 1));
                pts[i] = new InkPoint(cx + r * MathF.Cos(a), cy + r * MathF.Sin(a), 0.5f, 0, 0, -1, i * 4);
            }
            var (w, d) = PenPreset.DefaultsFor(PenKind.Ballpoint);
            loops.Add(new Stroke(k + 1, k + 1, PenKind.Ballpoint, 0xFF1F1F1Fu, w, d, StrokeFlags.None, pts));
        }

        long Run()
        {
            long sum = 0;
            for (int k = 0; k < loops.Count; k++)
            {
                float cx = 180f + (k % 4) * 220f, cy = 180f + (k / 4) * 220f;
                var win = new RectF(cx - 140f, cy - 140f, cx + 140f, cy + 140f);
                var r = RegionFill.Compute(loops, new Vector2(cx, cy), win, cell: 1f, gap: 4f);
                sum += r.Contours.Length;
            }
            return sum;
        }

        var res = Measure("Bench15_RegionFill_12ClosedLoops", () => Run(), Run, repeats: 3);
        Assert.True(res.Ms < 10000 && res.Sink != 0);
    }
}
