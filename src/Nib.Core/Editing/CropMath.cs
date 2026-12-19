using System;
using Nib.Core.Geometry;

namespace Nib.Core.Editing;

/// <summary>What dragging a crop handle does to the shown part of a picture (all values are shares of the whole picture).</summary>
public static class CropMath
{
    /// <param name="handle">0-3 corners (top left, top right, bottom right, bottom left), 4-7 edges (top, right, bottom, left), 8 the part itself.</param>
    public static RectF Drag(RectF from, int handle, float dx, float dy, float minW, float minH)
    {
        float l = from.Left, t = from.Top, r = from.Right, b = from.Bottom;
        if (handle == 8)
        {
            dx = Math.Clamp(dx, -l, MathF.Max(-l, 1f - r));
            dy = Math.Clamp(dy, -t, MathF.Max(-t, 1f - b));
            return new RectF(l + dx, t + dy, r + dx, b + dy);
        }
        if (handle is 0 or 3 or 7) l = Math.Clamp(l + dx, 0f, MathF.Max(0f, r - minW));
        if (handle is 1 or 2 or 5) r = Math.Clamp(r + dx, MathF.Min(1f, l + minW), 1f);
        if (handle is 0 or 1 or 4) t = Math.Clamp(t + dy, 0f, MathF.Max(0f, b - minH));
        if (handle is 2 or 3 or 6) b = Math.Clamp(b + dy, MathF.Min(1f, t + minH), 1f);
        return new RectF(l, t, r, b);
    }
}
