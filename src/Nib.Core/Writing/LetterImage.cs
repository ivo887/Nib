using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Writing;

/// <summary>Where a line of writing runs and how tall its letters are.</summary>
public readonly record struct LineFrame(float Height, float Base, float Slope)
{
    public float BaseAt(float x) => Base + Slope * x;

    /// <summary>Measured on the strokes of one line. <see cref="Height"/> is the middle height of all but the small marks.</summary>
    public static LineFrame Of(IReadOnlyList<Vector2[]> strokes)
    {
        var boxes = new List<(float X, float Top, float Bottom)>(strokes.Count);
        float tallest = 0;
        foreach (var s in strokes)
        {
            if (s.Length == 0) continue;
            var (min, max) = LetterImage.Box(s);
            boxes.Add(((min.X + max.X) / 2, min.Y, max.Y));
            tallest = MathF.Max(tallest, max.Y - min.Y);
        }
        if (boxes.Count == 0) return new LineFrame(16, 0, 0);
        float widest = 0;
        foreach (var s in strokes) if (s.Length > 0) { var (min, max) = LetterImage.Box(s); widest = MathF.Max(widest, max.X - min.X); }
        boxes.RemoveAll(b => b.Bottom - b.Top < 0.28f * tallest && boxes.Count > 1);
        if (boxes.Count == 0) return new LineFrame(MathF.Max(4, 0.6f * widest), 0, 0);
        var h = new List<float>();
        foreach (var b in boxes) h.Add(b.Bottom - b.Top);
        h.Sort();
        float height = MathF.Max(3, h[h.Count / 2]);

        // The line through the feet of the letters, without those that hang below it.
        float slope = 0, at = Middle(boxes, 0);
        if (boxes.Count >= 6)
            for (int round = 0; round < 3; round++)
            {
                double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                foreach (var b in boxes)
                {
                    if (MathF.Abs(b.Bottom - at - slope * b.X) > (round == 0 ? 0.7f : 0.35f) * height) continue;
                    n++; sx += b.X; sy += b.Bottom; sxx += (double)b.X * b.X; sxy += (double)b.X * b.Bottom;
                }
                double det = n * sxx - sx * sx;
                if (n < 5 || det < n * n * height * height) break; // too short to tell a slope
                slope = Math.Clamp((float)((n * sxy - sx * sy) / det), -0.2f, 0.2f);
                at = Middle(boxes, slope);
            }
        return new LineFrame(height, at, slope);

        static float Middle(List<(float X, float Top, float Bottom)> boxes, float slope)
        {
            var v = new List<float>();
            foreach (var b in boxes) v.Add(b.Bottom - slope * b.X);
            v.Sort();
            return v[v.Count / 2];
        }
    }
}

/// <summary>
/// What the letter model sees of some strokes: how much ink runs in each of four directions in every part of their box, and
/// the size and place of the box on the line. The order and direction the strokes were drawn in make no difference.
/// </summary>
public static class LetterImage
{
    public const int Grid = 12, Directions = 4, Extra = 8, Size = Grid * Grid * Directions + Extra;

    public static (Vector2 Min, Vector2 Max) Box(ReadOnlySpan<Vector2> p)
    {
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var v in p) { min = Vector2.Min(min, v); max = Vector2.Max(max, v); }
        return (min, max);
    }

    public static void Make(ReadOnlySpan<Vector2[]> strokes, LineFrame line, Span<float> image)
    {
        image.Clear();
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var s in strokes) { var (a, b) = Box(s); min = Vector2.Min(min, a); max = Vector2.Max(max, b); }
        float h = line.Height, w = max.X - min.X, t = max.Y - min.Y;
        // Small marks stay small: a comma must not look like a 1.
        float size = MathF.Max(MathF.Max(w, t), 0.5f * h);
        var middle = (min + max) / 2;
        float scale = (Grid - 2) / size, ink = 0;
        foreach (var s in strokes)
        {
            if (s.Length == 1 || s.Length > 0 && Box(s) is var (a, b) && Vector2.Distance(a, b) < 0.06f * h)
            {
                // A dot has no direction.
                for (int d = 0; d < Directions; d++) Splat(image, (s[0] - middle) * scale, d, 0.25f);
                ink += 1;
                continue;
            }
            for (int i = 1; i < s.Length; i++)
            {
                Vector2 from = (s[i - 1] - middle) * scale, step = (s[i] - middle) * scale - from;
                float length = step.Length();
                if (length < 1e-4f) continue;
                // Direction as shares of the two nearest of level, falling, upright and rising.
                float x = MathF.Abs(step.X), y = MathF.Abs(step.Y), lean = MathF.Min(x, y) / MathF.Max(x, y);
                int straight = x >= y ? 0 : 2, diagonal = step.X * step.Y >= 0 ? 1 : 3;
                float share = lean < 0.41421356f ? lean * 1.2071068f : 1 - (1 - lean) * 0.8535534f;
                int parts = (int)(length * 2) + 1;
                float each = length / parts;
                for (int k = 0; k < parts; k++)
                {
                    var at = from + step * ((k + 0.5f) / parts);
                    Splat(image, at, straight, each * (1 - share));
                    Splat(image, at, diagonal, each * share);
                }
                ink += length;
            }
        }
        for (int i = 0; i < Size - Extra; i++) image[i] = image[i] / (image[i] + 0.6f) * 1.6f; // going over it again adds little
        var e = image[(Size - Extra)..];
        float foot = line.BaseAt(middle.X);
        e[0] = MathF.Min(3, w / h);
        e[1] = MathF.Min(3, t / h);
        e[2] = Math.Clamp((max.Y - foot) / h, -2, 2);
        e[3] = Math.Clamp((min.Y - foot) / h, -3, 1);
        e[4] = strokes.Length == 1 ? 1 : 0;
        e[5] = strokes.Length == 2 ? 1 : 0;
        e[6] = MathF.Min(3, ink / (4f * (Grid - 2)));
        e[7] = w / MathF.Max(0.1f * h, w + t);
    }

    private static void Splat(Span<float> image, Vector2 at, int direction, float amount)
    {
        float x = Math.Clamp(at.X + Grid / 2f - 0.5f, 0, Grid - 1.001f), y = Math.Clamp(at.Y + Grid / 2f - 0.5f, 0, Grid - 1.001f);
        int ix = (int)x, iy = (int)y;
        float fx = x - ix, fy = y - iy;
        int i = (iy * Grid + ix) * Directions + direction;
        image[i] += amount * (1 - fx) * (1 - fy);
        image[i + Directions] += amount * fx * (1 - fy);
        image[i + Grid * Directions] += amount * (1 - fx) * fy;
        image[i + (Grid + 1) * Directions] += amount * fx * fy;
    }
}
