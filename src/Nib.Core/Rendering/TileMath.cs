using System;
using Nib.Core.Geometry;

namespace Nib.Core.Rendering;

/// <summary>
/// Tile addressing for the GPU tile cache. Tiles are rasterized at a quantized zoom ("zoom key", 1/32 of
/// an octave ≈ 2.2%), so at rest every tile maps 1:1 to device pixels and stays crisp, while during a pinch
/// existing tiles are reused scaled until sharper ones are ready.
/// </summary>
public static class TileMath
{
    public const int TileSize = 512;
    private const float KeysPerOctave = 32f;
    private const int TableMinKey = -192;
    private const int TableMaxKey = 192;
    private static readonly float[] PpuTable = BuildPpuTable();

    private static float[] BuildPpuTable()
    {
        var table = new float[TableMaxKey - TableMinKey + 1];
        for (int i = 0; i < table.Length; i++)
            table[i] = MathF.Pow(2f, (i + TableMinKey) / KeysPerOctave);
        return table;
    }

    /// <summary>Quantizes device pixels per page unit to a zoom key.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int ZoomKey(float pixelsPerUnit)
    {
        if (!float.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 1e-4f)
            pixelsPerUnit = float.IsPositiveInfinity(pixelsPerUnit) ? 1024f : 1e-4f;
        return (int)MathF.Round(MathF.Log2(pixelsPerUnit) * KeysPerOctave);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static float PixelsPerUnit(int zoomKey)
    {
        int idx = zoomKey - TableMinKey;
        return (uint)idx < (uint)PpuTable.Length ? PpuTable[idx] : MathF.Pow(2f, zoomKey / KeysPerOctave);
    }

    /// <summary>Snaps a zoom to the nearest value that maps exactly onto a zoom key (applied when a gesture ends).</summary>
    public static float SnapZoom(float zoom, float rasterScale)
    {
        if (!(rasterScale > 0f) || !float.IsFinite(rasterScale)) rasterScale = 1f;
        return PixelsPerUnit(ZoomKey(zoom * rasterScale)) / rasterScale;
    }

    /// <summary>Page-space rectangle covered by tile (tx, ty) at the given device pixels per unit.</summary>
    public static RectF TileRect(int tx, int ty, float pixelsPerUnit)
    {
        if (!(pixelsPerUnit > 0f) || !float.IsFinite(pixelsPerUnit)) return RectF.Empty;
        float size = TileSize / pixelsPerUnit;
        return new RectF(tx * size, ty * size, ((long)tx + 1) * size, ((long)ty + 1) * size);
    }

    /// <summary>Inclusive tile index range covering a page-space rectangle.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static void TileRange(RectF pageRect, float pixelsPerUnit, out int tx0, out int ty0, out int tx1, out int ty1)
    {
        if (pageRect.IsEmpty || !(pixelsPerUnit > 0f) || !float.IsFinite(pixelsPerUnit))
        {
            tx0 = ty0 = 0;
            tx1 = ty1 = -1;
            return;
        }
        float invF = pixelsPerUnit * (1f / TileSize);
        float l = pageRect.Left * invF, t = pageRect.Top * invF, r = pageRect.Right * invF, b = pageRect.Bottom * invF;
        if (l > -2e9f && r < 2e9f && t > -2e9f && b < 2e9f)
        {
            tx0 = (int)MathF.Floor(l);
            ty0 = (int)MathF.Floor(t);
            tx1 = (int)MathF.Floor(r);
            ty1 = (int)MathF.Floor(b);
            return;
        }
        double inv = (double)pixelsPerUnit / TileSize;
        tx0 = ClampIndex(Math.Floor(pageRect.Left * inv));
        ty0 = ClampIndex(Math.Floor(pageRect.Top * inv));
        tx1 = ClampIndex(Math.Floor(pageRect.Right * inv));
        ty1 = ClampIndex(Math.Floor(pageRect.Bottom * inv));
    }

    private static int ClampIndex(double v) => double.IsNaN(v) ? 0 : (int)Math.Clamp(v, int.MinValue + 1, int.MaxValue - 1);

    public static long TileId(int tx, int ty) => ((long)tx << 32) | (uint)ty;
}
