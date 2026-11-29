using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Nib.Core.Device;
using Nib.Core.Ink;
using Xunit;

namespace Nib.Core.Tests;

public sealed class InkPipelineCoverageTests
{
    // ---- InkPoint & PenKindExtensions ----

    [Fact]
    public void InkPoint_and_PenKindExtensions_cover_all_kinds()
    {
        var pt = new InkPoint(1.5f, 2.5f, 0.75f, 10f, -5f, 90f, 42);
        Assert.Contains("1.5", pt.ToString());

        Assert.False(PenKind.Ballpoint.IsMultiplyInk());
        Assert.False(PenKind.Fountain.IsMultiplyInk());
        Assert.False(PenKind.Brush.IsMultiplyInk());
        Assert.False(PenKind.Calligraphy.IsMultiplyInk());
        Assert.True(PenKind.Pencil.IsMultiplyInk());
        Assert.True(PenKind.Highlighter.IsMultiplyInk());
        Assert.True(PenKind.Marker.IsMultiplyInk());
        Assert.True(PenKind.Watercolor.IsMultiplyInk());

        Assert.True(PenKind.Highlighter.IsBackgroundInk());
        Assert.True(PenKind.Watercolor.IsBackgroundInk());
        Assert.False(PenKind.Ballpoint.IsBackgroundInk());
        Assert.False(PenKind.Fountain.IsBackgroundInk());
        Assert.False(PenKind.Pencil.IsBackgroundInk());
        Assert.False(PenKind.Brush.IsBackgroundInk());
        Assert.False(PenKind.Calligraphy.IsBackgroundInk());
        Assert.False(PenKind.Marker.IsBackgroundInk());
    }

    // ---- OneEuroFilter & InkProcessor ----

    [Fact]
    public void OneEuroFilter_guards_nan_default_and_nonpositive_cutoffs()
    {
        var def = default(OneEuroFilter);
        Assert.Equal(10f, def.Filter(10f, 0.01f));
        Assert.Equal(25f, def.Filter(25f, 0.01f)); // default struct passes through instead of freezing

        var f = new OneEuroFilter(minCutoff: -5f, beta: -1f, dCutoff: float.NaN);
        Assert.Equal(10f, f.Filter(10f, 0f));
        Assert.Equal(10f, f.Filter(float.NaN, 0.01f)); // NaN ignored without poisoning
        float next = f.Filter(20f, 0.01f);
        Assert.True(float.IsFinite(next) && next > 10f && next <= 20f);
    }

    [Fact]
    public void InkProcessor_lifecycle_flags_twist_cancel_and_double_end()
    {
        Assert.Equal(StrokeFlags.HasPressure, InkProcessor.BaseFlagsFor(isPen: true, deviceKnownPressureCapable: true, firstPressure: 0.5f));
        Assert.Equal(StrokeFlags.SpeedWidth, InkProcessor.BaseFlagsFor(isPen: true, deviceKnownPressureCapable: false, firstPressure: 0.5f));
        Assert.Equal(StrokeFlags.SpeedWidth, InkProcessor.BaseFlagsFor(isPen: false, deviceKnownPressureCapable: true, firstPressure: 0.8f));

        var p = new InkProcessor();
        Assert.False(p.IsActive);
        Assert.False(p.Add(new RawSample(1, 1, 0.5f, 0, 0, -1, 0)));

        // Begin clamps out-of-range pressure and handles NaN stabilizer.
        p.Begin(new RawSample(0, 0, 2.5f, 0, 0, -1, 1000), stabilizer: float.NaN, StrokeFlags.HasPressure);
        Assert.True(p.IsActive);
        Assert.Equal(1f, p.Last.Pressure);
        Assert.Equal(1, p.Count);
        Assert.Equal(1, p.PointSpan.Length);

        // Out-of-order timestamp and NaN coordinates rejected.
        Assert.False(p.Add(new RawSample(5, 5, 0.5f, 0, 0, -1, 500)));
        Assert.False(p.Add(new RawSample(float.NaN, 5, 0.5f, 0, 0, -1, 2000)));

        // Stationary twist-only change accepted and sets SawTwist / HasTwist.
        Assert.True(p.Add(new RawSample(0, 0, 1f, 0, 0, 45f, 5000)));
        Assert.True(p.SawTwist);
        Assert.True((p.Flags & StrokeFlags.HasTwist) != 0);

        // Pressure variation & tilt detection.
        Assert.True(p.Add(new RawSample(10, 0, 0.4f, 30f, 0f, 45f, 13000)));
        Assert.True(p.SawPressureVariation);
        Assert.True(p.SawTilt);

        // ReplacePoints freezes raw samples.
        p.ReplacePoints(new[] { new InkPoint(0, 0), new InkPoint(50, 0) });
        Assert.True(p.Frozen);
        Assert.False(p.Add(new RawSample(60, 0, 0.5f, 0, 0, -1, 20000)));

        // Cancel clears state completely including Saw* flags and Last.
        p.Cancel();
        Assert.False(p.IsActive);
        Assert.False(p.Frozen);
        Assert.Equal(0, p.Count);
        Assert.False(p.SawPressureVariation);
        Assert.False(p.SawTilt);
        Assert.False(p.SawTwist);
        Assert.Equal(StrokeFlags.None, p.Flags);

        // Regression: End() updates Last and calling End() twice does not append duplicates.
        p.Begin(new RawSample(0, 0, 0.5f, 0, 0, -1, 0), stabilizer: 0.9f, StrokeFlags.HasPressure);
        p.Add(new RawSample(10, 0, 0.5f, 0, 0, -1, 4000));
        p.Add(new RawSample(20, 0, 0.5f, 0, 0, -1, 8000));
        var first = p.End();
        Assert.Equal(first[^1].X, p.Last.X);
        var second = p.End();
        Assert.Equal(first.Length, second.Length);
    }

    // ---- NibModel & SpeedTracker ----

    [Fact]
    public void NibModel_MaxExtent_Response_LerpAngle_and_SpeedTracker()
    {
        // Regression: tilted Highlighter rectangle corner diagonal must fit within MaxExtent.
        NibModel.Compute(PenKind.Highlighter, 14f, new PenDynamics { TiltSensitivity = 1f }, StrokeFlags.HasPressure | StrokeFlags.HasTilt,
            new InkPoint(0, 0, 1f, 88f, 0f), 0f, out var hl);
        float diag = MathF.Sqrt(hl.Rx * hl.Rx + hl.Ry * hl.Ry);
        Assert.True(diag <= NibModel.MaxExtent(PenKind.Highlighter, 14f) + 0.01f, $"diag={diag} > max={NibModel.MaxExtent(PenKind.Highlighter, 14f)}");

        // All pens at zero/small/negative width keep MaxExtent >= actual footprint radius.
        foreach (PenKind k in Enum.GetValues<PenKind>())
        {
            foreach (float w in new[] { -2f, 0f, 0.2f, 4f })
            {
                float max = NibModel.MaxExtent(k, w);
                Assert.True(max > 0f);
                NibModel.Compute(k, MathF.Max(w, 0f), new PenDynamics { TiltSensitivity = 1f }, StrokeFlags.HasPressure | StrokeFlags.HasTilt,
                    new InkPoint(0, 0, 1f, 88f, 0f), 0f, out var fp);
                Assert.True(MathF.Max(fp.Rx, fp.Ry) <= max + 0.01f, $"{k} w={w}: {MathF.Max(fp.Rx, fp.Ry)} > {max}");
            }
        }

        // Response for PressureEnabled=false, HasPressure, SpeedWidth (negative/NaN speed), None.
        var dyn = new PenDynamics { PressureEnabled = false };
        Assert.Equal(1f, NibModel.Response(dyn, StrokeFlags.HasPressure, 0.1f, 10f));
        var dynOn = new PenDynamics { PressureEnabled = true, SpeedSensitivity = 1f };
        Assert.Equal(1f, NibModel.Response(dynOn, StrokeFlags.None, 0.1f, 10f));
        Assert.Equal(1f, NibModel.Response(dynOn, StrokeFlags.SpeedWidth, 0.5f, -5f));
        Assert.Equal(1f, NibModel.Response(dynOn, StrokeFlags.SpeedWidth, 0.5f, float.NaN));
        Assert.InRange(NibModel.Response(dynOn, StrokeFlags.SpeedWidth, 0.5f, 3f), 0.34f, 0.36f);

        // LerpAngle wraps mod PI (shortest symmetric arc).
        float mid = NibModel.LerpAngle(-MathF.PI * 0.45f, MathF.PI * 0.45f, 0.5f);
        Assert.True(MathF.Abs(MathF.Abs(mid) - MathF.PI * 0.5f) < 0.01f);
        Assert.Equal(0.5f, NibModel.LerpAngle(0.5f, 1.5f, -1f), 4);
        Assert.Equal(1.5f, NibModel.LerpAngle(0.5f, 1.5f, 2f), 4);

        // SpeedTracker handles first point, steady motion, dt <= 0, and extreme int timestamp jump.
        var st = new SpeedTracker();
        Assert.Equal(0f, st.Next(new InkPoint(0, 0, timeMs: -10)));
        float s1 = st.Next(new InkPoint(10, 0, timeMs: 0));
        Assert.True(s1 > 0f);
        float s2 = st.Next(new InkPoint(20, 0, timeMs: int.MaxValue));
        Assert.True(float.IsFinite(s2) && s2 >= 0f);
    }

    // ---- PenDynamics & PenPreset ----

    [Fact]
    public void PenDynamics_and_PenPreset_defaults_equality_and_WithKind()
    {
        var a = new PenDynamics { MinWidthRatio = 0.25f };
        var b = new PenDynamics { MinWidthRatio = 0.25f };
        var c = new PenDynamics { MinWidthRatio = 0.5f };
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.False(a.Equals(null));

        // Regression: default new PenPreset() Width matches DefaultsFor(Ballpoint) so WithKind(Fountain) adopts Fountain's default width.
        var def = new PenPreset();
        Assert.Same(def, def.WithKind(PenKind.Ballpoint));
        var fountain = def.WithKind(PenKind.Fountain);
        Assert.Equal(PenPreset.DefaultsFor(PenKind.Fountain).Width, fountain.Width);

        // Custom width is preserved across WithKind.
        var custom = new PenPreset { Width = 5f }.WithKind(PenKind.Pencil);
        Assert.Equal(5f, custom.Width);

        Assert.Equal(5, PenPreset.DefaultFavorites().Length);
        Assert.Equal(PenKind.Highlighter, PenPreset.DefaultHighlighter().Kind);
    }

    // ---- PressureCurve ----

    [Fact]
    public void PressureCurve_validation_nan_subnormal_calibration_and_equality()
    {
        Assert.Throws<ArgumentNullException>(() => new PressureCurve(PressureCurveKind.Custom, null!));
        Assert.Throws<ArgumentException>(() => new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f) }));
        Assert.Throws<ArgumentException>(() => new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (float.NaN, 0.5f), (1f, 1f) }));
        Assert.Throws<ArgumentException>(() => new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (0.5f, 0.5f), (0.5f, 0.8f), (1f, 1f) }));

        // Regression: subnormal dx must not produce NaN LUT entries.
        var tiny = new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (1e-40f, 1f), (1f, 1f) });
        Assert.True(float.IsFinite(tiny.Evaluate(0f)));
        Assert.True(float.IsFinite(tiny.Evaluate(0.5f)));

        Assert.Same(PressureCurve.Soft, PressureCurve.FromKind(PressureCurveKind.Soft));
        Assert.Same(PressureCurve.Firm, PressureCurve.FromKind(PressureCurveKind.Firm));
        Assert.Same(PressureCurve.Linear, PressureCurve.FromKind(PressureCurveKind.Linear));

        // Calibration clamps & NaN sanitization.
        var cal = PressureCurve.Linear.WithCalibration(float.NaN, float.NaN);
        Assert.Equal(0f, cal.InputMin);
        Assert.Equal(1f, cal.InputMax);
        var cal2 = PressureCurve.Linear.WithCalibration(0.99f, 0.1f);
        Assert.Equal(0.95f, cal2.InputMin);
        Assert.Equal(1f, cal2.InputMax);
        Assert.Equal(0f, cal.Evaluate(-1f));
        Assert.Equal(1f, cal.Evaluate(2f));
        Assert.Equal(0f, cal.Evaluate(float.NaN));

        var c1 = new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (0.5f, 0.7f), (1f, 1f) });
        var c2 = new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (0.5f, 0.7f), (1f, 1f) });
        Assert.Equal(c1, c2);
        Assert.Equal(c1.GetHashCode(), c2.GetHashCode());
        Assert.False(c1.Equals(PressureCurve.Linear));
    }

    // ---- Stroke ----

    [Fact]
    public void Stroke_methods_distance_and_90deg_tilt_rotation_regression()
    {
        Assert.Throws<ArgumentException>(() => new Stroke(1, 1, PenKind.Ballpoint, 0, 2, PenDynamics.Default, 0, Array.Empty<InkPoint>()));

        var s = new Stroke(1, 2, PenKind.Pencil, 0x00112233u, 4f, PenDynamics.Default, StrokeFlags.HasTilt | StrokeFlags.HasTwist,
            new[] { new InkPoint(0, 0, 0.5f, tiltX: 90f, tiltY: 0f, twist: 350f), new InkPoint(20, 0, 0.5f, tiltX: 90f, tiltY: 0f, twist: 350f) });
        Assert.Equal(0xFF112233u, s.Color);
        Assert.Contains("Stroke 1", s.ToString());

        var s2 = s.WithColor(0x00FF0000u);
        Assert.Equal(0xFFFF0000u, s2.Color);
        var s3 = s.WithZ(99, newId: 42);
        Assert.Equal(42, s3.Id);
        Assert.Equal(99, s3.Z);
        var s4 = s.WithPoints(new[] { new InkPoint(5, 5) }, newId: 7);
        Assert.Equal(7, s4.Id);
        Assert.Equal(1, s4.PointCount);

        // Regression: RotateTilt at TiltX = +90° must not flip sign to -90° on small rotation!
        var rot = s.Transformed(Matrix3x2.CreateRotation(0.05f));
        Assert.True(rot.Points[0].TiltX > 80f, $"TiltX flipped to {rot.Points[0].TiltX}");
        Assert.InRange(rot.Points[0].Twist, 0f, 360f);

        // DistanceTo: 1-pt, multi-pt, NaN consistency, and huge segment.
        Assert.Equal(-2f, s.DistanceTo(10, 0), 3);
        Assert.Equal(3f, s.DistanceTo(10, 5), 3);
        Assert.Equal(3f, s4.DistanceTo(5, 10), 3);
        Assert.True(float.IsNaN(s.DistanceTo(float.NaN, 0)));
        Assert.True(float.IsNaN(s4.DistanceTo(float.NaN, 0)));

        var huge = new Stroke(9, 1, PenKind.Ballpoint, 0xFF000000u, 2f, PenDynamics.Default, 0,
            new[] { new InkPoint(0, 0), new InkPoint(1e20f, 0) });
        Assert.Equal(4f, huge.DistanceTo(100f, 5f), 2);
    }

    // ---- StrokeGeometryBuilder ----

    [Fact]
    public void StrokeGeometryBuilder_fixes_bowtie_holes_pen_up_drop_and_multiply_end_caps()
    {
        var builder = new StrokeGeometryBuilder();

        // Empty input is a no-op.
        var emptySink = new CoverageSink();
        builder.Build(PenKind.Ballpoint, 0xFF000000, 2f, PenDynamics.Default, StrokeFlags.HasPressure, ReadOnlySpan<InkPoint>.Empty, emptySink);
        Assert.Equal(0, emptySink.FigureCount);

        // Regression 1: Sharply rotating Calligraphy footprints must never produce a negatively-wound bowtie hole.
        var bowtieSink = new CoverageSink();
        var bowtiePts = new[]
        {
            new InkPoint(0, 0, 1f, 0, 0, twist: 130f, 0),
            new InkPoint(1, 0, 1f, 0, 0, twist: 40f, 8),
        };
        builder.Build(PenKind.Calligraphy, 0xFF000000, 10f, PenDynamics.Default, StrokeFlags.HasPressure | StrokeFlags.HasTwist, bowtiePts, bowtieSink);
        Assert.True(bowtieSink.Winding(-2f, -0.2f) > 0, "Bowtie negative winding punched a hole inside footprint B!");
        Assert.True(bowtieSink.Winding(0f, 0f) > 0);
        Assert.True(bowtieSink.Winding(1f, 0f) > 0);

        // Regression 2: Coincident pen-up sample with pressure drop must not erase the penultimate peak width.
        var penUpSink = new CoverageSink();
        var penUpPts = new[]
        {
            new InkPoint(0, 0, 0.5f, timeMs: 0),
            new InkPoint(50, 0, 1.0f, timeMs: 20),
            new InkPoint(50, 0, 0.0f, timeMs: 24),
        };
        builder.Build(PenKind.Ballpoint, 0xFF000000, 10f, new PenDynamics { MinWidthRatio = 0.1f }, StrokeFlags.HasPressure, penUpPts, penUpSink);
        // At x=49, y=4.0 (inside radius 5 at pressure=1.0, outside radius 0.5 at pressure=0.0): must be covered!
        Assert.True(penUpSink.Winding(49f, 4.0f) > 0, "Pen-up decimation collapsed the penultimate full-pressure width!");

        // Regression 3: Multiply run boundary emits closing cap circle on the ending dark run.
        var capSink = new MultiplyRunCapSink();
        var cornerPts = new[]
        {
            new InkPoint(0, 0, 1f, timeMs: 0),
            new InkPoint(50, 0, 1f, timeMs: 10),
            new InkPoint(50, 50, 0.1f, timeMs: 20),
            new InkPoint(100, 50, 0.1f, timeMs: 30),
        };
        builder.Build(PenKind.Pencil, 0xFF000000, 12f, new PenDynamics { MinWidthRatio = 0.5f }, StrokeFlags.HasPressure, cornerPts, capSink);
        Assert.True(capSink.RunCircles.Count >= 2);
        // Run 0 (dark) ends at (50, 50) and must emit its closing cap circle at (50, 50).
        Assert.Contains(capSink.RunCircles[0], c => MathF.Abs(c.cx - 50f) < 0.01f && MathF.Abs(c.cy - 50f) < 0.01f && c.r > 0f);
    }

    private sealed class MultiplyRunCapSink : IStrokeRunSink, IPathSink
    {
        public readonly List<List<(float cx, float cy, float r)>> RunCircles = new();
        private List<(float cx, float cy, float r)>? _cur;

        public IPathSink BeginRun(in StrokeRun run)
        {
            _cur = new List<(float, float, float)>();
            RunCircles.Add(_cur);
            return this;
        }
        public void EndRun() => _cur = null;
        public void AddCircle(float cx, float cy, float r) => _cur?.Add((cx, cy, r));
        public void BeginFigure(float x, float y) { }
        public void LineTo(float x, float y) { }
        public void EndFigure() { }
    }

    // ---- TiltMath ----

    [Fact]
    public void TiltMath_overflow_physical_zero_radians_and_roundtrip()
    {
        // Regression: 32-bit int subtraction overflow in HidUsageToDegrees.
        var bigRange = new HidUsage(0x0D, 0x3D, -1_500_000_000, 1_500_000_000, -90, 90, 0x14, 0);
        Assert.Equal(0f, TiltMath.HidUsageToDegrees(0, bigRange), 2);

        // Regression: PhysicalMin == PhysicalMax == 0 with UnitExponent = -1 (0x0F) must apply exponent.
        var deciDeg = new HidUsage(0x0D, 0x3D, -900, 900, 0, 0, 0x14, 0x0F);
        Assert.Equal(45f, TiltMath.HidUsageToDegrees(450, deciDeg), 2);

        // Radians unit (0x12), exp = -4 (0x0C): 15708 * 1e-4 rad ≈ 90°.
        var radUsage = new HidUsage(0x0D, 0x3D, -15708, 15708, -15708, 15708, 0x12, 0x0C);
        Assert.InRange(TiltMath.HidUsageToDegrees(15708, radUsage), 89.5f, 90.5f);

        // Upright and NaN guards.
        Assert.Equal((0f, 0f), TiltMath.FromAzimuthAltitude(45f, 90f));
        Assert.Equal((0f, 0f), TiltMath.FromAzimuthAltitude(float.NaN, 45f));
        Assert.Equal((0f, 0f), TiltMath.ToLeanAndAzimuth(0f, 0f));
        Assert.Equal((0f, 0f), TiltMath.ToLeanAndAzimuth(float.NaN, 30f));

        // Round-trip FromAzimuthAltitude <-> ToLeanAndAzimuth.
        var (tx, ty) = TiltMath.FromAzimuthAltitude(35f, 40f); // lean = 50°, azimuth = 35°
        var (lean, az) = TiltMath.ToLeanAndAzimuth(tx, ty);
        Assert.InRange(lean, 49.5f, 50.5f);
        Assert.InRange(az, 34.5f, 35.5f);
    }

    // ---- ShapeRecognizer ----

    [Fact]
    public void ShapeRecognizer_SnapEndpoint_and_ToInkPoints_edge_cases()
    {
        Assert.False(ShapeResult.None.IsShape);
        Assert.Empty(ShapeRecognizer.ToInkPoints(ShapeResult.None, ReadOnlySpan<InkPoint>.Empty));

        // SnapEndpoint: disabled, tiny, near 45° multiples, and huge 1e20f regression (no NaN!).
        var a = Vector2.Zero;
        Assert.Equal(new Vector2(100, 5), ShapeRecognizer.SnapEndpoint(a, new Vector2(100, 5), enabled: false));
        var snappedH = ShapeRecognizer.SnapEndpoint(a, new Vector2(100, 5), enabled: true);
        Assert.Equal(0f, snappedH.Y);
        var snappedHuge = ShapeRecognizer.SnapEndpoint(a, new Vector2(1e20f, 0f), enabled: true);
        Assert.True(float.IsFinite(snappedHuge.X) && float.IsFinite(snappedHuge.Y));
        Assert.Equal(0f, snappedHuge.Y);

        // ToInkPoints with spacing <= 0 or NaN must not hang/OOM.
        var line = new ShapeResult(ShapeKind.Line, new[] { new Vector2(0, 0), new Vector2(100, 0) }, Closed: false);
        var pts0 = ShapeRecognizer.ToInkPoints(line, ReadOnlySpan<InkPoint>.Empty, spacing: 0f);
        Assert.True(pts0.Length is >= 2 and < 1000);
        var ptsNan = ShapeRecognizer.ToInkPoints(line, ReadOnlySpan<InkPoint>.Empty, spacing: float.NaN);
        Assert.True(ptsNan.Length is >= 2 and < 1000);
    }
}
