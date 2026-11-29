using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

public class WetStrokeTests
{
    private sealed class BoundsAndGeometrySink : IStrokeRunSink, IPathSink
    {
        public readonly List<StrokeRun> Runs = new();
        public readonly List<List<(float X, float Y)>> Polygons = new();
        public readonly List<(float Cx, float Cy, float R)> Circles = new();
        private List<(float X, float Y)>? _cur;
        private float _minX = float.PositiveInfinity, _minY = float.PositiveInfinity;
        private float _maxX = float.NegativeInfinity, _maxY = float.NegativeInfinity;

        public RectF Bounds => new(_minX, _minY, _maxX, _maxY);

        public IPathSink BeginRun(in StrokeRun run)
        {
            Runs.Add(run);
            return this;
        }

        public void EndRun() { }

        public void BeginFigure(float x, float y)
        {
            Extend(x, y, 0f);
            _cur = new List<(float X, float Y)> { (x, y) };
        }

        public void LineTo(float x, float y)
        {
            Extend(x, y, 0f);
            _cur!.Add((x, y));
        }

        public void EndFigure()
        {
            Polygons.Add(_cur!);
            _cur = null;
        }

        public void AddCircle(float cx, float cy, float r)
        {
            Extend(cx, cy, MathF.Abs(r));
            Circles.Add((cx, cy, r));
        }

        private void Extend(float x, float y, float r)
        {
            if (x - r < _minX) _minX = x - r;
            if (y - r < _minY) _minY = y - r;
            if (x + r > _maxX) _maxX = x + r;
            if (y + r > _maxY) _maxY = y + r;
        }
    }

    private sealed class NullPathSink : IStrokeRunSink, IPathSink
    {
        public int RunCount { get; private set; }
        public IPathSink BeginRun(in StrokeRun run) { RunCount++; return this; }
        public void EndRun() { }
        public void BeginFigure(float x, float y) { }
        public void LineTo(float x, float y) { }
        public void EndFigure() { }
        public void AddCircle(float cx, float cy, float r) { }
    }

    private static InkPoint[] MakeStrokePoints(int count, bool includeTiltAndTwist)
    {
        var pts = new InkPoint[count];
        for (int i = 0; i < count; i++)
        {
            float t = i / 12f;
            float speedScale = 0.8f + 1.4f * (0.5f + 0.5f * MathF.Sin(i * 0.14f));
            float x = 20f + i * 2.2f * speedScale;
            float y = 60f + MathF.Sin(t * 0.9f) * 18f;
            float pressure = 0.15f + 0.8f * (0.5f + 0.5f * MathF.Cos(i * 0.11f));
            float tiltX = includeTiltAndTwist ? 25f + 35f * MathF.Sin(i * 0.08f) : 0f;
            float tiltY = includeTiltAndTwist ? 15f + 25f * MathF.Cos(i * 0.07f) : 0f;
            float twist = includeTiltAndTwist ? (i * 4.5f) % 360f : -1f;
            pts[i] = new InkPoint(x, y, pressure, tiltX, tiltY, twist, i * 8);
        }
        return pts;
    }

    [Fact]
    public void IncrementalSpeedWidthAndPressureTiltMatchCommittedBuilderAcrossAllNibs()
    {
        var fullBuilder = new StrokeGeometryBuilder();
        var wetBuilder = new WetStrokeGeometryBuilder();
        var flagModes = new[]
        {
            StrokeFlags.SpeedWidth,
            StrokeFlags.HasPressure | StrokeFlags.HasTilt | StrokeFlags.HasTwist,
        };

        foreach (PenKind kind in Enum.GetValues<PenKind>())
        foreach (var flags in flagModes)
        {
            var (width, dyn) = PenPreset.DefaultsFor(kind);
            var pts = MakeStrokePoints(120, includeTiltAndTwist: (flags & StrokeFlags.HasTilt) != 0);

            var fullSink = new BoundsAndGeometrySink();
            fullBuilder.Build(kind, 0xFF1E3A5F, width, dyn, flags, pts, fullSink);

            var wetCombinedSink = new BoundsAndGeometrySink();
            wetBuilder.Begin(kind, 0xFF1E3A5F, width, dyn, flags);

            // Feed in varying 1-3 point frames just like 133-240 Hz digitizer batches.
            int cursor = 1;
            int stepPattern = 0;
            while (cursor <= pts.Length)
            {
                wetBuilder.Advance(flags, pts.AsSpan(0, cursor));
                wetBuilder.BakeAll(wetCombinedSink);
                int chunk = (stepPattern++ % 3) + 1;
                if (cursor == pts.Length) break;
                cursor = Math.Min(pts.Length, cursor + chunk);
            }
            wetBuilder.EmitLiveTail(ReadOnlySpan<Vector2>.Empty, wetCombinedSink);

            // Verify SpeedTracker and decimation did not deviate (tip speed/width matches continuous run).
            var lastSpeed = new SpeedTracker();
            float expectedSpeed = 0f;
            bool needSpeed = dyn.PressureEnabled && (flags & StrokeFlags.HasPressure) == 0 && (flags & StrokeFlags.SpeedWidth) != 0;
            for (int i = 0; i < pts.Length; i++) expectedSpeed = needSpeed ? lastSpeed.Next(in pts[i]) : 0f;
            NibModel.Compute(kind, width, dyn, flags, in pts[^1], expectedSpeed, out var expectedLastFp);

            Assert.Equal(expectedLastFp.Rx, wetBuilder.TipFootprint.Rx, 4);
            Assert.Equal(expectedLastFp.Ry, wetBuilder.TipFootprint.Ry, 4);
            Assert.Equal(expectedLastFp.Strength, wetBuilder.TipFootprint.Strength, 4);

            // Verify combined wet bounds match committed bounds within 1e-3 page units.
            Assert.False(fullSink.Bounds.IsEmpty);
            Assert.Equal(fullSink.Bounds.Left, wetCombinedSink.Bounds.Left, 3);
            Assert.Equal(fullSink.Bounds.Top, wetCombinedSink.Bounds.Top, 3);
            Assert.Equal(fullSink.Bounds.Right, wetCombinedSink.Bounds.Right, 3);
            Assert.Equal(fullSink.Bounds.Bottom, wetCombinedSink.Bounds.Bottom, 3);

            // Every polygon figure emitted must have strictly positive shoelace area for valid non-zero union.
            foreach (var poly in wetCombinedSink.Polygons)
            {
                double area = CoverageSink.SignedArea(poly);
                Assert.True(area > 0, $"{kind} {flags}: polygon had non-positive signed area {area}");
            }

            // Kept vertices match decimated non-dense stroke identically.
            Assert.True(wetBuilder.KeptCount >= 2);
            var (k0x, k0y, _) = wetBuilder.GetKept(0);
            Assert.Equal(pts[0].X, k0x, 4);
            Assert.Equal(pts[0].Y, k0y, 4);
        }
    }

    [Fact]
    public void DarkModeTranslucentSinglePassAndChunkingMatchCommittedGeometry()
    {
        var fullBuilder = new StrokeGeometryBuilder();
        var wetBuilder = new WetStrokeGeometryBuilder();
        var (width, dyn) = PenPreset.DefaultsFor(PenKind.Highlighter);
        const StrokeFlags flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt;

        // 1. Standard stroke (<= 256 kept points): single EmitLiveTail with BakedSegments == 0.
        var ptsShort = MakeStrokePoints(180, includeTiltAndTwist: true);
        var fullShortSink = new BoundsAndGeometrySink();
        fullBuilder.Build(PenKind.Highlighter, 0xFFFFE135, width, dyn, flags, ptsShort, fullShortSink);

        var wetShortSink = new BoundsAndGeometrySink();
        wetBuilder.Begin(PenKind.Highlighter, 0xFFFFE135, width, dyn, flags);
        wetBuilder.Advance(flags, ptsShort);
        Assert.Equal(0, wetBuilder.BakedSegments);
        wetBuilder.EmitLiveTail(ReadOnlySpan<Vector2>.Empty, wetShortSink);

        Assert.Equal(fullShortSink.Runs.Count, wetShortSink.Runs.Count);
        for (int i = 0; i < fullShortSink.Runs.Count; i++)
            Assert.Equal(fullShortSink.Runs[i].Strength, wetShortSink.Runs[i].Strength);

        Assert.Equal(fullShortSink.Bounds.Left, wetShortSink.Bounds.Left, 3);
        Assert.Equal(fullShortSink.Bounds.Top, wetShortSink.Bounds.Top, 3);
        Assert.Equal(fullShortSink.Bounds.Right, wetShortSink.Bounds.Right, 3);
        Assert.Equal(fullShortSink.Bounds.Bottom, wetShortSink.Bounds.Bottom, 3);

        // 2. Marathon 500-point stroke: chunked baking via BakeChunk(192) + final EmitLiveTail.
        var ptsLong = MakeStrokePoints(500, includeTiltAndTwist: true);
        var fullLongSink = new BoundsAndGeometrySink();
        fullBuilder.Build(PenKind.Pencil, 0xFF3A3A3A, 1.6f, PenPreset.DefaultsFor(PenKind.Pencil).Dynamics, flags, ptsLong, fullLongSink);

        var wetLongSink = new BoundsAndGeometrySink();
        wetBuilder.Begin(PenKind.Pencil, 0xFF3A3A3A, 1.6f, PenPreset.DefaultsFor(PenKind.Pencil).Dynamics, flags);
        int bakes = 0;
        for (int end = 1; end <= ptsLong.Length; end++)
        {
            wetBuilder.Advance(flags, ptsLong.AsSpan(0, end));
            if (wetBuilder.UnbakedSegments > 256)
            {
                Assert.True(wetBuilder.BakeChunk(192, wetLongSink));
                bakes++;
            }
        }
        Assert.Equal(2, bakes);
        Assert.Equal(384, wetBuilder.BakedSegments);
        wetBuilder.EmitLiveTail(ReadOnlySpan<Vector2>.Empty, wetLongSink);

        Assert.Equal(fullLongSink.Bounds.Left, wetLongSink.Bounds.Left, 3);
        Assert.Equal(fullLongSink.Bounds.Top, wetLongSink.Bounds.Top, 3);
        Assert.Equal(fullLongSink.Bounds.Right, wetLongSink.Bounds.Right, 3);
        Assert.Equal(fullLongSink.Bounds.Bottom, wetLongSink.Bounds.Bottom, 3);
        foreach (var poly in wetLongSink.Polygons)
            Assert.True(CoverageSink.SignedArea(poly) > 0);
    }

    [Fact]
    public void PredictedTailUsesExactNibShapeTiltAndStrength()
    {
        var wetBuilder = new WetStrokeGeometryBuilder();
        var (calligW, calligDyn) = PenPreset.DefaultsFor(PenKind.Calligraphy);
        const StrokeFlags flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt;

        // Calligraphy/Highlighter should emit Rect footprints + swept quad (4-vertex polygons) along predicted points, not circles.
        var basePts = new[]
        {
            new InkPoint(10f, 10f, 0.8f, 35f, 10f, 0f, 0),
            new InkPoint(20f, 12f, 0.8f, 35f, 10f, 0f, 8),
        };
        wetBuilder.Begin(PenKind.Calligraphy, 0xFF000000, calligW, calligDyn, flags);
        wetBuilder.Advance(flags, basePts);
        var calligSink = new BoundsAndGeometrySink();
        wetBuilder.EmitLiveTail(new[] { new Vector2(30f, 14f), new Vector2(40f, 16f) }, calligSink);

        Assert.Empty(calligSink.Circles);
        Assert.True(calligSink.Polygons.Count >= 3);
        Assert.All(calligSink.Polygons, p => Assert.Equal(4, p.Count));
        Assert.True(calligSink.Bounds.Right > 40f);

        // Tilted Pencil should reflect real TipFootprint broadening and quantized opacity strength (not hardcoded 0.6f / 0.5*width).
        // Tilt along +Y (tiltX=0, tiltY=78) puts the broad shading axis perpendicular to a horizontal (+X) stroke.
        var (pencilW, pencilDyn) = PenPreset.DefaultsFor(PenKind.Pencil);
        var pencilPts = new[]
        {
            new InkPoint(10f, 50f, 0.3f, 0f, 78f, -1f, 0),
            new InkPoint(20f, 50f, 0.3f, 0f, 78f, -1f, 8),
        };
        wetBuilder.Begin(PenKind.Pencil, 0xFF3A3A3A, pencilW, pencilDyn, flags);
        wetBuilder.Advance(flags, pencilPts);
        var pencilSink = new BoundsAndGeometrySink();
        wetBuilder.EmitLiveTail(new[] { new Vector2(30f, 50f), new Vector2(40f, 50f) }, pencilSink);

        float expectedStrength = StrokeGeometryBuilder.Quantize(wetBuilder.TipFootprint.Strength);
        Assert.Single(pencilSink.Runs);
        Assert.Equal(expectedStrength, pencilSink.Runs[0].Strength);
        Assert.NotEqual(0.6f, expectedStrength, 2);
        Assert.True(pencilSink.Bounds.Height > pencilW * 6f, $"expected tilted pencil shading height > 6x width, got {pencilSink.Bounds.Height}");
    }

    [Fact]
    public void FilterPredictedPointsBlocksCornersStopsRestAndOutliers()
    {
        var dst = new List<Vector2>();

        // 1. Single-point stroke: no motion vector -> empty prediction.
        WetStrokeGeometryBuilder.FilterPredictedPoints(
            new[] { new InkPoint(10, 10) },
            new[] { new Vector2(15, 10) },
            64f,
            dst);
        Assert.Empty(dst);

        // 2. Stationary / resting pen (micro-jitter < 0.25 units): empty prediction.
        WetStrokeGeometryBuilder.FilterPredictedPoints(
            new[] { new InkPoint(10f, 10f), new InkPoint(10.05f, 10.02f), new InkPoint(10.08f, 10.03f) },
            new[] { new Vector2(15f, 10f) },
            64f,
            dst);
        Assert.Empty(dst);

        // 3. Fast straight stroke (+X direction): keeps aligned forward prediction.
        var movingPts = new[]
        {
            new InkPoint(0f, 0f, 0.5f, 0, 0, -1, 0),
            new InkPoint(10f, 0f, 0.5f, 0, 0, -1, 8),
            new InkPoint(20f, 0f, 0.5f, 0, 0, -1, 16),
        };
        WetStrokeGeometryBuilder.FilterPredictedPoints(
            movingPts,
            new[] { new Vector2(28f, 1f), new Vector2(36f, 2f) },
            64f,
            dst);
        Assert.Equal(2, dst.Count);

        // 4. Reverse / sharp >70 deg overshoot hook truncates cleanly.
        WetStrokeGeometryBuilder.FilterPredictedPoints(
            movingPts,
            new[] { new Vector2(28f, 1f), new Vector2(28f, 25f), new Vector2(10f, 30f) },
            64f,
            dst);
        Assert.Single(dst);
        Assert.Equal(new Vector2(28f, 1f), dst[0]);

        // 5. Extreme outlier clamped to maxReachPageUnits.
        WetStrokeGeometryBuilder.FilterPredictedPoints(
            movingPts,
            new[] { new Vector2(200f, 0f) },
            40f,
            dst);
        Assert.Single(dst);
        Assert.Equal(60f, dst[0].X, 3);
        Assert.Equal(0f, dst[0].Y, 3);

        // 6. NaN / Infinity safely ignored without throwing.
        WetStrokeGeometryBuilder.FilterPredictedPoints(
            movingPts,
            new[] { new Vector2(float.NaN, 0f), new Vector2(30f, 0f) },
            64f,
            dst);
        Assert.Empty(dst);
    }

    [Fact]
    public void IncrementalWetPipelineRemainsFastOverTwoThousandPoints()
    {
        var pts = MakeStrokePoints(2000, includeTiltAndTwist: true);
        var wetBuilder = new WetStrokeGeometryBuilder();
        var (width, dyn) = PenPreset.DefaultsFor(PenKind.Fountain);
        const StrokeFlags flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt;
        var bakeSink = new NullPathSink();
        var liveSink = new NullPathSink();
        var predicted = new[] { new Vector2(0f, 0f), new Vector2(2f, 1f), new Vector2(4f, 2f) };

        // Warmup JIT
        wetBuilder.Begin(PenKind.Fountain, 0xFF14213D, width, dyn, flags);
        wetBuilder.Advance(flags, pts.AsSpan(0, 10));
        wetBuilder.BakeAll(bakeSink);
        wetBuilder.EmitLiveTail(predicted, liveSink);

        var sw = Stopwatch.StartNew();
        wetBuilder.Begin(PenKind.Fountain, 0xFF14213D, width, dyn, flags);
        for (int end = 2; end <= pts.Length; end += 2)
        {
            wetBuilder.Advance(flags, pts.AsSpan(0, end));
            wetBuilder.BakeAll(bakeSink);
            predicted[0] = new Vector2(pts[end - 1].X + 3f, pts[end - 1].Y);
            predicted[1] = new Vector2(pts[end - 1].X + 6f, pts[end - 1].Y);
            predicted[2] = new Vector2(pts[end - 1].X + 9f, pts[end - 1].Y);
            wetBuilder.EmitLiveTail(predicted, liveSink);
        }
        sw.Stop();

        Assert.True(sw.Elapsed.TotalMilliseconds < 150, $"1000 incremental wet frames took {sw.Elapsed.TotalMilliseconds:0.0} ms");
    }
}
