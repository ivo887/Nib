using System.Collections.Generic;

namespace Nib.Core.Rendering;

/// <summary>The custom colors used most recently, shared by every tool's color picker (newest first, no duplicates).</summary>
public static class RecentColors
{
    public const int Max = 12;

    /// <summary>Moves <paramref name="color"/> (made opaque) to the front, dropping the oldest beyond <see cref="Max"/>. Returns false if nothing changed.</summary>
    public static bool Push(List<uint> recent, uint color)
    {
        color |= 0xFF000000u;
        if (recent.Count > 0 && recent[0] == color) return false;
        recent.Remove(color);
        recent.Insert(0, color);
        if (recent.Count > Max) recent.RemoveRange(Max, recent.Count - Max);
        return true;
    }

    /// <summary>Drops duplicates and anything past <see cref="Max"/> (settings files edited by hand or by older versions).</summary>
    public static List<uint> Normalize(List<uint>? recent)
    {
        var result = new List<uint>();
        if (recent is null) return result;
        foreach (uint c in recent)
        {
            uint o = c | 0xFF000000u;
            if (!result.Contains(o)) result.Add(o);
            if (result.Count == Max) break;
        }
        return result;
    }
}
