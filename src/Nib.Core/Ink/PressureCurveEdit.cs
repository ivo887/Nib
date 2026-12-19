using System;
using System.Collections.Generic;

namespace Nib.Core.Ink;

/// <summary>
/// What the pressure curve editor does to a curve: moving, adding and removing control points. Every result is a valid
/// curve (x strictly increasing, the first point at x 0 and the last at x 1) that keeps the pen's calibration.
/// </summary>
public static class PressureCurveEdit
{
    /// <summary>Smallest distance between two points, so that a curve never gets a vertical step.</summary>
    public const float MinGap = 0.03f;
    public const int MaxPoints = 8;

    /// <summary>The same shape, marked as the user's own.</summary>
    public static PressureCurve AsCustom(PressureCurve c) => With(c, c.Points);

    /// <summary>Moves point <paramref name="index"/>. The two ends only move up and down.</summary>
    public static PressureCurve Move(PressureCurve c, int index, float x, float y)
    {
        var p = Copy(c);
        if ((uint)index >= (uint)p.Count || !float.IsFinite(x) || !float.IsFinite(y)) return c;
        if (index == 0) x = 0f;
        else if (index == p.Count - 1) x = 1f;
        else x = Between(x, p[index - 1].X + MinGap, p[index + 1].X - MinGap);
        p[index] = (x, Math.Clamp(y, 0f, 1f));
        return With(c, p);
    }

    /// <summary>Adds a point, or returns the same curve and index -1 when there is no room for one.</summary>
    public static PressureCurve Insert(PressureCurve c, float x, float y, out int index)
    {
        index = -1;
        var p = Copy(c);
        if (p.Count >= MaxPoints || !(x > MinGap) || !(x < 1f - MinGap) || !float.IsFinite(y)) return c;
        int at = 1;
        while (at < p.Count - 1 && p[at].X < x) at++;
        if (p[at].X - p[at - 1].X < 2 * MinGap) return c;
        p.Insert(at, (Between(x, p[at - 1].X + MinGap, p[at].X - MinGap), Math.Clamp(y, 0f, 1f)));
        index = at;
        return With(c, p);
    }

    /// <summary>Removes a point between the ends; the ends always stay.</summary>
    public static PressureCurve Remove(PressureCurve c, int index)
    {
        if (index <= 0 || index >= c.Points.Count - 1) return c;
        var p = Copy(c);
        p.RemoveAt(index);
        return With(c, p);
    }

    /// <summary>The point nearest to (x, y) within the given reach on each axis, or -1.</summary>
    public static int Hit(PressureCurve c, float x, float y, float reachX, float reachY)
    {
        int best = -1;
        float bestDistance = 1f;
        for (int i = 0; i < c.Points.Count; i++)
        {
            float dx = (c.Points[i].X - x) / reachX, dy = (c.Points[i].Y - y) / reachY;
            float d = dx * dx + dy * dy;
            if (d <= bestDistance) { bestDistance = d; best = i; }
        }
        return best;
    }

    // The neighbors can sit closer than two gaps (the built-in curves, an older file): then the middle is all there is.
    private static float Between(float x, float lo, float hi) => lo <= hi ? Math.Clamp(x, lo, hi) : (lo + hi) * 0.5f;

    private static List<(float X, float Y)> Copy(PressureCurve c) => new(c.Points);

    private static PressureCurve With(PressureCurve c, IReadOnlyList<(float X, float Y)> points) =>
        new(PressureCurveKind.Custom, points, c.InputMin, c.InputMax);
}
