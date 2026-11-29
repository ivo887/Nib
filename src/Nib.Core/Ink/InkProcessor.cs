using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nib.Core.Ink;

/// <summary>A raw digitizer sample in page units, straight from the pointer event.</summary>
public struct RawSample
{
    public float X, Y;
    public float Pressure;
    public float TiltX, TiltY;
    public float Twist;
    /// <summary>Microseconds (PointerPoint.Timestamp).</summary>
    public ulong TimestampUs;

    public RawSample(float x, float y, float pressure, float tiltX, float tiltY, float twist, ulong timestampUs)
    {
        X = x; Y = y; Pressure = pressure; TiltX = tiltX; TiltY = tiltY; Twist = twist; TimestampUs = timestampUs;
    }
}

/// <summary>
/// One-Euro filter (Casiez et al., 2012): heavy smoothing when the pen is slow (kills jitter),
/// almost none when it is fast (no visible lag). Allocation-free.
/// </summary>
public struct OneEuroFilter
{
    private const float TwoPi = 2f * MathF.PI;
    private float _minCutoff, _beta, _dCutoff;
    private float _x, _dx;
    private bool _init;

    public OneEuroFilter(float minCutoff, float beta, float dCutoff = 1f)
    {
        _minCutoff = float.IsFinite(minCutoff) && minCutoff > 0f ? minCutoff : 1f;
        _beta = float.IsFinite(beta) && beta >= 0f ? beta : 0f;
        _dCutoff = float.IsFinite(dCutoff) && dCutoff > 0f ? dCutoff : 1f;
        _x = _dx = 0; _init = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Filter(float value, float dtSeconds)
    {
        if (!float.IsFinite(value)) return _init ? _x : 0f;
        if (_minCutoff <= 0f) return value;
        if (!_init) { _init = true; _x = value; _dx = 0; return value; }
        dtSeconds = float.IsFinite(dtSeconds) ? MathF.Max(dtSeconds, 1e-4f) : 1e-4f;
        float dx = (value - _x) / dtSeconds;
        _dx += Alpha(_dCutoff, dtSeconds) * (dx - _dx);
        float cutoff = _minCutoff + _beta * MathF.Abs(_dx);
        _x += Alpha(cutoff, dtSeconds) * (value - _x);
        return _x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Alpha(float cutoff, float dt)
    {
        float r = TwoPi * cutoff * dt;
        return r / (1f + r);
    }
}

/// <summary>
/// Converts raw samples into stored points for the active stroke: stabilizer (One-Euro on position,
/// light smoothing on pressure and tilt), duplicate removal, and capability detection.
/// Runs on the ink thread inside the input handler; a few dozen flops per sample.
/// </summary>
public sealed class InkProcessor
{
    private OneEuroFilter _fx, _fy;
    private float _pressure, _tiltX, _tiltY, _twist;
    private ulong _t0, _lastT;
    private ulong _cachedDtUs = ulong.MaxValue;
    private float _cachedPressureAlpha = 0.65f, _cachedTiltAlpha = 0.35f, _cachedTwistAlpha = 0.35f;
    private bool _active;
    private InkPoint _last;
    private RawSample _lastRaw;
    private bool _sawPressureVariation, _sawTilt, _sawTwist;
    private float _firstPressure;
    private StrokeFlags _baseFlags;
    private readonly List<InkPoint> _points = new(512);

    public IReadOnlyList<InkPoint> Points => _points;
    /// <summary>Allocation-free view of the points written so far (valid until the next Add/Begin).</summary>
    public ReadOnlySpan<InkPoint> PointSpan => CollectionsMarshal.AsSpan(_points);
    public InkPoint Last => _last;
    public int Count => _points.Count;
    public bool IsActive => _active;
    /// <summary>True after <see cref="ReplacePoints"/>: the stroke was snapped to a shape and no longer takes raw samples.</summary>
    public bool Frozen { get; private set; }

    /// <summary>True once the device has shown real (varying) pressure during this stroke.</summary>
    public bool SawPressureVariation => _sawPressureVariation;
    public bool SawTilt => _sawTilt;
    public bool SawTwist => _sawTwist;

    /// <summary>
    /// Flags for the stroke being written. Pressure handling is fixed at <see cref="Begin"/> (so the live
    /// stroke and the committed stroke look identical); tilt and twist switch on as soon as the pen reports
    /// them, which is safe because earlier zero-tilt samples render the same either way.
    /// </summary>
    public StrokeFlags Flags
    {
        get
        {
            var f = _baseFlags;
            if (_sawTilt) f |= StrokeFlags.HasTilt;
            if (_sawTwist) f |= StrokeFlags.HasTwist;
            return f;
        }
    }

    /// <summary>
    /// Decides pressure handling for a new stroke from what is known about the device: a pen that reports
    /// anything other than the Windows "no pressure" value of 0.5 is treated as pressure-capable.
    /// </summary>
    public static StrokeFlags BaseFlagsFor(bool isPen, bool deviceKnownPressureCapable, float firstPressure)
    {
        bool pressure = isPen && (deviceKnownPressureCapable || (firstPressure > 0f && firstPressure != 0.5f));
        return pressure ? StrokeFlags.HasPressure : StrokeFlags.SpeedWidth;
    }

    /// <summary>Starts a stroke. <paramref name="stabilizer"/> 0 = raw, 1 = strongest smoothing.</summary>
    public void Begin(in RawSample s, float stabilizer, StrokeFlags baseFlags)
    {
        stabilizer = float.IsFinite(stabilizer) ? Math.Clamp(stabilizer, 0f, 1f) : 0f;
        // Position is in page units: min cutoff in Hz, beta in 1/(units/s).
        float minCutoff = Lerp(25f, 1.2f, stabilizer);
        float beta = Lerp(0.05f, 0.006f, stabilizer);
        _fx = new OneEuroFilter(minCutoff, beta);
        _fy = new OneEuroFilter(minCutoff, beta);
        _points.Clear();
        Frozen = false;
        _t0 = _lastT = s.TimestampUs;
        _pressure = float.IsFinite(s.Pressure) ? Math.Clamp(s.Pressure, 0f, 1f) : 0.5f;
        _tiltX = float.IsFinite(s.TiltX) ? s.TiltX : 0f;
        _tiltY = float.IsFinite(s.TiltY) ? s.TiltY : 0f;
        _twist = float.IsFinite(s.Twist) && s.Twist >= 0f ? ((s.Twist % 360f) + 360f) % 360f : -1f;
        _firstPressure = _pressure;
        _sawPressureVariation = false;
        _sawTilt = _tiltX != 0 || _tiltY != 0;
        _sawTwist = _twist > 0f;
        _active = true;
        _lastRaw = s;
        _baseFlags = baseFlags & (StrokeFlags.HasPressure | StrokeFlags.SpeedWidth);
        float sx = float.IsFinite(s.X) ? s.X : 0f, sy = float.IsFinite(s.Y) ? s.Y : 0f;
        var p = new InkPoint(_fx.Filter(sx, 0), _fy.Filter(sy, 0), _pressure, _tiltX, _tiltY, _twist, 0);
        _points.Add(p);
        _last = p;
    }

    /// <summary>Adds a sample; returns false if it was a duplicate and dropped.</summary>
    public bool Add(in RawSample s)
    {
        if (!_active || Frozen) return false;
        if (!float.IsFinite(s.X) || !float.IsFinite(s.Y)) return false;
        if (s.TimestampUs < _lastT) return false; // out-of-order duplicate
        ulong dtUs = s.TimestampUs - _lastT;
        float dt = dtUs * 1e-6f;
        _lastT = s.TimestampUs;
        _lastRaw = s;

        float rawPressure = float.IsFinite(s.Pressure) ? Math.Clamp(s.Pressure, 0f, 1f) : _pressure;
        float rawTiltX = float.IsFinite(s.TiltX) ? s.TiltX : _tiltX;
        float rawTiltY = float.IsFinite(s.TiltY) ? s.TiltY : _tiltY;

        if (!_sawPressureVariation && MathF.Abs(rawPressure - _firstPressure) > 0.002f) _sawPressureVariation = true;
        if (!_sawTilt && (rawTiltX != 0 || rawTiltY != 0)) _sawTilt = true;
        if (!_sawTwist && float.IsFinite(s.Twist) && s.Twist > 0f) _sawTwist = true;

        float x = _fx.Filter(s.X, dt);
        float y = _fy.Filter(s.Y, dt);
        // Time-based exponential smoothing on pressure (5 ms time constant), tilt (18 ms), and barrel twist (14 ms)
        // so 60 Hz, 120 Hz, and 240 Hz digitizers share identical physical response without quantization stair-steps.
        float pressureAlpha, tiltAlpha, twistAlpha;
        if (dtUs == _cachedDtUs)
        {
            pressureAlpha = _cachedPressureAlpha;
            tiltAlpha = _cachedTiltAlpha;
            twistAlpha = _cachedTwistAlpha;
        }
        else if (dtUs == 0)
        {
            pressureAlpha = 0.65f;
            tiltAlpha = 0.35f;
            twistAlpha = 0.35f;
        }
        else
        {
            pressureAlpha = 1f - MathF.Exp(dt * -200f);
            tiltAlpha = 1f - MathF.Exp(dt * (-1f / 0.018f));
            twistAlpha = 1f - MathF.Exp(dt * (-1f / 0.014f));
            _cachedDtUs = dtUs;
            _cachedPressureAlpha = pressureAlpha;
            _cachedTiltAlpha = tiltAlpha;
            _cachedTwistAlpha = twistAlpha;
        }
        _pressure += (rawPressure - _pressure) * pressureAlpha;
        _tiltX += (rawTiltX - _tiltX) * tiltAlpha;
        _tiltY += (rawTiltY - _tiltY) * tiltAlpha;

        float outTwist = -1f;
        if (float.IsFinite(s.Twist) && s.Twist >= 0f)
        {
            float rawTwist = s.Twist < 360f ? s.Twist : (s.Twist % 360f);
            if (_twist < 0f) _twist = rawTwist;
            else
            {
                float delta = rawTwist - _twist;
                if (delta > 180f) delta -= 360f;
                else if (delta < -180f) delta += 360f;
                float nt = _twist + delta * twistAlpha;
                if (nt < 0f) nt += 360f;
                else if (nt >= 360f) nt -= 360f;
                _twist = nt;
            }
            outTwist = _twist;
        }

        float dx = x - _last.X, dy = y - _last.Y;
        float absTw = MathF.Abs(outTwist - _last.Twist);
        float twistDiff = outTwist >= 0f && _last.Twist >= 0f ? MathF.Min(absTw, 360f - absTw) : absTw;
        if (dx * dx + dy * dy < 0.0004f
            && MathF.Abs(_pressure - _last.Pressure) < 0.004f
            && MathF.Abs(_tiltX - _last.TiltX) < 0.25f
            && MathF.Abs(_tiltY - _last.TiltY) < 0.25f
            && twistDiff < 0.25f) return false;

        var p = new InkPoint(x, y, Math.Clamp(_pressure, 0f, 1f), _tiltX, _tiltY, outTwist, (int)((s.TimestampUs - _t0) / 1000));
        _points.Add(p);
        _last = p;
        return true;
    }

    /// <summary>Ends the stroke, adding the raw pen-up position if the filter lagged behind it.</summary>
    public InkPoint[] End()
    {
        if (!_active) return _points.ToArray();
        _active = false;
        float dx = _lastRaw.X - _last.X, dy = _lastRaw.Y - _last.Y;
        if (!Frozen && _points.Count > 1 && float.IsFinite(_lastRaw.X) && float.IsFinite(_lastRaw.Y) && dx * dx + dy * dy > 0.01f)
        {
            var p = _last;
            p.X = _lastRaw.X; p.Y = _lastRaw.Y;
            p.TimeMs = (int)((_lastRaw.TimestampUs - _t0) / 1000) + 1;
            _points.Add(p);
            _last = p;
        }
        return _points.ToArray();
    }

    /// <summary>
    /// Replaces everything written so far (used to snap the stroke to a clean shape). The stroke is frozen: later raw
    /// samples are ignored, but it can be replaced again (a snapped line follows the pen until it lifts).
    /// </summary>
    public void ReplacePoints(ReadOnlySpan<InkPoint> pts)
    {
        if (!_active || pts.Length == 0) return;
        _points.Clear();
        for (int i = 0; i < pts.Length; i++) _points.Add(pts[i]);
        _last = pts[^1];
        Frozen = true;
    }

    public void Cancel()
    {
        _active = false;
        Frozen = false;
        _sawPressureVariation = false;
        _sawTilt = false;
        _sawTwist = false;
        _baseFlags = 0;
        _last = default;
        _points.Clear();
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
