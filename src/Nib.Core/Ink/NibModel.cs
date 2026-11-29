using System;
using System.Runtime.CompilerServices;

namespace Nib.Core.Ink;

public enum FootprintShape : byte { Circle, Ellipse, Rect }

/// <summary>The contact shape of the nib at one sample, in page units.</summary>
public struct Footprint
{
    public FootprintShape Shape;
    /// <summary>Half extent along the shape's own x axis (radius for circles).</summary>
    public float Rx;
    /// <summary>Half extent along the shape's own y axis.</summary>
    public float Ry;
    /// <summary>Rotation of the shape's x axis, radians (screen coordinates, y down).</summary>
    public float Angle;
    /// <summary>Ink strength 0..1. Opaque pens always 1; pencil and highlighter vary with pressure and tilt.</summary>
    public float Strength;
}

/// <summary>Precomputed stroke-invariant nib parameters to avoid redundant clamping/sqrts per sample.</summary>
internal readonly struct NibStrokeParams
{
    public readonly PenKind Kind;
    public readonly PenDynamics Dyn;
    public readonly StrokeFlags Flags;
    public readonly float Width;
    public readonly float BaseR;
    public readonly float MinRatio;
    public readonly float SqrtSens;
    public readonly bool PressureEnabled;
    public readonly bool HasPressure;
    public readonly bool SpeedWidth;
    public readonly bool NeedSpeed;
    public readonly bool TiltActive;
    public readonly bool NeedAzimuth;
    public readonly bool HasTwist;
    public readonly float SpeedSensFactor;

    public NibStrokeParams(PenKind kind, float width, PenDynamics dyn, StrokeFlags flags)
    {
        Kind = kind;
        Dyn = dyn;
        Flags = flags;
        Width = width;
        BaseR = width * 0.5f;
        MinRatio = kind == PenKind.Highlighter ? MathF.Max(dyn.MinWidthRatio, 0.6f) : dyn.MinWidthRatio;
        float clampedSens = Math.Clamp(dyn.TiltSensitivity, 0f, 1f);
        SqrtSens = clampedSens >= 1f ? 1f : (clampedSens <= 0f ? 0f : MathF.Sqrt(clampedSens));
        PressureEnabled = dyn.PressureEnabled;
        HasPressure = (flags & StrokeFlags.HasPressure) != 0;
        SpeedWidth = (flags & StrokeFlags.SpeedWidth) != 0;
        NeedSpeed = PressureEnabled && !HasPressure && SpeedWidth;
        TiltActive = kind != PenKind.Ballpoint && (flags & StrokeFlags.HasTilt) != 0 && SqrtSens > 0f;
        NeedAzimuth = TiltActive && kind is not (PenKind.Fountain or PenKind.Highlighter or PenKind.Calligraphy);
        HasTwist = (flags & StrokeFlags.HasTwist) != 0;
        float ss = float.IsFinite(dyn.SpeedSensitivity) ? Math.Clamp(dyn.SpeedSensitivity, 0f, 1f) : 0f;
        SpeedSensFactor = ss * 0.65f;
    }
}

/// <summary>
/// Physical model of each pen type. Pure function of (stored point, pen parameters, speed), so the
/// on-screen renderer and every exporter produce identical shapes.
/// </summary>
public static class NibModel
{
    private const float Deg2Rad = MathF.PI / 180f;
    /// <summary>Tilt angle (from vertical) at which tilt broadening reaches full breadth (88° keeps the full 0°–88° sweep analog with no early ceiling).</summary>
    private const float TiltSaturationDeg = 88f;
    private const float TiltSaturation = TiltSaturationDeg * Deg2Rad;
    /// <summary>Default broad-nib angle for the fountain pen: edge from lower-left to upper-right.</summary>
    private const float FountainBaseAngle = -MathF.PI / 4f;
    /// <summary>Default chisel orientation for the highlighter: long side vertical, good for marking lines of text.</summary>
    private const float HighlighterBaseAngle = MathF.PI / 2f;
    /// <summary>Calligraphy edge angle: from lower-left to upper-right, 40 degrees.</summary>
    private const float CalligraphyBaseAngle = -40f * Deg2Rad;
    private static readonly float FountainCos2 = MathF.Cos(2f * FountainBaseAngle);
    private static readonly float FountainSin2 = MathF.Sin(2f * FountainBaseAngle);
    private static readonly float HighlighterCos2 = MathF.Cos(2f * HighlighterBaseAngle);
    private static readonly float HighlighterSin2 = MathF.Sin(2f * HighlighterBaseAngle);
    private static readonly float CalligraphyCos2 = MathF.Cos(2f * CalligraphyBaseAngle);
    private static readonly float CalligraphySin2 = MathF.Sin(2f * CalligraphyBaseAngle);
    /// <summary>Writing speed (units/ms) treated as "fast" for the speed-based width fallback (~3 in/s).</summary>
    private const float FastSpeed = 3f;

    private const int PowLutSize = 256;
    private static readonly float[] s_broadenLut = BuildPowLut(1.85f);
    private static readonly float[] s_shadeFadeLut = BuildPowLut(0.75f);

    private static float[] BuildPowLut(float exp)
    {
        var t = new float[PowLutSize + 1];
        for (int i = 0; i <= PowLutSize; i++) t[i] = MathF.Pow(i / (float)PowLutSize, exp);
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvalLut(float[] lut, float x)
    {
        if (!(x > 0f)) return 0f;
        if (x >= 1f) return 1f;
        float f = x * PowLutSize;
        int i = (int)f;
        return lut[i] + (lut[i + 1] - lut[i]) * (f - i);
    }

    /// <summary>Largest distance any footprint of this pen can extend from its sample point.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float MaxExtent(PenKind kind, float width)
    {
        float w = float.IsFinite(width) && width > 0f ? width : 0f;
        return kind switch
        {
            PenKind.Pencil => MathF.Max(w * 5.2f, 0.25f),
            PenKind.Brush => MathF.Max(w * 3.6f, 0.20f),
            PenKind.Watercolor => MathF.Max(w * 3.2f, 0.55f),
            PenKind.Marker => MathF.Max(w * 2.8f, 0.35f),
            PenKind.Fountain => MathF.Max(w * 3.4f, 0.20f),
            PenKind.Calligraphy => MathF.Max(w * 2.5f, 0.35f),
            PenKind.Highlighter => MathF.Max(w * 1.75f, 0.65f),
            _ => MathF.Max(w * 0.55f, 0.15f),
        };
    }

    /// <summary>Converts pressure (or the speed fallback) to the 0..1 response after the pen curve.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Response(PenDynamics dyn, StrokeFlags flags, float pressure, float speed)
    {
        if (!dyn.PressureEnabled) return 1f;
        if ((flags & StrokeFlags.HasPressure) != 0) return dyn.Curve.Evaluate(pressure);
        if ((flags & StrokeFlags.SpeedWidth) != 0)
        {
            float s = float.IsFinite(speed) && speed > 0f ? MathF.Min(speed / FastSpeed, 1f) : 0f;
            float sens = float.IsFinite(dyn.SpeedSensitivity) ? Math.Clamp(dyn.SpeedSensitivity, 0f, 1f) : 0f;
            return 1f - sens * 0.65f * s;
        }
        return 1f;
    }

    /// <summary>Computes precomputed tilt orientation/strength scalars for a point.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EvalTilt(float tiltX, float tiltY, float sqrtSens, bool needAzimuth, out float t, out float cos2Az, out float sin2Az, out float azimuth)
    {
        float tx = MathF.Tan(Math.Clamp(tiltX, -89f, 89f) * Deg2Rad);
        float ty = MathF.Tan(Math.Clamp(tiltY, -89f, 89f) * Deg2Rad);
        float mag2 = tx * tx + ty * ty;
        if (mag2 > 1e-8f)
        {
            float lean = MathF.Atan(MathF.Sqrt(mag2));
            float rawLean = MathF.Min(lean * (1f / TiltSaturation), 1f);
            t = EvalLut(s_broadenLut, rawLean) * sqrtSens;
            float invMag2 = 1f / mag2;
            cos2Az = (tx * tx - ty * ty) * invMag2;
            sin2Az = (2f * tx * ty) * invMag2;
            azimuth = needAzimuth ? MathF.Atan2(ty, tx) : 0f;
            return;
        }
        t = 0f;
        cos2Az = 1f;
        sin2Az = 0f;
        azimuth = 0f;
    }

    /// <summary>Computes the footprint for one sample.</summary>
    /// <param name="speed">Smoothed writing speed at this sample, page units per millisecond.</param>
    public static void Compute(PenKind kind, float width, PenDynamics dyn, StrokeFlags flags, in InkPoint p, float speed, out Footprint f)
    {
        var sp = new NibStrokeParams(kind, width, dyn, flags);
        float t = 0f, azimuth = 0f, cos2Az = 1f, sin2Az = 0f;
        if (sp.TiltActive && (p.TiltX != 0f || p.TiltY != 0f))
            EvalTilt(p.TiltX, p.TiltY, sp.SqrtSens, sp.NeedAzimuth, out t, out cos2Az, out sin2Az, out azimuth);
        ComputeCore(in sp, in p, speed, t, cos2Az, sin2Az, azimuth, out f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ComputeWithParams(in NibStrokeParams sp, in InkPoint p, float speed, float t, float cos2Az, float sin2Az, float azimuth, out Footprint f) =>
        ComputeCore(in sp, in p, speed, t, cos2Az, sin2Az, azimuth, out f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeCore(in NibStrokeParams sp, in InkPoint p, float speed, float t, float cos2Az, float sin2Az, float azimuth, out Footprint f)
    {
        float response = !sp.PressureEnabled ? 1f
            : (sp.HasPressure ? sp.Dyn.Curve.Evaluate(p.Pressure)
            : (sp.SpeedWidth ? 1f - sp.SpeedSensFactor * (float.IsFinite(speed) && speed > 0f ? MathF.Min(speed / FastSpeed, 1f) : 0f) : 1f));
        float widthFactor = sp.PressureEnabled ? sp.MinRatio + (1f - sp.MinRatio) * response : 1f;

        float baseR = sp.BaseR;
        float r = baseR * widthFactor;
        // MPP 2.0 tips measure axial force along the barrel, so reported pressure drops steeply at high lean.
        // Smooth C-infinity ease-out recovery (no hard clamp kink) restores r toward baseR as tilt engages (exact r when t == 0).
        float recover = t > 0f ? 1f - (1f - t) * (1f - t) : 0f;
        float rLean = r + MathF.Max(0f, baseR - r) * recover;
        switch (sp.Kind)
        {
            case PenKind.Fountain:
            {
                float a0 = MathF.Max(rLean, 0.15f);
                float b0 = MathF.Max(rLean * 0.22f, 0.12f);
                float rx, ry, angle;
                if (t <= 0f)
                {
                    rx = a0; ry = b0; angle = FountainBaseAngle;
                }
                else
                {
                    float aTarget = MathF.Max(rLean + baseR * 5.6f * t, 0.15f);
                    float bTarget = MathF.Max(rLean * 0.22f + baseR * 1.30f * t, 0.12f);
                    BlendOrientedContact(a0, b0, FountainBaseAngle, FountainCos2, FountainSin2, aTarget, bTarget, cos2Az, sin2Az, out rx, out ry, out angle);
                }
                if (sp.HasTwist && p.Twist >= 0) angle += p.Twist * Deg2Rad;
                f.Shape = FootprintShape.Ellipse;
                f.Rx = MathF.Max(rx, 0.15f);
                f.Ry = MathF.Max(ry, 0.12f);
                f.Angle = angle;
                f.Strength = 1f;
                break;
            }
            case PenKind.Pencil:
            {
                f.Shape = t > 0.005f ? FootprintShape.Ellipse : FootprintShape.Circle;
                f.Rx = MathF.Max(rLean * (1f + 1.4f * t) + baseR * 8.0f * t, 0.15f);
                f.Ry = MathF.Max(rLean * (1f + 0.5f * t) + baseR * 1.15f * t, 0.15f);
                f.Angle = azimuth;
                float strength = sp.PressureEnabled ? 0.3f + 0.7f * response : 0.85f;
                float shadeFade = t > 0f ? EvalLut(s_shadeFadeLut, t) : 0f;
                f.Strength = Math.Clamp(strength * (1f - 0.82f * shadeFade), 0.16f, 1f);
                break;
            }
            case PenKind.Highlighter:
            {
                float halfShort = sp.Width * 0.16f * widthFactor;
                float a0 = MathF.Max(rLean, 0.5f);
                float b0 = MathF.Max(halfShort, 0.3f);
                float rx, ry, angle;
                if (t <= 0f)
                {
                    rx = a0; ry = b0; angle = HighlighterBaseAngle;
                }
                else
                {
                    float aTarget = MathF.Max(rLean + baseR * 2.0f * t, 0.5f);
                    float bTarget = MathF.Max(halfShort * (1f + 2.4f * t) + baseR * 0.45f * t, 0.3f);
                    BlendOrientedContact(a0, b0, HighlighterBaseAngle, HighlighterCos2, HighlighterSin2, aTarget, bTarget, -cos2Az, -sin2Az, out rx, out ry, out angle);
                }
                f.Shape = FootprintShape.Rect;
                f.Rx = MathF.Max(rx, 0.5f);
                f.Ry = MathF.Max(ry, 0.3f);
                f.Angle = angle;
                f.Strength = sp.PressureEnabled ? 0.45f + 0.55f * response : 0.8f;
                break;
            }
            case PenKind.Brush:
            {
                float bristleEngage = MathF.Min(1f, widthFactor + (1f - widthFactor) * MathF.Min(t * 2.2f, 1f));
                float brushR = r + MathF.Max(0f, baseR - r) * (t * t);
                f.Shape = t > 0.005f ? FootprintShape.Ellipse : FootprintShape.Circle;
                f.Rx = MathF.Max(brushR + baseR * 5.2f * t * bristleEngage, 0.15f);
                float flatBelly = baseR * 0.45f * t * t;
                f.Ry = MathF.Max(MathF.Max(r * (1f - 0.30f * t), flatBelly), 0.15f);
                f.Angle = azimuth;
                f.Strength = 1f;
                break;
            }
            case PenKind.Calligraphy:
            {
                float a0 = MathF.Max(rLean, 0.3f);
                float b0 = MathF.Max(rLean * 0.12f, 0.15f);
                float rx, ry, angle;
                if (t <= 0f)
                {
                    rx = a0; ry = b0; angle = CalligraphyBaseAngle;
                }
                else
                {
                    float aTarget = MathF.Max(rLean + baseR * 3.8f * t, 0.3f);
                    float bTarget = MathF.Max(rLean * 0.12f + baseR * 0.22f * t, 0.15f);
                    BlendOrientedContact(a0, b0, CalligraphyBaseAngle, CalligraphyCos2, CalligraphySin2, aTarget, bTarget, -cos2Az, -sin2Az, out rx, out ry, out angle);
                }
                if (sp.HasTwist && p.Twist >= 0) angle += p.Twist * Deg2Rad;
                f.Shape = FootprintShape.Rect;
                f.Rx = MathF.Max(rx, 0.3f);
                f.Ry = MathF.Max(ry, 0.15f);
                f.Angle = angle;
                f.Strength = 1f;
                break;
            }
            case PenKind.Marker:
            {
                f.Shape = t > 0.005f ? FootprintShape.Ellipse : FootprintShape.Circle;
                f.Rx = MathF.Max(rLean + baseR * 4.0f * t, 0.3f);
                f.Ry = MathF.Max(rLean * (1f - 0.15f * t) + baseR * 0.45f * t, 0.25f);
                f.Angle = azimuth;
                f.Strength = sp.PressureEnabled ? 0.7f + 0.3f * response : 0.85f;
                break;
            }
            case PenKind.Watercolor:
            {
                f.Shape = t > 0.005f ? FootprintShape.Ellipse : FootprintShape.Circle;
                f.Rx = MathF.Max(rLean + baseR * 4.8f * t, 0.5f);
                f.Ry = MathF.Max(rLean * (1f - 0.10f * t) + baseR * 0.65f * t, 0.4f);
                f.Angle = azimuth;
                float pigment = sp.PressureEnabled ? 0.15f + 0.5f * response : 0.4f;
                f.Strength = Math.Clamp(pigment * (1f - 0.35f * t), 0.08f, 1f);
                break;
            }
            default:
                f.Shape = FootprintShape.Circle;
                f.Rx = f.Ry = MathF.Max(r, 0.12f);
                f.Angle = 0f;
                f.Strength = 1f;
                break;
        }
    }

    /// <summary>
    /// Smoothly blends an upright nib's contact shape (a0, b0 at baseAngle) into its tilted contact shape
    /// (aTarget, bTarget at tiltAngle) via 2D symmetric contact tensors (double-angle representation).
    /// Unlike LerpAngle, this is C-infinity smooth across the entire 360° azimuth circle with zero branch-cut
    /// snaps (even at the natural right-handed grip where barrel azimuth is perpendicular to the italic edge),
    /// guarantees Rx is monotonically non-decreasing with tilt, and preserves crisp chisel ratios once tilted.
    /// </summary>
    private static void BlendOrientedContact(
        float a0, float b0, float baseAngle, float cos2Base, float sin2Base,
        float aTarget, float bTarget, float cos2Tilt, float sin2Tilt,
        out float rx, out float ry, out float angle)
    {
        float dUpright = MathF.Max(0f, (a0 * a0 - b0 * b0) * 0.5f);
        float mTarget = (aTarget * aTarget + bTarget * bTarget) * 0.5f;
        float dTarget = MathF.Max(0f, (aTarget * aTarget - bTarget * bTarget) * 0.5f);

        if (dTarget <= dUpright + 1e-6f || dUpright <= 1e-7f)
        {
            rx = aTarget;
            ry = bTarget;
            angle = dTarget > dUpright + 1e-6f ? 0.5f * MathF.Atan2(sin2Tilt, cos2Tilt) : baseAngle;
            return;
        }

        float ratio = dTarget / dUpright;
        float w0;
        if (ratio <= 2f) w0 = 1f;
        else if (ratio >= 4.5f) w0 = 0f;
        else
        {
            float u = (ratio - 2f) * 0.4f;
            w0 = 1f - u * u * (3f - 2f * u);
        }

        float d0 = dUpright * w0;
        float d1 = MathF.Max(0f, dTarget - d0);
        float ux = d0 * cos2Base + d1 * cos2Tilt;
        float vy = d0 * sin2Base + d1 * sin2Tilt;
        float d = MathF.Sqrt(ux * ux + vy * vy);

        rx = MathF.Sqrt(MathF.Max(mTarget + d, a0 * a0));
        ry = MathF.Sqrt(MathF.Max(mTarget - d, b0 * b0));
        angle = d > 1e-6f ? 0.5f * MathF.Atan2(vy, ux) : baseAngle;
    }

    /// <summary>Interpolates between two orientations of a symmetric shape (period π), taking the short way round.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float LerpAngle(float a, float b, float t)
    {
        float d = b - a;
        // Shapes are symmetric under 180° rotation, so reduce to (-π/2, π/2].
        d -= MathF.PI * MathF.Round(d / MathF.PI);
        return a + d * Math.Clamp(t, 0f, 1f);
    }
}

/// <summary>
/// Exponentially smoothed writing speed along a stroke, in page units per millisecond.
/// Used only for the speed-based width fallback; deterministic so it re-renders identically.
/// </summary>
public struct SpeedTracker
{
    private float _speed;
    private bool _hasPrev;
    private float _px, _py;
    private int _pt;

    public float Next(in InkPoint p)
    {
        if (!_hasPrev)
        {
            _hasPrev = true; _px = p.X; _py = p.Y; _pt = p.TimeMs; _speed = 0;
            return 0;
        }
        float dx = p.X - _px, dy = p.Y - _py;
        long dt = Math.Max((long)p.TimeMs - _pt, 1L);
        float inst = MathF.Sqrt(dx * dx + dy * dy) / dt;
        _speed += (inst - _speed) * 0.3f;
        _px = p.X; _py = p.Y; _pt = p.TimeMs;
        return _speed;
    }
}
