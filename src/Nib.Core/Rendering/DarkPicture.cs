using System;

namespace Nib.Core.Rendering;

/// <summary>
/// Shows a scanned or PDF page on dark paper: turns lightness around and keeps the hue, so black text on white becomes light
/// text on the page color, like ink does, and colored text keeps its color.
/// </summary>
public static class DarkPicture
{
    /// <param name="bgra">Opaque BGRA pixels, changed in place.</param>
    /// <param name="paper">What white becomes.</param>
    /// <param name="ink">What black becomes.</param>
    public static unsafe void Invert(Span<byte> bgra, uint paper, uint ink)
    {
        if (Native.NibNative.HasDarkPicture)
        {
            fixed (byte* p = bgra) Native.NibNative.nib_dark_picture(p, bgra.Length / 4, paper, ink);
            return;
        }
        InvertManaged(bgra, paper, ink);
    }

    public static void InvertManaged(Span<byte> bgra, uint paper, uint ink)
    {
        int pb = ColorUtil.B(paper), pg = ColorUtil.G(paper), pr = ColorUtil.R(paper);
        int ib = ColorUtil.B(ink), ig = ColorUtil.G(ink), ir = ColorUtil.R(ink);
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
            int flip = 255 - Math.Max(b, Math.Max(g, r)) - Math.Min(b, Math.Min(g, r));
            b += flip; g += flip; r += flip; // 0..255 again, lightness turned around
            bgra[i] = (byte)((pb * (255 - b) + ib * b + 127) / 255);
            bgra[i + 1] = (byte)((pg * (255 - g) + ig * g + 127) / 255);
            bgra[i + 2] = (byte)((pr * (255 - r) + ir * r + 127) / 255);
        }
    }
}
