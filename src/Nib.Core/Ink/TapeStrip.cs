using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

/// <summary>
/// A strip of tape that hides what is under it until it is tapped. It is stored as a filled contour with
/// <see cref="StrokeFlags.Tape"/>, so it moves, erases, saves and undoes like any other ink.
/// </summary>
public static class TapeStrip
{
    public const float MinLength = 10f;

    /// <summary>The colors offered for tape.</summary>
    public static readonly uint[] Colors = { 0xFFFFE08A, 0xFFFFB8A8, 0xFFF7B4DC, 0xFFC9B8FF, 0xFFA9D4FF, 0xFFA6E3D7, 0xFFC4E8A4, 0xFFD5D8E0 };

    /// <summary>Where a strip pulled from <paramref name="a"/> to <paramref name="b"/> ends: almost level or upright strips become exactly that.</summary>
    public static Vector2 SnapEnd(Vector2 a, Vector2 b)
    {
        var d = b - a;
        float ax = MathF.Abs(d.X), ay = MathF.Abs(d.Y);
        if (ay < ax * 0.12f) return new Vector2(b.X, a.Y);
        if (ax < ay * 0.12f) return new Vector2(a.X, b.Y);
        return b;
    }

    /// <summary>The outline: straight sides and small teeth at both ends, like tape torn off a dispenser. Empty when it is too short.</summary>
    public static InkPoint[] Outline(Vector2 a, Vector2 b, float width)
    {
        b = SnapEnd(a, b);
        float length = Vector2.Distance(a, b);
        if (!(length >= MinLength) || !(width > 0f)) return Array.Empty<InkPoint>();
        var along = (b - a) / length;
        var side = new Vector2(-along.Y, along.X) * (width / 2f);
        int teeth = Math.Clamp((int)MathF.Round(width / 5f), 2, 16);
        float depth = MathF.Min(2.2f, length * 0.1f);
        var poly = new List<Vector2>(4 * teeth + 4);
        for (int i = 0; i <= 2 * teeth; i++) poly.Add(a + side - side * (i / (float)teeth) + along * ((i & 1) == 0 ? 0f : depth));
        for (int i = 0; i <= 2 * teeth; i++) poly.Add(b - side + side * (i / (float)teeth) - along * ((i & 1) == 0 ? 0f : depth));
        return FillShape.FromPolygon(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(poly));
    }

    public static Stroke? Create(long id, long z, uint color, Vector2 a, Vector2 b, float width)
    {
        var outline = Outline(a, b, width);
        return outline.Length < 3 ? null
            : new Stroke(id, z, PenKind.Ballpoint, color | 0xFF000000u, 0f, PenDynamics.Default, StrokeFlags.Fill | StrokeFlags.Tape, outline);
    }
}
