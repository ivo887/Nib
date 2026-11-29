using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

/// <summary>
/// Filled areas (bucket fill, filled shapes) are stored as ordinary <see cref="Stroke"/>s flagged <see cref="StrokeFlags.Fill"/>,
/// so undo, selection, move, recolor, autosave and export treat them like ink. Their points are one or more closed contours,
/// one after the other; <see cref="InkPoint.TimeMs"/> is the contour index (0 is the outline, higher ones are holes).
/// The outline winds positively and holes negatively, so the non-zero fill rule cuts the holes out.
/// Fills have no width and paint underneath the ink, like the highlighter.
/// </summary>
public static class FillShape
{
    /// <summary>Makes a fill stroke from contours built by <see cref="RegionFill"/> or <see cref="FromPolygon"/>.</summary>
    public static Stroke Create(long id, long z, uint color, InkPoint[] contours) =>
        new(id, z, PenKind.Ballpoint, color, 0f, PenDynamics.Default, StrokeFlags.Fill, contours);

    /// <summary>One positively wound contour from a closed outline (a snapped rectangle, ellipse, ...). Empty if it has under 3 points.</summary>
    public static InkPoint[] FromPolygon(ReadOnlySpan<Vector2> outline)
    {
        int n = outline.Length;
        // A closed outline usually repeats its first point at the end: drop it.
        while (n > 1 && Vector2.DistanceSquared(outline[n - 1], outline[0]) < 1e-6f) n--;
        if (n < 3) return Array.Empty<InkPoint>();
        double area = 0;
        for (int i = 0, j = n - 1; i < n; j = i++)
            area += (double)outline[j].X * outline[i].Y - (double)outline[i].X * outline[j].Y;
        var pts = new InkPoint[n];
        for (int i = 0; i < n; i++)
        {
            var v = outline[area >= 0 ? i : n - 1 - i];
            pts[i] = new InkPoint(v.X, v.Y, 1f, 0f, 0f, -1f, 0);
        }
        return pts;
    }

    /// <summary>Length of the contour that starts at <paramref name="start"/> (contours are runs of equal <see cref="InkPoint.TimeMs"/>).</summary>
    public static int ContourLength(ReadOnlySpan<InkPoint> pts, int start)
    {
        int i = start + 1;
        while (i < pts.Length && pts[i].TimeMs == pts[start].TimeMs) i++;
        return i - start;
    }

    /// <summary>Twice the signed area of a contour (positive = the orientation the geometry builder emits).</summary>
    public static double SignedArea2(ReadOnlySpan<InkPoint> pts, int start, int count)
    {
        double a = 0;
        for (int k = 0, j = count - 1; k < count; j = k++)
        {
            ref readonly var p = ref pts[start + j];
            ref readonly var q = ref pts[start + k];
            a += (double)p.X * q.Y - (double)q.X * p.Y;
        }
        return a;
    }

    /// <summary>True when (x, y) is inside the filled area (inside the outline and not in a hole).</summary>
    public static bool Contains(Stroke fill, float x, float y)
    {
        if (!fill.IsFill || !fill.Bounds.Contains(x, y)) return false;
        var pts = fill.Points;
        bool inside = false;
        int start = 0;
        for (int i = 1; i <= pts.Length; i++)
        {
            if (i < pts.Length && pts[i].TimeMs == pts[start].TimeMs) continue;
            int count = i - start;
            if (count >= 3)
            {
                for (int k = 0, j = count - 1; k < count; j = k++)
                {
                    ref readonly var a = ref pts[start + k];
                    ref readonly var b = ref pts[start + j];
                    if ((a.Y > y) == (b.Y > y)) continue;
                    float xCross = a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
                    if (x < xCross) inside = !inside;
                }
            }
            start = i;
        }
        return inside;
    }

    /// <summary>Distance from (x, y) to the nearest edge of any contour.</summary>
    public static float EdgeDistance(Stroke fill, float x, float y)
    {
        var pts = fill.Points;
        double best = double.PositiveInfinity;
        int start = 0;
        for (int i = 1; i <= pts.Length; i++)
        {
            if (i < pts.Length && pts[i].TimeMs == pts[start].TimeMs) continue;
            int count = i - start;
            for (int k = 0, j = count - 1; k < count; j = k++)
            {
                ref readonly var a = ref pts[start + j];
                ref readonly var b = ref pts[start + k];
                double d = Stroke.SegmentDistanceSquared(x, y, a.X, a.Y, b.X, b.Y);
                if (d < best) best = d;
            }
            start = i;
        }
        return (float)Math.Sqrt(best);
    }

    /// <summary>Outline of contour 0 as plain points (tests and hit previews).</summary>
    public static List<Vector2> Outline(Stroke fill)
    {
        var list = new List<Vector2>();
        var pts = fill.Points;
        for (int i = 0; i < pts.Length && pts[i].TimeMs == pts[0].TimeMs; i++) list.Add(new Vector2(pts[i].X, pts[i].Y));
        return list;
    }
}
