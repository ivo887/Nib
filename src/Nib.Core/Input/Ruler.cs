using System;
using System.Numerics;

namespace Nib.Core.Input;

/// <summary>
/// The ruler lying on the screen (positions in DIPs). It stays where it is while the page moves under it; strokes that
/// start next to one of its long edges follow that edge.
/// </summary>
/// <param name="Angle">Radians, kept between -90° (exclusive) and 90°, so its numbers are never upside down.</param>
public readonly record struct Ruler(Vector2 Center, float Angle)
{
    public const float HalfWidth = 38f, HalfLength = 520f;
    /// <summary>How far from an edge a stroke may start to follow it: outside the ruler, and on it.</summary>
    public const float ReachOutside = 22f, ReachInside = 14f;

    public Vector2 Along => new(MathF.Cos(Angle), MathF.Sin(Angle));
    public Vector2 Across => new(-MathF.Sin(Angle), MathF.Cos(Angle));
    public Matrix3x2 ToScreen => Matrix3x2.CreateRotation(Angle) * Matrix3x2.CreateTranslation(Center);

    private (float Along, float Across) Local(Vector2 p)
    {
        var d = p - Center;
        return (Vector2.Dot(d, Along), Vector2.Dot(d, Across));
    }

    /// <param name="slop">How far beside the ruler still counts, for fingers.</param>
    public bool Contains(Vector2 p, float slop = 0f)
    {
        var (a, c) = Local(p);
        return MathF.Abs(a) <= HalfLength + slop && MathF.Abs(c) <= HalfWidth + slop;
    }

    /// <summary>-1 for the upper edge, 1 for the lower one, 0 when the point is not next to an edge.</summary>
    public int EdgeAt(Vector2 p)
    {
        var (a, c) = Local(p);
        if (MathF.Abs(a) > HalfLength + 4) return 0;
        float off = MathF.Abs(c) - HalfWidth;
        return off <= ReachOutside && off >= -ReachInside ? MathF.Sign(c) : 0;
    }

    /// <summary>A point on the edge line, <paramref name="gap"/> away from the ruler so that thick ink touches it but doesn't go under it.</summary>
    public Vector2 EdgePoint(int edge, float gap) => Center + Across * (edge * (HalfWidth + gap));

    /// <summary>The nearest point of the line through <paramref name="on"/> in the direction <paramref name="along"/> (length 1).</summary>
    public static Vector2 Project(Vector2 p, Vector2 on, Vector2 along) => on + along * Vector2.Dot(p - on, along);

    /// <summary>Turned about a screen point; close to a multiple of 45° it clicks into place.</summary>
    public Ruler Turned(float by, Vector2 about, bool snap)
    {
        float angle = Angle + by;
        if (snap)
        {
            const float step = MathF.PI / 4;
            float near = MathF.Round(angle / step) * step;
            if (MathF.Abs(angle - near) < 2.5f * MathF.PI / 180f) angle = near;
        }
        // The center goes round by as much as the ruler really turns: resting on a snap angle it stays put.
        var center = about + Vector2.Transform(Center - about, Matrix3x2.CreateRotation(angle - Angle));
        return new Ruler(center, Normalize(angle));
    }

    /// <summary>
    /// Two fingers hold the ruler: it goes where their middle goes and turns with the line between them.
    /// <paramref name="pending"/> keeps the turn that a snap angle still holds back.
    /// </summary>
    public Ruler Follow(Vector2 a0, Vector2 b0, Vector2 a1, Vector2 b1, ref float pending)
    {
        var was = b0 - a0;
        var now = b1 - a1;
        float turn = pending;
        // Fingers side by side say nothing about a direction.
        if (was.LengthSquared() >= 100f && now.LengthSquared() >= 100f) turn += MathF.Atan2(was.X * now.Y - was.Y * now.X, Vector2.Dot(was, now));
        var middle = (a1 + b1) / 2;
        var turned = (this with { Center = Center + middle - (a0 + b0) / 2 }).Turned(turn, middle, snap: true);
        pending = Normalize(turn - Normalize(turned.Angle - Angle));
        return turned;
    }

    /// <summary>The next multiple of 45°, clockwise.</summary>
    public Ruler NextAngle() => this with { Angle = Normalize((MathF.Floor(Angle / (MathF.PI / 4) + 1e-3f) + 1) * (MathF.PI / 4)) };

    /// <summary>Its center stays on the page surface, so it can always be reached.</summary>
    public Ruler Within(float width, float height) => this with
    {
        Center = new Vector2(Math.Clamp(Center.X, MathF.Min(40, width / 2), MathF.Max(width - 40, width / 2)), Math.Clamp(Center.Y, MathF.Min(40, height / 2), MathF.Max(height - 40, height / 2))),
    };

    /// <summary>What the readout shows: 0 is level, counting up counterclockwise like on a protractor.</summary>
    public int Degrees => (int)MathF.Round(-Angle * 180f / MathF.PI) is var d && d < 0 ? d + 180 : d;

    public static float Normalize(float angle)
    {
        if (!float.IsFinite(angle)) return 0f;
        angle %= MathF.PI;
        if (angle > MathF.PI / 2 + 1e-4f) angle -= MathF.PI;
        if (angle <= -MathF.PI / 2 + 1e-4f) angle += MathF.PI;
        return angle;
    }
}
