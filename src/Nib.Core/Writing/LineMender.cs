using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Nib.Core.Writing;

/// <summary>
/// Puts right what Windows gets wrong about the lines of a page: signs and letters it took for drawings join the line they
/// stand on, and a line cut in two (often at a small raised or lowered part of a formula) becomes one again.
/// </summary>
public static class LineMender
{
    private sealed class Line
    {
        public required List<int> Strokes;
        public LineFrame Frame;
        public Vector2 Min, Max;
    }

    /// <param name="ink">The points of every stroke.</param>
    /// <param name="lines">The strokes of each line. Strokes in none of them were taken for drawings.</param>
    public static List<List<int>> Mend(IReadOnlyList<Vector2[]> ink, IEnumerable<IReadOnlyList<int>> lines)
    {
        var boxes = ink.Select(s => LetterImage.Box(s)).ToArray();
        var all = new List<Line>();
        var used = new bool[ink.Count];
        foreach (var l in lines)
        {
            var strokes = l.Where(i => !used[i]).ToList();
            if (strokes.Count == 0) continue;
            foreach (int i in strokes) used[i] = true;
            all.Add(Measure(new Line { Strokes = strokes }, ink, boxes));
        }

        for (bool again = true; again;)
        {
            again = false;
            for (int a = 0; a < all.Count && !again; a++)
                for (int b = 0; b < all.Count; b++)
                {
                    if (a == b || all[a].Strokes.Count < all[b].Strokes.Count || !OneLine(all[a], all[b])) continue;
                    all[a].Strokes.AddRange(all[b].Strokes);
                    Measure(all[a], ink, boxes);
                    all.RemoveAt(b);
                    again = true;
                    break;
                }
        }

        for (int i = 0; i < ink.Count; i++)
        {
            if (used[i]) continue;
            var (min, max) = boxes[i];
            Line? best = null;
            float nearest = float.MaxValue;
            foreach (var l in all)
            {
                float h = l.Frame.Height, foot = l.Frame.BaseAt((min.X + max.X) / 2), y = (min.Y + max.Y) / 2;
                if (max.Y - min.Y > 2.4f * h || max.X - min.X > 2.6f * h) continue; // a drawing, or a line under the words
                if (y > foot + 0.35f * h || y < foot - 1.5f * h) continue;
                if (max.X - min.X > 1.3f * h && y > foot - 0.1f * h) continue;
                float gap = MathF.Max(0, MathF.Max(l.Min.X - max.X, min.X - l.Max.X));
                float off = MathF.Abs(y - foot + 0.5f * h) / h + gap / h; // in letters, so a small line near by doesn't win
                if (gap < 1.5f * h && off < nearest) { nearest = off; best = l; }
            }
            best?.Strokes.Add(i);
        }
        foreach (var l in all) l.Strokes.Sort(); // as they were written
        return all.Select(l => l.Strokes).ToList();
    }

    private static Line Measure(Line l, IReadOnlyList<Vector2[]> ink, (Vector2 Min, Vector2 Max)[] boxes)
    {
        l.Frame = LineFrame.Of(l.Strokes.Select(i => ink[i]).ToArray());
        (l.Min, l.Max) = (new(float.MaxValue), new(float.MinValue));
        foreach (int i in l.Strokes) { l.Min = Vector2.Min(l.Min, boxes[i].Min); l.Max = Vector2.Max(l.Max, boxes[i].Max); }
        return l;
    }

    private static bool OneLine(Line a, Line b)
    {
        float h = a.Frame.Height, x = (b.Min.X + b.Max.X) / 2, foot = a.Frame.BaseAt(Math.Clamp(x, a.Min.X, a.Max.X));
        float gap = MathF.Max(a.Min.X - b.Max.X, b.Min.X - a.Max.X), other = b.Frame.BaseAt(x);
        if (b.Strokes.Count <= 12 && b.Frame.Height < 1.2f * h && gap < 0.8f * h && b.Max.X - b.Min.X < 9 * h)
        {
            // A small part a little higher or lower.
            float y = (b.Min.Y + b.Max.Y) / 2;
            if (y < foot + 0.3f * h && y > foot - 1.45f * h) return true;
        }
        // The rest of the line, further right or left.
        return gap > -0.5f * h && gap < 3 * h && MathF.Abs(other - foot) < 0.45f * h && b.Frame.Height < 1.8f * h && h < 1.8f * b.Frame.Height;
    }
}
