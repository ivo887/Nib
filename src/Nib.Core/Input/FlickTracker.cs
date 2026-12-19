using System;

namespace Nib.Core.Input;

/// <summary>Speed of a drag at the moment it is let go, from its last samples, and where its momentum would carry it.</summary>
public sealed class FlickTracker
{
    private const int Size = 8;
    private const double WindowMs = 80;
    private readonly (double X, double Y, double Ms)[] _samples = new (double, double, double)[Size];
    private int _count;

    public void Reset() => _count = 0;

    public void Add(double x, double y, double ms) => _samples[_count++ % Size] = (x, y, ms);

    /// <summary>Units per second over the last moments before <paramref name="nowMs"/>. Zero when the pointer had come to rest.</summary>
    public (double X, double Y) Velocity(double nowMs)
    {
        if (_count < 2) return (0, 0);
        var last = _samples[(_count - 1) % Size];
        if (nowMs - last.Ms > WindowMs) return (0, 0);
        var first = last;
        for (int i = _count - 2; i >= Math.Max(0, _count - Size); i--)
        {
            var s = _samples[i % Size];
            if (nowMs - s.Ms > WindowMs) break;
            first = s;
        }
        double seconds = (last.Ms - first.Ms) / 1000;
        return seconds < 0.004 ? (0, 0) : ((last.X - first.X) / seconds, (last.Y - first.Y) / seconds);
    }

    /// <summary>How far something thrown at this speed glides before it stops (the same decay as a scrolling page).</summary>
    public static double Project(double velocity, double rate = 0.998) => velocity / 1000 * rate / (1 - rate);
}
