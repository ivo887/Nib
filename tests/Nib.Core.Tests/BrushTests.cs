using System;
using System.Linq;
using Nib.Core.Ink;
using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

public class BrushTests
{
    private static readonly PenKind[] NewKinds = { PenKind.Brush, PenKind.Calligraphy, PenKind.Marker, PenKind.Watercolor };

    private static Footprint Foot(PenKind kind, float pressure = 0.7f, float tiltX = 0, float tiltY = 0, float twist = -1)
    {
        var (width, dyn) = PenPreset.DefaultsFor(kind);
        var flags = StrokeFlags.HasPressure | (tiltX != 0 || tiltY != 0 ? StrokeFlags.HasTilt : 0) | (twist >= 0 ? StrokeFlags.HasTwist : 0);
        NibModel.Compute(kind, width, dyn, flags, new InkPoint(0, 0, pressure, tiltX, tiltY, twist), 0f, out var f);
        return f;
    }

    [Fact]
    public void EveryNewNibHasADefaultWidthAndFeel()
    {
        foreach (var k in NewKinds)
        {
            var (w, d) = PenPreset.DefaultsFor(k);
            Assert.True(w > 1f);
            Assert.True(d.TiltSensitivity > 0.5f);
        }
    }

    [Fact]
    public void LeaningWidensTheBrushAlongTheLean()
    {
        var upright = Foot(PenKind.Brush, tiltX: 0, tiltY: 0);
        var leaning = Foot(PenKind.Brush, tiltX: 55, tiltY: 0);
        Assert.Equal(FootprintShape.Circle, upright.Shape);
        Assert.Equal(FootprintShape.Ellipse, leaning.Shape);
        Assert.True(leaning.Rx > upright.Rx * 1.8f, "a leaning brush lays its bristles flat");
        Assert.True(leaning.Ry < upright.Ry);
    }

    [Fact]
    public void BrushWidthFollowsPressure()
    {
        Assert.True(Foot(PenKind.Brush, pressure: 1f).Rx > Foot(PenKind.Brush, pressure: 0.1f).Rx * 3f);
    }

    [Fact]
    public void LeaningDirectionSetsTheFootprintAngle()
    {
        var right = Foot(PenKind.Brush, tiltX: 50, tiltY: 0);
        var down = Foot(PenKind.Brush, tiltX: 0, tiltY: 50);
        Assert.NotEqual(right.Angle, down.Angle, 2);
    }

    [Fact]
    public void CalligraphyIsACrispFlatChiselThatTurnsWithTiltAndTwist()
    {
        var flat = Foot(PenKind.Calligraphy);
        Assert.Equal(FootprintShape.Rect, flat.Shape);
        Assert.True(flat.Ry < flat.Rx * 0.2f);
        Assert.Equal(1f, flat.Strength);

        Assert.NotEqual(flat.Angle, Foot(PenKind.Calligraphy, tiltX: 50).Angle, 2);
        Assert.NotEqual(flat.Angle, Foot(PenKind.Calligraphy, twist: 90).Angle, 2);
    }

    [Fact]
    public void MarkerAndWatercolorAreTranslucentAndLeaningBroadensThem()
    {
        foreach (var k in new[] { PenKind.Marker, PenKind.Watercolor })
        {
            Assert.True(k.IsMultiplyInk());
            var upright = Foot(k);
            var leaning = Foot(k, tiltX: 55);
            Assert.InRange(upright.Strength, 0.05f, 0.95f);
            Assert.True(leaning.Rx > upright.Rx);
        }
        Assert.True(Foot(PenKind.Watercolor, tiltX: 55).Strength < Foot(PenKind.Watercolor).Strength, "a leaning wash is thinner");
    }

    [Fact]
    public void WatercolorPressureLoadsPigment()
    {
        Assert.True(Foot(PenKind.Watercolor, pressure: 1f).Strength > Foot(PenKind.Watercolor, pressure: 0.1f).Strength + 0.2f);
    }

    [Fact]
    public void WashesAndHighlightersGoUnderTheInk()
    {
        Assert.True(PenKind.Highlighter.IsBackgroundInk());
        Assert.True(PenKind.Watercolor.IsBackgroundInk());
        Assert.False(PenKind.Marker.IsBackgroundInk());
        Assert.False(PenKind.Brush.IsBackgroundInk());
    }

    [Fact]
    public void FootprintsNeverExceedTheDeclaredExtent()
    {
        foreach (var k in NewKinds)
        {
            var (width, _) = PenPreset.DefaultsFor(k);
            float max = NibModel.MaxExtent(k, width);
            foreach (var tilt in new[] { 0f, 30f, 60f, 85f })
            {
                var f = Foot(k, pressure: 1f, tiltX: tilt, tiltY: tilt / 2);
                Assert.True(MathF.Max(f.Rx, f.Ry) <= max + 0.01f, $"{k} at tilt {tilt}: {MathF.Max(f.Rx, f.Ry)} > {max}");
            }
        }
    }

    [Fact]
    public void EveryNewNibBuildsGeometryAtEveryTilt()
    {
        var builder = new StrokeGeometryBuilder();
        foreach (var k in NewKinds)
        foreach (var tilt in new[] { 0f, 40f, 80f })
        {
            var (width, dyn) = PenPreset.DefaultsFor(k);
            var pts = Enumerable.Range(0, 60).Select(i => new InkPoint(10 + i * 2.5f, 50 + MathF.Sin(i / 6f) * 12f, 0.2f + 0.8f * (i % 20) / 20f, tilt, tilt / 3, -1, i * 8)).ToArray();
            var sink = new CoverageSink();
            builder.Build(k, 0xFF224488, width, dyn, StrokeFlags.HasPressure | StrokeFlags.HasTilt, pts, sink);
            Assert.True(sink.FigureCount > 0, $"{k} tilt {tilt}");
            Assert.True(sink.Winding(pts[30].X, pts[30].Y) > 0, $"{k} covers its own path at tilt {tilt}");
            if (k.IsMultiplyInk()) Assert.All(sink.RunInfo, r => Assert.True(r.Multiply));
        }
    }

    [Fact]
    public void NibKindsSurviveTheStrokeCodec()
    {
        foreach (var k in NewKinds)
        {
            var (width, dyn) = PenPreset.DefaultsFor(k);
            var pts = new[] { new InkPoint(1, 2, 0.5f, 10, 20, 30, 0), new InkPoint(5, 6, 0.7f, 12, 18, 31, 16) };
            var stroke = new Stroke(1, 1, k, 0xFF112233, width, dyn, StrokeFlags.HasPressure | StrokeFlags.HasTilt, pts);
            var bytes = Nib.Core.Serialization.InkCodec.Encode(stroke);
            var back = Nib.Core.Serialization.InkCodec.Decode(1, 1, bytes);
            Assert.Equal(k, back.Kind);
        }
    }

    [Fact]
    public void TiltFilterHonoursOnOffDeadZoneAndFlipping()
    {
        Assert.Equal((0f, 0f), new TiltSettings { Enabled = false }.Apply(40, 20));

        var t = new TiltSettings { DeadZoneDeg = 6 };
        Assert.Equal((0f, 0f), t.Apply(3, 2));                    // inside the dead zone: upright
        var (x, y) = t.Apply(45, 0);
        Assert.InRange(x, 40f, 45f);                              // still close to the real lean once outside it
        var (fx, _) = new TiltSettings { DeadZoneDeg = 0, InvertX = true }.Apply(30, 10);
        Assert.Equal(-30f, fx, 3);
        var (_, fy) = new TiltSettings { DeadZoneDeg = 0, InvertY = true }.Apply(30, 10);
        Assert.Equal(-10f, fy, 3);
        var (mx, _) = new TiltSettings { DeadZoneDeg = 10 }.Apply(90, 0);
        Assert.Equal(90f, mx, 2);                                 // full range stays reachable
    }

    [Fact]
    public void TiltFilterSanitizesNanCentidegreesAndDiagonalOverflow()
    {
        var t = new TiltSettings { DeadZoneDeg = 4 };
        Assert.Equal((0f, 0f), t.Apply(float.NaN, 20f));
        Assert.Equal((0f, 0f), t.Apply(float.PositiveInfinity, 0f));

        // Raw centidegrees (±9000) get rescaled into degrees cleanly.
        var (cx, cy) = t.Apply(4500f, -3000f);
        Assert.InRange(cx, 35f, 50f);
        Assert.InRange(cy, -35f, -20f);

        // Diagonal leans must never exceed ±90° (previously 87° + -53° overflowed to 90.7°).
        var (dx, dy) = t.Apply(87f, -53f);
        Assert.InRange(dx, -90f, 90f);
        Assert.InRange(dy, -90f, 90f);
    }

    [Fact]
    public void FountainPenBroadensWithTiltEvenAtRightHandedGrip()
    {
        // Natural right-handed grip (+45° azimuth -> +135° ≡ -45° base angle): tilting must still visibly broaden the nib.
        var upright = Foot(PenKind.Fountain, pressure: 0.6f, tiltX: 0, tiltY: 0);
        var tilted = Foot(PenKind.Fountain, pressure: 0.6f, tiltX: 50, tiltY: 50);
        Assert.True(tilted.Rx > upright.Rx * 1.8f, $"expected tilted Fountain Rx ({tilted.Rx}) > 1.8x upright ({upright.Rx})");
        Assert.True(tilted.Rx <= NibModel.MaxExtent(PenKind.Fountain, PenPreset.DefaultsFor(PenKind.Fountain).Width) + 0.01f);

        // Even when MPP axial tip pressure drops sharply at steep lean (0.45 upright -> 0.15 tilted), tilted Fountain & Pencil must stay noticeably wider.
        var fountainUpright = Foot(PenKind.Fountain, pressure: 0.45f, tiltX: 0, tiltY: 0);
        var fountainFlat = Foot(PenKind.Fountain, pressure: 0.15f, tiltX: 60, tiltY: 0);
        Assert.True(fountainFlat.Rx > fountainUpright.Rx * 1.5f, $"fountain flat ({fountainFlat.Rx}) should stay much wider than upright ({fountainUpright.Rx})");

        var pencilUpright = Foot(PenKind.Pencil, pressure: 0.45f, tiltX: 0, tiltY: 0);
        var pencilFlat = Foot(PenKind.Pencil, pressure: 0.15f, tiltX: 60, tiltY: 0);
        Assert.True(pencilFlat.Rx > pencilUpright.Rx * 3.0f, $"pencil shading ({pencilFlat.Rx}) should be >3x wider than upright ({pencilUpright.Rx})");

        // Real-world MPP 2.0 pen regression: Fountain at 31% sensitivity, natural upright (30°, P=0.85) vs flat lean (85°, P=0.03 axial drop).
        var lowSens = new PenDynamics { MinWidthRatio = 0.2f, TiltSensitivity = 0.31f };
        NibModel.Compute(PenKind.Fountain, 5f, lowSens, StrokeFlags.HasPressure | StrokeFlags.HasTilt, new InkPoint(0, 0, 0.85f, 28f, 12f), 0f, out var mppUpright);
        NibModel.Compute(PenKind.Fountain, 5f, lowSens, StrokeFlags.HasPressure | StrokeFlags.HasTilt, new InkPoint(0, 0, 0.03f, 1f, 85f), 0f, out var mppFlat);
        Assert.True(mppFlat.Rx > mppUpright.Rx * 2.2f, $"MPP flat Fountain Rx ({mppFlat.Rx:0.00}) must be unmistakably wider than upright ({mppUpright.Rx:0.00}) even when axial pressure drops to 0.03");
        Assert.True(mppFlat.Rx <= NibModel.MaxExtent(PenKind.Fountain, 5f) + 0.01f);

        // Side-shading orientation regression: leaning right (TX=85°, TY=0°) aligns the nib's broad axis horizontally (Angle ≈ 0)
        // so natural up-and-down shading scribbles sweep the full broad width instead of a razor-thin hairline.
        var fullSens = new PenDynamics { MinWidthRatio = 0.2f, TiltSensitivity = 1f };
        NibModel.Compute(PenKind.Fountain, 2.6f, fullSens, StrokeFlags.HasPressure | StrokeFlags.HasTilt, new InkPoint(0, 0, 0.08f, 8f, -31f), 0f, out var naturalUpright);
        NibModel.Compute(PenKind.Fountain, 2.6f, fullSens, StrokeFlags.HasPressure | StrokeFlags.HasTilt, new InkPoint(0, 0, 0.01f, 85f, 0f), 0f, out var sideShade);
        Assert.True(sideShade.Rx > naturalUpright.Rx * 4.0f, $"85° side-shading ({sideShade.Rx:0.00}) should be >4x wider than natural 32° upright writing ({naturalUpright.Rx:0.00})");
        Assert.InRange(MathF.Abs(sideShade.Angle), 0f, 0.15f);
    }

    [Fact]
    public void TiltTransitionIsSmoothAndContinuousAcrossFullRange()
    {
        float[] angles = { 0f, 10f, 20f, 30f, 40f, 50f, 60f, 70f, 80f, 88f };
        foreach (var kind in new[] { PenKind.Fountain, PenKind.Pencil, PenKind.Brush, PenKind.Calligraphy, PenKind.Marker, PenKind.Watercolor })
        {
            var (width, dyn) = PenPreset.DefaultsFor(kind);
            var radii = angles.Select(a =>
            {
                var flags = StrokeFlags.HasPressure | (a > 0f ? StrokeFlags.HasTilt : 0);
                NibModel.Compute(kind, width, dyn, flags, new InkPoint(0, 0, 0.5f, a, 0f), 0f, out var f);
                return f.Rx;
            }).ToArray();

            float totalGain = radii[^1] - radii[0];
            Assert.True(totalGain > radii[0] * 2.0f, $"{kind}: full tilt should produce a prominent width increase");
            for (int i = 1; i < radii.Length; i++)
            {
                float step = radii[i] - radii[i - 1];
                Assert.True(step > 0f, $"{kind}: tilt width stalled between {angles[i - 1]}° ({radii[i - 1]:0.00}) and {angles[i]}° ({radii[i]:0.00})");
                // No single 10° step should hog >30% of the total range (prevents an abrupt on/off cliff).
                Assert.True(step < totalGain * 0.30f, $"{kind}: abrupt jump between {angles[i - 1]}° and {angles[i]}° ({step / totalGain:P0} of total range)");
            }
        }

        // Fine Fountain pen (W=0.9, TS=0.49): smooth, clearly visible expansion all the way through 30° -> 88° in both axes.
        var fineDyn = new PenDynamics { MinWidthRatio = 0.09f, TiltSensitivity = 0.49f };
        var fineFootprints = new[] { 30f, 50f, 70f, 88f }.Select(a =>
        {
            NibModel.Compute(PenKind.Fountain, 0.9f, fineDyn, StrokeFlags.HasPressure | StrokeFlags.HasTilt, new InkPoint(0, 0, 0.5f, a, 0f), 0f, out var f);
            return f;
        }).ToArray();
        Assert.True(fineFootprints[3].Rx > fineFootprints[0].Rx * 3.5f, $"Fine Fountain 88° Rx ({fineFootprints[3].Rx:0.00}) should be >3.5x wider than 30° ({fineFootprints[0].Rx:0.00})");
        Assert.True(fineFootprints[3].Rx > fineFootprints[2].Rx * 1.25f, $"Fine Fountain should still visibly broaden from 70° ({fineFootprints[2].Rx:0.00}) to 88° ({fineFootprints[3].Rx:0.00})");
        Assert.True(fineFootprints[3].Ry > fineFootprints[0].Ry * 2.5f, $"Fine Fountain 88° Ry ({fineFootprints[3].Ry:0.00}) should broaden visibly (>2.5x) even along horizontal drags ({fineFootprints[0].Ry:0.00})");
    }

    [Fact]
    public void TiltMathConvertsHidUsagesAndAzimuthAltitude()
    {
        var centiDeg = new Nib.Core.Device.HidUsage(0x0D, 0x3D, -9000, 9000, -9000, 9000, 0x14, 0x0E);
        Assert.Equal(45f, TiltMath.HidUsageToDegrees(4500, centiDeg), 2);
        Assert.Equal(-60f, TiltMath.HidUsageToDegrees(-6000, centiDeg), 2);

        // Azimuth 0° (+X), Altitude 45° (45° lean from vertical) -> XTilt ≈ 45°, YTilt ≈ 0°.
        var (tx, ty) = TiltMath.FromAzimuthAltitude(0f, 45f);
        Assert.Equal(45f, tx, 1);
        Assert.Equal(0f, ty, 1);

        // Azimuth 90° (+Y), Altitude 30° (60° lean) -> XTilt ≈ 0°, YTilt ≈ 60°.
        var (tx2, ty2) = TiltMath.FromAzimuthAltitude(90f, 30f);
        Assert.Equal(0f, tx2, 1);
        Assert.Equal(60f, ty2, 1);
    }

    [Fact]
    public void InkProcessorKeepsTiltOnlyChanges()
    {
        var proc = new InkProcessor();
        proc.Begin(new RawSample(10, 10, 0.5f, 10f, 0f, -1, 0), 0f, StrokeFlags.HasPressure);
        bool accepted = proc.Add(new RawSample(10, 10, 0.5f, 45f, 0f, -1, 8000));
        Assert.True(accepted);
        Assert.True((proc.Flags & StrokeFlags.HasTilt) != 0);
    }
}
