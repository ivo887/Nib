using System;

namespace Nib.Core.Model;

/// <summary>Widths of two pages side by side.</summary>
public static class SplitMath
{
    /// <summary>Narrowest a page may get, in DIPs.</summary>
    public const double MinPane = 300;

    public static bool Fits(double width) => width >= 2 * MinPane;

    /// <summary>The share of the left page: neither page gets narrower than <see cref="MinPane"/>, and near the middle it snaps there.</summary>
    public static double Clamp(double ratio, double width)
    {
        if (!double.IsFinite(ratio)) ratio = 0.5;
        if (!Fits(width)) return 0.5;
        if (Math.Abs(ratio * width - width / 2) < 10) return 0.5;
        double least = MinPane / width;
        return Math.Clamp(ratio, least, 1 - least);
    }
}
