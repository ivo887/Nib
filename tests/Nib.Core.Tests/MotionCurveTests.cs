using System;
using Nib.Core.Input;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>The CPU cubic-bezier that drives canvas view glides must match the shell's Composition "Out" easing.</summary>
public class MotionCurveTests
{
    [Fact]
    public void Endpoints_AreExact_AndOutOfRangeClamps()
    {
        var c = MotionCurve.Out;
        Assert.Equal(0f, c.Evaluate(0f));
        Assert.Equal(1f, c.Evaluate(1f));
        Assert.Equal(0f, c.Evaluate(-0.5f));
        Assert.Equal(1f, c.Evaluate(1.5f));
        Assert.Equal(0f, c.Evaluate(float.NaN));
    }

    [Fact]
    public void Out_IsMonotonic_AndStrongerThanEaseOutCubic()
    {
        var c = MotionCurve.Out;
        float prev = 0f;
        for (int i = 1; i <= 1000; i++)
        {
            float t = i / 1000f;
            float y = c.Evaluate(t);
            Assert.True(y >= prev - 1e-5f, $"not monotonic at t={t}");
            Assert.InRange(y, 0f, 1.00001f);
            prev = y;
        }
        // The old canvas curve was ease-out-cubic; the shell token front-loads more of the travel (feels faster at equal ms).
        float cubic = 1f - MathF.Pow(1f - 0.2f, 3f);
        Assert.True(c.Evaluate(0.2f) > cubic);
    }

    [Theory]
    // Reference values for cubic-bezier(0.22, 1, 0.36, 1), computed with a double-precision bisection solver.
    [InlineData(0.1f, 0.4011f)]
    [InlineData(0.25f, 0.7649f)]
    [InlineData(0.5f, 0.9614f)]
    [InlineData(0.75f, 0.9969f)]
    public void Out_MatchesReferenceCurve(float t, float expected)
    {
        Assert.Equal(expected, MotionCurve.Out.Evaluate(t), 3);
    }

    [Fact]
    public void Linear_ControlPoints_AreIdentity()
    {
        var lin = new MotionCurve(0f, 0f, 1f, 1f);
        for (int i = 0; i <= 20; i++)
        {
            float t = i / 20f;
            Assert.Equal(t, lin.Evaluate(t), 4);
        }
    }

    [Fact]
    public void FlatSlopeCurves_StillConverge()
    {
        // x1 = 0 makes dx/ds = 0 at s = 0, where Newton alone stalls: the bisection fallback must take over.
        var c = new MotionCurve(0f, 0.9f, 1f, 0.1f);
        for (int i = 0; i <= 100; i++)
        {
            float y = c.Evaluate(i / 100f);
            Assert.True(float.IsFinite(y));
            Assert.InRange(y, -0.001f, 1.001f);
        }
    }

    [Fact]
    public void Glide_ViewInterpolation_DeceleratesAndLandsExactly()
    {
        var from = new ViewState(1f, 0f, 0f);
        var to = new ViewState(1f, 0f, -900f);
        var mid = ViewState.Interpolate(from, to, 400, 300, MotionCurve.Out.Evaluate(0.5f));
        Assert.InRange(mid.OffsetY, -900f, -800f); // past 90 % of the way at half time: decelerating glide
        var end = ViewState.Interpolate(from, to, 400, 300, MotionCurve.Out.Evaluate(1f));
        Assert.Equal(to, end);
    }
}
