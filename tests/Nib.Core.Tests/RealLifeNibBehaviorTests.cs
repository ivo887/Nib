using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Nib.Core.Export;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;
using Xunit.Abstractions;

namespace Nib.Core.Tests;

/// <summary>
/// End-to-end real-life stylus physics simulation and per-sample behavior tracker across all 8 nibs.
/// Simulates realistic 240 Hz (and 60/120 Hz) digitizer streams with:
/// - human touch-down attack, sustained modulation, and lift-off release tapers
/// - MPP 2.0 cosine axial pressure roll-off under steep lean
/// - 1° integer HID tilt quantization and 12-bit (4096-level) pressure quantization
/// - subtle human hand micro-tremor
/// Every gesture passes through the full production pipeline:
/// TiltSettings.Apply -> InkProcessor -> NibModel.Compute (with SpeedTracker) -> StrokeGeometryBuilder -> InkCodec / SvgExporter.
/// </summary>
public sealed class RealLifeNibBehaviorTests
{
    private readonly ITestOutputHelper _out;

    public RealLifeNibBehaviorTests(ITestOutputHelper output) => _out = output;

    private static readonly PenKind[] AllNibs =
    {
        PenKind.Ballpoint,
        PenKind.Fountain,
        PenKind.Pencil,
        PenKind.Brush,
        PenKind.Calligraphy,
        PenKind.Highlighter,
        PenKind.Marker,
        PenKind.Watercolor,
    };

    private static readonly PenKind[] TiltResponsiveNibs =
    {
        PenKind.Fountain,
        PenKind.Pencil,
        PenKind.Brush,
        PenKind.Calligraphy,
        PenKind.Highlighter,
        PenKind.Marker,
        PenKind.Watercolor,
    };

    // ---- Tracked Telemetry Types ----

    public readonly record struct TrackedSample(
        int Index,
        int TimeMs,
        float X,
        float Y,
        float RawPressure,
        float FilteredPressure,
        float RawLeanDeg,
        float FilteredLeanDeg,
        float AzimuthDeg,
        float TwistDeg,
        float Speed,
        Footprint Footprint,
        float EffectiveWidth,
        float WidthJumpRatio,
        float StrengthJump,
        float EffectiveAngleJumpDeg);

    public sealed class NibBehaviorReport
    {
        public required PenKind Kind { get; init; }
        public required string Gesture { get; init; }
        public required Stroke Stroke { get; init; }
        public required IReadOnlyList<TrackedSample> Samples { get; init; }
        public required float MinRx { get; init; }
        public required float MaxRx { get; init; }
        public required float MinRy { get; init; }
        public required float MaxRy { get; init; }
        public required float MinEffectiveWidth { get; init; }
        public required float MaxEffectiveWidth { get; init; }
        public required float MinStrength { get; init; }
        public required float MaxStrength { get; init; }
        public required float MaxWidthJumpRatio { get; init; }
        public required float MaxStrengthJump { get; init; }
        public required float MaxEffectiveAngleJumpDeg { get; init; }
        public required int RunCount { get; init; }
        public required int FigureCount { get; init; }
        public required int CoveredPoints { get; init; }
        public required float DeclaredMaxExtent { get; init; }
        public required float ObservedMaxExtent { get; init; }

        public float CoverageFraction => Samples.Count == 0 ? 1f : (float)CoveredPoints / Samples.Count;
        public float WidthDynamicRange => MinEffectiveWidth > 1e-4f ? MaxEffectiveWidth / MinEffectiveWidth : 1f;

        public string SummaryLine() => string.Format(
            CultureInfo.InvariantCulture,
            "{0,-11} | {1,-22} | pts={2,3} runs={3,2} | Weff={4,5:0.00}..{5,5:0.00} (x{6,4:0.0}) | Rx={7,4:0.00}..{8,4:0.00} Ry={9,4:0.00}..{10,4:0.00} | Str={11:0.00}..{12:0.00} | maxΔW={13:P0} maxΔAng={14,4:0.0}° | cov={15:P0}",
            Kind, Gesture, Samples.Count, RunCount,
            MinEffectiveWidth, MaxEffectiveWidth, WidthDynamicRange,
            MinRx, MaxRx, MinRy, MaxRy,
            MinStrength, MaxStrength,
            MaxWidthJumpRatio, MaxEffectiveAngleJumpDeg, CoverageFraction);
    }

    // ---- Realistic Human Stylus & Digitizer Simulator ----

    public static class RealisticStylusSimulator
    {
        public readonly record struct HardwareSpec(
            int SampleRateHz = 240,
            bool MppAxialPressureDrop = true,
            bool QuantizeTilt1Deg = true,
            bool QuantizePressure12Bit = true,
            float PositionJitter = 0.04f,
            float PressureJitter = 0.006f,
            int Seed = 2026);

        public static readonly HardwareSpec Mpp240Hz = new(SampleRateHz: 240);
        public static readonly HardwareSpec Emr240Hz = new(SampleRateHz: 240, MppAxialPressureDrop: false);

        /// <summary>Smooth C2 attack/sustain/release envelope for human touch-down and lift-off.</summary>
        private static float Envelope(float u, float attackFrac = 0.07f, float releaseFrac = 0.09f)
        {
            if (u < attackFrac)
            {
                float t = Math.Clamp(u / attackFrac, 0f, 1f);
                return t * t * (3f - 2f * t);
            }
            if (u > 1f - releaseFrac)
            {
                float t = Math.Clamp((1f - u) / releaseFrac, 0f, 1f);
                return t * t * (3f - 2f * t);
            }
            return 1f;
        }

        private static RawSample[] Generate(
            float durationSec,
            HardwareSpec hw,
            Func<float, (float x, float y, float handForce, float leanDeg, float azDeg, float twistDeg)> trajectory)
        {
            int count = Math.Max(4, (int)MathF.Round(durationSec * hw.SampleRateHz));
            ulong dtUs = (ulong)Math.Max(1, Math.Round(1_000_000.0 / hw.SampleRateHz));
            var rng = new Random(hw.Seed);
            var samples = new RawSample[count];

            float NextNoise(float amp) => amp <= 0f ? 0f : (float)((rng.NextDouble() * 2.0 - 1.0) * amp);

            for (int i = 0; i < count; i++)
            {
                float u = (float)i / (count - 1);
                var (x, y, force, lean, az, twist) = trajectory(u);

                // Realistic MPP 2.0 axial pressure drop: tip sensor reads force along barrel axis.
                float leanClamped = Math.Clamp(lean, 0f, 88f);
                float cosLean = MathF.Cos(leanClamped * MathF.PI / 180f);
                float axialFactor = hw.MppAxialPressureDrop
                    ? MathF.Max(MathF.Pow(MathF.Max(cosLean, 0.04f), 1.35f), 0.04f)
                    : 1f;
                float p = Math.Clamp(force * axialFactor + NextNoise(hw.PressureJitter), 0.01f, 1f);
                if (hw.QuantizePressure12Bit) p = MathF.Round(p * 4095f) / 4095f;

                float tx = 0f, ty = 0f;
                if (leanClamped > 0.01f)
                {
                    (tx, ty) = TiltMath.FromAzimuthAltitude(az, 90f - leanClamped);
                    if (hw.QuantizeTilt1Deg)
                    {
                        tx = MathF.Round(tx);
                        ty = MathF.Round(ty);
                    }
                }

                float jx = i == 0 || i == count - 1 ? 0f : NextNoise(hw.PositionJitter);
                float jy = i == 0 || i == count - 1 ? 0f : NextNoise(hw.PositionJitter);
                samples[i] = new RawSample(x + jx, y + jy, p, tx, ty, twist, (ulong)i * dtUs);
            }
            return samples;
        }

        /// <summary>1. Natural writing pressure swell: light touch-down -> firm press -> light release at normal right-handed upright grip (28°).</summary>
        public static RawSample[] PressureSwell(HardwareSpec hw) => Generate(0.90f, hw, u =>
        {
            float env = Envelope(u, 0.08f, 0.10f);
            // Smooth swell from light (0.14) to heavy (0.95) and back to light (0.14).
            float wave = 0.14f + 0.81f * MathF.Pow(MathF.Sin(u * MathF.PI), 1.4f);
            float force = Math.Clamp(wave * env, 0.03f, 1f);
            return (20f + u * 260f, 40f, force, 28f, 45f, -1f);
        });

        /// <summary>2. Continuous tilt sweep: upright 18° -> 85° flat -> back to 22° under constant hand force (triggers real MPP axial pressure drop + 1° tilt quantization).</summary>
        public static RawSample[] GradualTiltSweep(HardwareSpec hw, float azimuthDeg = 0f) => Generate(1.40f, hw, u =>
        {
            float env = Envelope(u, 0.05f, 0.06f);
            // Smooth bell sweep: 18° -> 85° (peak at u=0.55) -> 22°.
            float tiltCurve = MathF.Sin(MathF.Pow(u, 0.9f) * MathF.PI);
            float lean = 18f + 67f * tiltCurve;
            // Hand maintains a steady natural force (~0.62); MPP hardware drops reported pressure steeply as lean rises.
            float force = Math.Clamp(0.62f * env, 0.04f, 1f);
            return (20f + u * 320f, 60f, force, lean, azimuthDeg, -1f);
        });

        /// <summary>3. Real cursive figure-8: fast light upstrokes, firm slower downstrokes, natural right-handed 32° grip (+45° azimuth).</summary>
        public static RawSample[] CursiveFigureEight(HardwareSpec hw) => Generate(1.20f, hw, u =>
        {
            float env = Envelope(u, 0.05f, 0.06f);
            float theta = u * 2f * MathF.PI;
            float x = 140f + 85f * MathF.Sin(theta);
            float y = 70f + 42f * MathF.Sin(2f * theta);
            // Analytical vertical velocity: dy/dtheta > 0 means downstroke (screen Y down).
            float dy = 84f * MathF.Cos(2f * theta);
            float downFactor = Math.Clamp(dy / 84f, -1f, 1f); // +1 downstroke, -1 upstroke
            float force = (0.50f + 0.34f * downFactor) * env;  // ~0.16 on upstrokes, ~0.84 on downstrokes
            float lean = 32f + 4f * MathF.Sin(theta);
            float az = 45f + 6f * MathF.Cos(theta);
            return (x, y, Math.Clamp(force, 0.04f, 1f), lean, az, -1f);
        });

        /// <summary>4. Artist back-and-forth side-shading scribble at steep 68°–78° lean across the stroke.</summary>
        public static RawSample[] SideShadingScribble(HardwareSpec hw) => Generate(1.10f, hw, u =>
        {
            float env = Envelope(u, 0.06f, 0.07f);
            // 4 back-and-forth diagonal shading passes progressing rightwards.
            float zig = MathF.Sin(u * 8f * MathF.PI);
            float x = 30f + u * 220f + zig * 14f;
            float y = 80f + zig * 38f;
            float lean = 68f + 10f * MathF.Sin(u * MathF.PI);
            float force = (0.35f + 0.20f * MathF.Sin(u * MathF.PI)) * env;
            return (x, y, Math.Clamp(force, 0.05f, 1f), lean, 0f, -1f);
        });

        /// <summary>5. Full 360° wrist azimuth spin at a steady 42° lean along a horizontal stroke (exercises every quadrant & branch cut).</summary>
        public static RawSample[] WristAzimuthSpin(HardwareSpec hw, float leanDeg = 42f) => Generate(1.40f, hw, u =>
        {
            float env = Envelope(u, 0.04f, 0.04f);
            float az = -180f + 360f * u;
            return (20f + u * 300f, 60f, Math.Clamp(0.65f * env, 0.05f, 1f), leanDeg, az, -1f);
        });

        /// <summary>6. Natural right-handed wrist drift across +35°..+55° azimuth (crossing exact +45°/+50° where old LerpAngle snapped by 73°–108°!).</summary>
        public static RawSample[] RightHandedGripDrift(HardwareSpec hw, float leanDeg = 38f) => Generate(0.90f, hw, u =>
        {
            float az = 35f + 20f * u;
            return (20f + u * 220f, 60f, 0.65f, leanDeg, az, -1f);
        });

        /// <summary>7. Continuous barrel twist roll 0°..180° while drawing a gentle curve.</summary>
        public static RawSample[] BarrelTwistRoll(HardwareSpec hw) => Generate(1.00f, hw, u =>
        {
            float env = Envelope(u, 0.05f, 0.05f);
            float twist = 180f * u;
            return (20f + u * 240f, 60f + MathF.Sin(u * MathF.PI) * 18f, Math.Clamp(0.65f * env, 0.05f, 1f), 25f, 30f, twist);
        });

        /// <summary>8. Passive stylus / mouse speed ramp: slow -> fast -> slow, constant 0.5 pressure (no hardware pressure).</summary>
        public static RawSample[] SpeedOnlyMouseSweep(int sampleRateHz = 120)
        {
            float durationSec = 0.80f;
            int count = (int)(durationSec * sampleRateHz);
            ulong dtUs = (ulong)Math.Round(1_000_000.0 / sampleRateHz);
            var samples = new RawSample[count];
            float x = 20f;
            for (int i = 0; i < count; i++)
            {
                float u = (float)i / (count - 1);
                // Speed bell: 0.12 u/ms -> 3.2 u/ms -> 0.12 u/ms
                float speed = 0.12f + 3.08f * MathF.Sin(u * MathF.PI);
                if (i > 0) x += speed * (dtUs / 1000f);
                samples[i] = new RawSample(x, 60f, 0.5f, 0f, 0f, -1f, (ulong)i * dtUs);
            }
            return samples;
        }
    }

    // ---- Production Pipeline Behavior Tracker ----

    public static class NibBehaviorTracker
    {
        /// <summary>
        /// Exact physical stroke ribbon width perpendicular to the instantaneous motion direction (tx, ty).
        /// For a Circle: 2*Rx. For an Ellipse: 2*sqrt((Rx*cos φ)^2 + (Ry*sin φ)^2). For a Rect chisel: 2*(Rx*|cos φ| + Ry*|sin φ|).
        /// </summary>
        public static float EffectiveStrokeWidth(in Footprint f, float dirX, float dirY)
        {
            if (f.Shape == FootprintShape.Circle) return 2f * f.Rx;
            float len = MathF.Sqrt(dirX * dirX + dirY * dirY);
            if (len < 1e-5f) return 2f * f.Rx;
            // Normal to direction of travel: (-dirY/len, dirX/len)
            float nx = -dirY / len, ny = dirX / len;
            float ca = MathF.Cos(f.Angle), sa = MathF.Sin(f.Angle);
            // Components of normal in footprint's local (x, y) frame:
            float c = nx * ca + ny * sa;
            float s = -nx * sa + ny * ca;
            return f.Shape == FootprintShape.Rect
                ? 2f * (f.Rx * MathF.Abs(c) + f.Ry * MathF.Abs(s))
                : 2f * MathF.Sqrt((f.Rx * c) * (f.Rx * c) + (f.Ry * s) * (f.Ry * s));
        }

        /// <summary>Shortest angular distance between two 180°-symmetric orientations, in degrees [0..90].</summary>
        public static float SymmetricAngleDeltaDeg(float radA, float radB)
        {
            float d = radB - radA;
            d -= MathF.PI * MathF.Round(d / MathF.PI);
            return MathF.Abs(d) * 180f / MathF.PI;
        }

        /// <summary>
        /// Runs raw digitizer samples through the exact Nib pipeline (TiltSettings -> InkProcessor -> NibModel -> StrokeGeometryBuilder)
        /// and captures full per-sample behavior telemetry.
        /// </summary>
        public static NibBehaviorReport Track(
            PenKind kind,
            string gestureName,
            ReadOnlySpan<RawSample> rawSamples,
            bool isPen = true,
            bool devicePressureCapable = true,
            TiltSettings? tiltSettings = null,
            PenPreset? customPreset = null)
        {
            var preset = customPreset ?? BuildDefaultPreset(kind);
            var tiltCfg = tiltSettings ?? new TiltSettings { Enabled = true, DeadZoneDeg = 4f };

            var proc = new InkProcessor();
            var rawAligned = new List<RawSample>(rawSamples.Length);
            var baseFlags = InkProcessor.BaseFlagsFor(isPen, devicePressureCapable, rawSamples[0].Pressure);

            for (int i = 0; i < rawSamples.Length; i++)
            {
                var r = rawSamples[i];
                var (ax, ay) = tiltCfg.Apply(r.TiltX, r.TiltY);
                var filteredRaw = new RawSample(r.X, r.Y, r.Pressure, ax, ay, r.Twist, r.TimestampUs);
                if (i == 0)
                {
                    proc.Begin(in filteredRaw, preset.Stabilizer, baseFlags);
                    rawAligned.Add(r);
                }
                else if (proc.Add(in filteredRaw))
                {
                    rawAligned.Add(r);
                }
            }
            var finalPts = proc.End();
            while (rawAligned.Count < finalPts.Length) rawAligned.Add(rawSamples[^1]);

            var stroke = new Stroke(1, 1, kind, preset.Color, preset.Width, preset.Dynamics, proc.Flags, finalPts);

            // Build geometry and verify real fill coverage.
            var builder = new StrokeGeometryBuilder();
            var sink = new CoverageSink();
            builder.Build(stroke, sink);

            // Replay NibModel + SpeedTracker identically to StrokeGeometryBuilder to capture every sample's exact footprint.
            var speedTracker = new SpeedTracker();
            var tracked = new List<TrackedSample>(finalPts.Length);

            float minRx = float.MaxValue, maxRx = 0f;
            float minRy = float.MaxValue, maxRy = 0f;
            float minW = float.MaxValue, maxW = 0f;
            float minStr = float.MaxValue, maxStr = 0f;
            float maxWJump = 0f, maxStrJump = 0f, maxAngJump = 0f;
            float obsMaxExt = 0f;
            int covered = 0;

            for (int i = 0; i < finalPts.Length; i++)
            {
                var p = finalPts[i];
                float spd = speedTracker.Next(in p);
                NibModel.Compute(kind, preset.Width, preset.Dynamics, proc.Flags, in p, spd, out var fp);

                // Tangent direction for effective cross-section width.
                float dx = i + 1 < finalPts.Length ? finalPts[i + 1].X - p.X : (i > 0 ? p.X - finalPts[i - 1].X : 1f);
                float dy = i + 1 < finalPts.Length ? finalPts[i + 1].Y - p.Y : (i > 0 ? p.Y - finalPts[i - 1].Y : 0f);
                float wEff = EffectiveStrokeWidth(in fp, dx, dy);

                var (rawLean, _) = TiltMath.ToLeanAndAzimuth(rawAligned[i].TiltX, rawAligned[i].TiltY);
                var (filtLean, az) = TiltMath.ToLeanAndAzimuth(p.TiltX, p.TiltY);

                float wJump = 0f, sJump = 0f, aJump = 0f;
                if (i > 0)
                {
                    var prev = tracked[i - 1];
                    float denom = MathF.Max(MathF.Min(prev.EffectiveWidth, wEff), 0.35f);
                    wJump = MathF.Abs(wEff - prev.EffectiveWidth) / denom;
                    sJump = MathF.Abs(fp.Strength - prev.Footprint.Strength);

                    // Effective visual angle jump: weighted by anisotropy so a near-circular footprint's axis rotation doesn't false-alarm.
                    float anisoPrev = prev.Footprint.Rx > 1e-4f ? 1f - MathF.Min(prev.Footprint.Ry, prev.Footprint.Rx) / MathF.Max(prev.Footprint.Rx, prev.Footprint.Ry) : 0f;
                    float anisoCur = fp.Rx > 1e-4f ? 1f - MathF.Min(fp.Ry, fp.Rx) / MathF.Max(fp.Rx, fp.Ry) : 0f;
                    float aniso = MathF.Min(anisoPrev, anisoCur);
                    if (fp.Shape != FootprintShape.Circle && prev.Footprint.Shape != FootprintShape.Circle && aniso > 0.15f)
                        aJump = SymmetricAngleDeltaDeg(prev.Footprint.Angle, fp.Angle) * aniso;

                    // Measure interior smoothness outside the steep initial touch-down / final lift-off envelope ramps (~7%).
                    int edgeMargin = Math.Max(3, finalPts.Length / 14);
                    if (i > edgeMargin && i < finalPts.Length - edgeMargin)
                    {
                        if (wJump > maxWJump) maxWJump = wJump;
                        if (sJump > maxStrJump) maxStrJump = sJump;
                        if (aJump > maxAngJump) maxAngJump = aJump;
                    }
                }

                float ext = fp.Shape == FootprintShape.Rect
                    ? MathF.Sqrt(fp.Rx * fp.Rx + fp.Ry * fp.Ry)
                    : MathF.Max(fp.Rx, fp.Ry);
                if (ext > obsMaxExt) obsMaxExt = ext;

                minRx = MathF.Min(minRx, fp.Rx); maxRx = MathF.Max(maxRx, fp.Rx);
                minRy = MathF.Min(minRy, fp.Ry); maxRy = MathF.Max(maxRy, fp.Ry);
                minW = MathF.Min(minW, wEff); maxW = MathF.Max(maxW, wEff);
                minStr = MathF.Min(minStr, fp.Strength); maxStr = MathF.Max(maxStr, fp.Strength);

                // Check exact point or sub-micron neighborhood (handles Sunday's strict-inequality boundary rule on shared trapezoid edges
                // while still failing on any actual geometric gap or bowtie hole).
                bool ptCovered = sink.Winding(p.X, p.Y) > 0
                    || (sink.Winding(p.X - 1e-3f, p.Y) > 0 && sink.Winding(p.X + 1e-3f, p.Y) > 0)
                    || (sink.Winding(p.X, p.Y - 1e-3f) > 0 && sink.Winding(p.X, p.Y + 1e-3f) > 0);
                if (ptCovered) covered++;

                tracked.Add(new TrackedSample(
                    i, p.TimeMs, p.X, p.Y,
                    rawAligned[i].Pressure, p.Pressure,
                    rawLean, filtLean, az, p.Twist,
                    spd, fp, wEff, wJump, sJump, aJump));
            }

            return new NibBehaviorReport
            {
                Kind = kind,
                Gesture = gestureName,
                Stroke = stroke,
                Samples = tracked,
                MinRx = minRx, MaxRx = maxRx,
                MinRy = minRy, MaxRy = maxRy,
                MinEffectiveWidth = minW, MaxEffectiveWidth = maxW,
                MinStrength = minStr, MaxStrength = maxStr,
                MaxWidthJumpRatio = maxWJump,
                MaxStrengthJump = maxStrJump,
                MaxEffectiveAngleJumpDeg = maxAngJump,
                RunCount = sink.RunInfo.Count,
                FigureCount = sink.FigureCount,
                CoveredPoints = covered,
                DeclaredMaxExtent = NibModel.MaxExtent(kind, preset.Width),
                ObservedMaxExtent = obsMaxExt,
            };
        }

        private static PenPreset BuildDefaultPreset(PenKind kind)
        {
            var (w, d) = PenPreset.DefaultsFor(kind);
            uint color = kind switch
            {
                PenKind.Highlighter => 0xFFFFE135u,
                PenKind.Watercolor => 0xFF2B6CB0u,
                PenKind.Marker => 0xFFE53935u,
                PenKind.Pencil => 0xFF3A3A3Au,
                PenKind.Fountain => 0xFF14213Du,
                PenKind.Calligraphy => 0xFF1F1F1Fu,
                PenKind.Brush => 0xFF1A1A1Au,
                _ => 0xFF1F1F1Fu,
            };
            return new PenPreset { Kind = kind, Color = color, Width = w, Dynamics = d, Stabilizer = 0.2f };
        }
    }

    // ---- Real-Life Tests Covering All 8 Nibs ----

    [Fact]
    public void AllNibs_PressureSwell_tracks_realistic_attack_sustain_and_taper()
    {
        var raw = RealisticStylusSimulator.PressureSwell(RealisticStylusSimulator.Emr240Hz);

        foreach (var kind in AllNibs)
        {
            var r = NibBehaviorTracker.Track(kind, "PressureSwell", raw);
            _out.WriteLine(r.SummaryLine());

            Assert.True(r.Samples.Count >= 40, $"{kind}: too few tracked points ({r.Samples.Count})");
            Assert.Equal(1f, r.CoverageFraction);
            Assert.True(r.ObservedMaxExtent <= r.DeclaredMaxExtent + 0.01f, $"{kind}: extent {r.ObservedMaxExtent:0.00} > {r.DeclaredMaxExtent:0.00}");

            // Mid-stroke firm press must be wider than light entry & exit tapers for every nib.
            var entry = r.Samples.Take(5).Average(s => s.EffectiveWidth);
            var peak = r.Samples.Skip(r.Samples.Count / 3).Take(r.Samples.Count / 3).Max(s => s.EffectiveWidth);
            var exit = r.Samples.Skip(r.Samples.Count - 5).Average(s => s.EffectiveWidth);

            Assert.True(peak > entry * 1.15f, $"{kind}: peak width ({peak:0.00}) should swell above light entry ({entry:0.00})");
            Assert.True(peak > exit * 1.15f, $"{kind}: peak width ({peak:0.00}) should taper smoothly on exit ({exit:0.00})");

            // Brush & Fountain should exhibit strong pressure range; Ballpoint/Highlighter narrower & steadier.
            if (kind == PenKind.Brush)
                Assert.True(r.WidthDynamicRange > 3.5f, $"Brush should have wide pressure swell, got x{r.WidthDynamicRange:0.0}");
            if (kind == PenKind.Pencil || kind == PenKind.Watercolor || kind == PenKind.Highlighter || kind == PenKind.Marker)
                Assert.True(r.MaxStrength > r.MinStrength + 0.12f, $"{kind}: pressure must modulate ink strength ({r.MinStrength:0.00}..{r.MaxStrength:0.00})");
            else
                Assert.Equal(1f, r.MinStrength);

            // Smoothness: no sudden interior width spikes during a smooth pressure swell.
            Assert.True(r.MaxWidthJumpRatio < 0.25f, $"{kind}: jarring width jump ({r.MaxWidthJumpRatio:P0}) during smooth pressure swell");
        }
    }

    [Fact]
    public void AllNibs_GradualTiltSweep_with_MppAxialDrop_and_1degQuantization_is_smooth_and_responsive()
    {
        // Real MPP 2.0 stylus: constant hand force while leaning 18° -> 85° -> 22° causes raw pressure to drop from ~0.58 to ~0.04,
        // and hardware reports 1°-quantized tilt stair-steps.
        var raw = RealisticStylusSimulator.GradualTiltSweep(RealisticStylusSimulator.Mpp240Hz, azimuthDeg: 0f);

        foreach (var kind in AllNibs)
        {
            var r = NibBehaviorTracker.Track(kind, "TiltSweep_MPP", raw);
            _out.WriteLine(r.SummaryLine());

            Assert.Equal(1f, r.CoverageFraction);
            Assert.True(r.ObservedMaxExtent <= r.DeclaredMaxExtent + 0.01f, $"{kind}: extent exceeded ({r.ObservedMaxExtent:0.00} > {r.DeclaredMaxExtent:0.00})");

            var uprightRx = r.Samples.Where(s => s.FilteredLeanDeg is >= 14f and <= 24f).Average(s => s.Footprint.Rx);
            var midRx = r.Samples.Where(s => s.FilteredLeanDeg is >= 45f and <= 55f).Average(s => s.Footprint.Rx);
            var flatRx = r.Samples.Where(s => s.FilteredLeanDeg >= 76f).Average(s => s.Footprint.Rx);

            if (kind == PenKind.Ballpoint)
            {
                // Ballpoint has a round tip and ignores tilt: only axial pressure drop changes its circle radius.
                Assert.All(r.Samples, s => Assert.Equal(FootprintShape.Circle, s.Footprint.Shape));
                Assert.True(flatRx <= uprightRx + 0.05f, "Ballpoint must not broaden with tilt");
            }
            else
            {
                // Every tilt-responsive nib must broaden monotonically (upright < mid < flat) even under MPP axial pressure collapse!
                Assert.True(midRx > uprightRx * 1.20f, $"{kind}: mid lean Rx ({midRx:0.00}) must visibly widen over upright ({uprightRx:0.00})");
                Assert.True(flatRx > midRx * 1.35f, $"{kind}: flat lean Rx ({flatRx:0.00}) must continue widening smoothly past mid lean ({midRx:0.00})");

                // Pencil and Watercolor soften/fade into realistic shading washes when laid flat.
                if (kind == PenKind.Pencil || kind == PenKind.Watercolor)
                {
                    var uprightStr = r.Samples.Where(s => s.FilteredLeanDeg is >= 14f and <= 24f).Average(s => s.Footprint.Strength);
                    var flatStr = r.Samples.Where(s => s.FilteredLeanDeg >= 76f).Average(s => s.Footprint.Strength);
                    Assert.True(flatStr < uprightStr * 0.70f, $"{kind}: flat shading strength ({flatStr:0.00}) should soften vs upright ({uprightStr:0.00})");
                }

                // Smoothness despite 1°-quantized hardware tilt: no abrupt stair-step cliffs!
                Assert.True(r.MaxWidthJumpRatio < 0.22f, $"{kind}: abrupt width jump ({r.MaxWidthJumpRatio:P0}) during gradual tilt sweep");
                Assert.True(r.MaxEffectiveAngleJumpDeg < 12f, $"{kind}: abrupt angle jump ({r.MaxEffectiveAngleJumpDeg:0.0}°) during gradual tilt sweep");

                // Brush belly must not collapse to a hairline under MPP axial pressure drop when laid flat.
                if (kind == PenKind.Brush)
                {
                    var flatRy = r.Samples.Where(s => s.FilteredLeanDeg >= 76f).Average(s => s.Footprint.Ry);
                    Assert.True(flatRy >= 0.35f, $"Brush Ry collapsed to razor hairline ({flatRy:0.00}) under MPP axial pressure drop");
                }
            }
        }
    }

    [Fact]
    public void AllNibs_RightHandedGripDrift_and_360AzimuthSpin_have_zero_angle_snaps()
    {
        var drift = RealisticStylusSimulator.RightHandedGripDrift(RealisticStylusSimulator.Emr240Hz, leanDeg: 38f);
        var spin = RealisticStylusSimulator.WristAzimuthSpin(RealisticStylusSimulator.Emr240Hz, leanDeg: 42f);

        foreach (var kind in AllNibs)
        {
            var rDrift = NibBehaviorTracker.Track(kind, "RightHandGripDrift", drift);
            var rSpin = NibBehaviorTracker.Track(kind, "WristAzimuthSpin360", spin);
            _out.WriteLine(rDrift.SummaryLine());
            _out.WriteLine(rSpin.SummaryLine());

            Assert.Equal(1f, rDrift.CoverageFraction);
            Assert.Equal(1f, rSpin.CoverageFraction);

            // Real-life critical invariant: drifting your right-handed wrist naturally across +35°..+55°
            // or rotating 360° must NEVER cause a sudden orientation flip or ribbon-width discontinuity!
            Assert.True(rDrift.MaxEffectiveAngleJumpDeg < 10f,
                $"{kind}: orientation snapped by {rDrift.MaxEffectiveAngleJumpDeg:0.0}° during natural right-handed grip drift (+35°..+55°)!");
            Assert.True(rDrift.MaxWidthJumpRatio < 0.18f,
                $"{kind}: width jumped by {rDrift.MaxWidthJumpRatio:P0} during natural right-handed grip drift!");

            Assert.True(rSpin.MaxEffectiveAngleJumpDeg < 12f,
                $"{kind}: orientation snapped by {rSpin.MaxEffectiveAngleJumpDeg:0.0}° during 360° wrist azimuth spin!");
            Assert.True(rSpin.MaxWidthJumpRatio < 0.22f,
                $"{kind}: width jumped by {rSpin.MaxWidthJumpRatio:P0} during 360° wrist azimuth spin!");
        }
    }

    [Fact]
    public void AllNibs_CursiveFigureEight_produces_realistic_calligraphic_modulation_and_full_coverage()
    {
        var raw = RealisticStylusSimulator.CursiveFigureEight(RealisticStylusSimulator.Mpp240Hz);

        foreach (var kind in AllNibs)
        {
            var r = NibBehaviorTracker.Track(kind, "CursiveFigure8", raw);
            _out.WriteLine(r.SummaryLine());

            Assert.Equal(1f, r.CoverageFraction);
            Assert.True(r.FigureCount > 10);
            Assert.True(r.ObservedMaxExtent <= r.DeclaredMaxExtent + 0.01f);

            // Downstrokes (firm pressure) should produce wider effective strokes than light upstrokes.
            Assert.True(r.WidthDynamicRange > 1.20f, $"{kind}: cursive figure-8 should show clear downstroke/upstroke modulation (got x{r.WidthDynamicRange:0.00})");
            if (kind is PenKind.Brush or PenKind.Fountain or PenKind.Calligraphy)
                Assert.True(r.WidthDynamicRange > 1.80f, $"{kind}: expressive nib should have rich cursive line variation (got x{r.WidthDynamicRange:0.00})");
        }
    }

    [Fact]
    public void AllNibs_SideShadingScribble_produces_broad_shading_without_holes_or_clipping()
    {
        var raw = RealisticStylusSimulator.SideShadingScribble(RealisticStylusSimulator.Mpp240Hz);

        foreach (var kind in AllNibs)
        {
            var r = NibBehaviorTracker.Track(kind, "SideShadingScribble", raw);
            _out.WriteLine(r.SummaryLine());

            Assert.Equal(1f, r.CoverageFraction);
            Assert.True(r.ObservedMaxExtent <= r.DeclaredMaxExtent + 0.01f);

            if (kind != PenKind.Ballpoint)
            {
                var (defaultWidth, _) = PenPreset.DefaultsFor(kind);
                // Side-shading with 68°–78° lean perpendicular to the vertical zig-zag sweep should lay down a genuinely wide swath.
                Assert.True(r.MaxEffectiveWidth > defaultWidth * 1.4f,
                    $"{kind}: side shading effective width ({r.MaxEffectiveWidth:0.00}) should exceed 1.4x base width ({defaultWidth:0.00})");
            }
            if (kind.IsMultiplyInk())
                Assert.True(r.RunCount >= 1);
        }
    }

    [Fact]
    public void AllNibs_BarrelTwistRoll_rotates_chisel_nibs_smoothly_without_jumps()
    {
        var raw = RealisticStylusSimulator.BarrelTwistRoll(RealisticStylusSimulator.Emr240Hz);

        foreach (var kind in AllNibs)
        {
            var r = NibBehaviorTracker.Track(kind, "BarrelTwistRoll", raw);
            _out.WriteLine(r.SummaryLine());

            Assert.Equal(1f, r.CoverageFraction);
            Assert.True((r.Stroke.Flags & StrokeFlags.HasTwist) != 0);

            if (kind is PenKind.Fountain or PenKind.Calligraphy)
            {
                // Rolling a chisel/italic nib 180° must smoothly vary the effective ribbon width between thick & thin.
                Assert.True(r.WidthDynamicRange > 1.8f, $"{kind}: barrel twist roll must visibly modulate ribbon width (got x{r.WidthDynamicRange:0.00})");
                Assert.True(r.MaxEffectiveAngleJumpDeg < 10f, $"{kind}: barrel twist jumped by {r.MaxEffectiveAngleJumpDeg:0.0}°");
            }
        }
    }

    [Fact]
    public void AllNibs_DigitizerRateInvariance_60Hz_120Hz_240Hz_produces_consistent_pressure_and_tilt()
    {
        // Same physical human gesture sampled on a 60 Hz laptop, 120 Hz tablet, and 240 Hz pen digitizer
        // must produce matching pressure and tilt trajectories (time-constant smoothing, not sample-count dependent).
        var raw60 = RealisticStylusSimulator.GradualTiltSweep(new RealisticStylusSimulator.HardwareSpec(SampleRateHz: 60, PositionJitter: 0f, PressureJitter: 0f));
        var raw120 = RealisticStylusSimulator.GradualTiltSweep(new RealisticStylusSimulator.HardwareSpec(SampleRateHz: 120, PositionJitter: 0f, PressureJitter: 0f));
        var raw240 = RealisticStylusSimulator.GradualTiltSweep(new RealisticStylusSimulator.HardwareSpec(SampleRateHz: 240, PositionJitter: 0f, PressureJitter: 0f));

        // Also test a crisp pressure step (0.15 -> 0.90) so pressure filter time-constant mismatch shows up immediately!
        static RawSample[] PressureStep(int hz)
        {
            int n = hz / 2; // 500 ms
            ulong dtUs = (ulong)Math.Round(1_000_000.0 / hz);
            var arr = new RawSample[n];
            for (int i = 0; i < n; i++)
            {
                float tSec = i / (float)hz;
                float p = tSec < 0.15f ? 0.15f : 0.90f;
                arr[i] = new RawSample(10f + tSec * 200f, 50f, p, 20f, 0f, -1f, (ulong)i * dtUs);
            }
            return arr;
        }

        // Measure filtered pressure 12 ms after step onset across 60/120/240 Hz:
        static float FilteredPressureAt(RawSample[] samples, int targetMs)
        {
            var rep = NibBehaviorTracker.Track(PenKind.Brush, "RateStep", samples);
            var nearest = rep.Samples.OrderBy(s => Math.Abs(s.TimeMs - targetMs)).First();
            return nearest.FilteredPressure;
        }

        float p60 = FilteredPressureAt(PressureStep(60), 167);
        float p120 = FilteredPressureAt(PressureStep(120), 167);
        float p240 = FilteredPressureAt(PressureStep(240), 167);
        _out.WriteLine($"Step pressure at t+17ms: 60Hz={p60:0.000}, 120Hz={p120:0.000}, 240Hz={p240:0.000}");
        Assert.True(MathF.Abs(p60 - p240) < 0.08f, $"Pressure response drifted across sample rates: 60Hz={p60:0.000} vs 240Hz={p240:0.000}");
        Assert.True(MathF.Abs(p120 - p240) < 0.06f, $"Pressure response drifted across sample rates: 120Hz={p120:0.000} vs 240Hz={p240:0.000}");

        // Tilt sweep consistency across 60 / 120 / 240 Hz for every tilt-responsive nib.
        foreach (var kind in TiltResponsiveNibs)
        {
            var r60 = NibBehaviorTracker.Track(kind, "Sweep60Hz", raw60);
            var r120 = NibBehaviorTracker.Track(kind, "Sweep120Hz", raw120);
            var r240 = NibBehaviorTracker.Track(kind, "Sweep240Hz", raw240);

            Assert.InRange(r60.MaxEffectiveWidth / r240.MaxEffectiveWidth, 0.90f, 1.10f);
            Assert.InRange(r120.MaxEffectiveWidth / r240.MaxEffectiveWidth, 0.94f, 1.06f);
        }
    }

    [Fact]
    public void AllNibs_SpeedOnlyMouseFallback_modulates_width_smoothly_when_pressure_absent()
    {
        var raw = RealisticStylusSimulator.SpeedOnlyMouseSweep(sampleRateHz: 120);

        foreach (var kind in AllNibs)
        {
            var r = NibBehaviorTracker.Track(kind, "SpeedOnlyMouse", raw, isPen: false, devicePressureCapable: false);
            _out.WriteLine(r.SummaryLine());

            Assert.True((r.Stroke.Flags & StrokeFlags.SpeedWidth) != 0);
            Assert.True((r.Stroke.Flags & StrokeFlags.HasPressure) == 0);
            Assert.Equal(1f, r.CoverageFraction);

            // Fast middle section must be thinner than slow ends (classic speed-width ink behavior).
            float slowEnd = r.Samples.Take(5).Average(s => s.EffectiveWidth);
            float fastMid = r.Samples.Skip(r.Samples.Count / 3).Take(r.Samples.Count / 3).Min(s => s.EffectiveWidth);
            Assert.True(fastMid < slowEnd * 0.96f, $"{kind}: fast mouse sweep ({fastMid:0.00}) should thin relative to slow start ({slowEnd:0.00})");
            Assert.True(r.MaxWidthJumpRatio < 0.20f, $"{kind}: speed fallback had jarring jump ({r.MaxWidthJumpRatio:P0})");
        }
    }

    [Fact]
    public void AllNibs_FullRealLifeSpecimenSheet_exports_valid_svg_and_survives_codec_roundtrip()
    {
        var layout = new PageLayout
        {
            Mode = PageMode.Infinite,
            Background = new BackgroundSpec { Kind = BackgroundKind.Grid, Spacing = 24f },
        };

        var gestures = new (string Name, RawSample[] Samples)[]
        {
            ("Pressure", RealisticStylusSimulator.PressureSwell(RealisticStylusSimulator.Emr240Hz)),
            ("TiltMPP", RealisticStylusSimulator.GradualTiltSweep(RealisticStylusSimulator.Mpp240Hz)),
            ("Cursive", RealisticStylusSimulator.CursiveFigureEight(RealisticStylusSimulator.Mpp240Hz)),
            ("Shade", RealisticStylusSimulator.SideShadingScribble(RealisticStylusSimulator.Mpp240Hz)),
        };

        var allStrokes = new List<Stroke>();
        long nextId = 1;
        for (int row = 0; row < AllNibs.Length; row++)
        {
            var kind = AllNibs[row];
            for (int col = 0; col < gestures.Length; col++)
            {
                float ox = col * 360f;
                float oy = row * 140f;
                var shifted = gestures[col].Samples.Select(s => new RawSample(s.X + ox, s.Y + oy, s.Pressure, s.TiltX, s.TiltY, s.Twist, s.TimestampUs)).ToArray();
                var rep = NibBehaviorTracker.Track(kind, gestures[col].Name, shifted);

                // Binary codec round-trip must preserve every nib's footprints faithfully.
                var bytes = InkCodec.Encode(rep.Stroke);
                var decoded = InkCodec.Decode(nextId, (int)nextId, bytes);
                Assert.Equal(kind, decoded.Kind);
                Assert.Equal(rep.Stroke.PointCount, decoded.PointCount);

                // Verify decoded stroke reproduces the same footprints within quantization tolerance.
                var spA = new SpeedTracker();
                var spB = new SpeedTracker();
                for (int i = 0; i < decoded.PointCount; i++)
                {
                    NibModel.Compute(kind, rep.Stroke.Width, rep.Stroke.Dynamics, rep.Stroke.Flags, rep.Stroke.Points[i], spA.Next(rep.Stroke.Points[i]), out var fa);
                    NibModel.Compute(kind, decoded.Width, decoded.Dynamics, decoded.Flags, decoded.Points[i], spB.Next(decoded.Points[i]), out var fb);
                    Assert.InRange(MathF.Abs(fa.Rx - fb.Rx), 0f, MathF.Max(fa.Rx * 0.08f, 0.12f));
                    Assert.InRange(MathF.Abs(fa.Strength - fb.Strength), 0f, 0.05f);
                }

                allStrokes.Add(decoded);
                nextId++;
            }
        }

        // Export the entire 8-nib × 4-gesture specimen sheet to SVG and verify clean output.
        var page = Page.Load(1, 1, "All-Nib Real-Life Pressure & Tilt Specimen", layout, allStrokes, Array.Empty<TextContainer>());
        var exportPage = new ExportPage(page.Title, page.Layout, page.Strokes, page.Texts);
        var sheets = PdfExporter.Paginate(exportPage, new PdfExportOptions { IncludeBackground = true });
        Assert.NotEmpty(sheets);
        using var sw = new System.IO.StringWriter(CultureInfo.InvariantCulture);
        SvgExporter.WriteSheet(exportPage, sheets[0], includeBackground: true, text: null, sw, page.Title);
        string svg = sw.ToString();
        Assert.StartsWith("<?xml", svg);
        Assert.Contains("<svg", svg);
        Assert.Contains("</svg>", svg);
        Assert.DoesNotContain("NaN", svg);
        Assert.DoesNotContain("Infinity", svg);
        Assert.True(svg.Length > 20_000, $"Specimen SVG unexpectedly small ({svg.Length} chars)");
    }
}
