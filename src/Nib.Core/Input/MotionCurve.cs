using System;
using System.Runtime.CompilerServices;

namespace Nib.Core.Input;

/// <summary>
/// CSS-style cubic-bezier easing evaluated on the CPU, for motion the compositor can't run (the canvas view is drawn by the
/// ink thread into a swap chain). The control points match the shell's Composition easings in <c>UiAnimator</c>, so a
/// zoom-preset glide on the canvas decelerates exactly like the drawer or popover next to it.
/// </summary>
public readonly struct MotionCurve
{
    /// <summary>Strong ease-out for anything entering or jumping to a new place — the shell's <c>Out</c> token (0.22, 1, 0.36, 1).</summary>
    public static readonly MotionCurve Out = new(0.22f, 1.0f, 0.36f, 1.0f);

    private readonly float _cx, _bx, _ax, _cy, _by, _ay;

    public MotionCurve(float x1, float y1, float x2, float y2)
    {
        x1 = Math.Clamp(x1, 0f, 1f);
        x2 = Math.Clamp(x2, 0f, 1f);
        // Polynomial coefficients of B(s) = ((a·s + b)·s + c)·s for each axis.
        _cx = 3f * x1;
        _bx = 3f * (x2 - x1) - _cx;
        _ax = 1f - _cx - _bx;
        _cy = 3f * y1;
        _by = 3f * (y2 - y1) - _cy;
        _ay = 1f - _cy - _by;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleX(float s) => ((_ax * s + _bx) * s + _cx) * s;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleY(float s) => ((_ay * s + _by) * s + _cy) * s;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleDX(float s) => (3f * _ax * s + 2f * _bx) * s + _cx;

    /// <summary>Eased progress for linear time <paramref name="t"/> in [0, 1]. Allocation-free; ~8 Newton steps worst case.</summary>
    public float Evaluate(float t)
    {
        if (!(t > 0f)) return 0f;
        if (t >= 1f) return 1f;
        // Newton–Raphson on x(s) = t: converges in 2–4 steps for UI curves.
        float s = t;
        for (int i = 0; i < 8; i++)
        {
            float err = SampleX(s) - t;
            if (MathF.Abs(err) < 1e-5f) return SampleY(s);
            float d = SampleDX(s);
            if (MathF.Abs(d) < 1e-6f) break;
            s -= err / d;
        }
        // Bisection fallback for flat-slope regions (x1 or x2 near 0/1).
        float lo = 0f, hi = 1f;
        s = t;
        for (int i = 0; i < 24; i++)
        {
            float x = SampleX(s);
            if (MathF.Abs(x - t) < 1e-5f) break;
            if (x < t) lo = s; else hi = s;
            s = (lo + hi) * 0.5f;
        }
        return SampleY(s);
    }
}
