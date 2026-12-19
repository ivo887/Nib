using System.Numerics;
using Microsoft.Graphics.Canvas;
using Nib.Core.Geometry;
using Nib.Core.Model;
using Windows.Foundation;
using Windows.UI;

namespace Nib.App.Ink;

/// <summary>Drawing shared by the screen and the PNG export: sticky note paper and pictures.</summary>
internal static class CardArt
{
    /// <summary>How far a note's shadow reaches past its paper, page units.</summary>
    public const float Shadow = 6f;

    public static void NotePaper(CanvasDrawingSession ds, RectF r, uint paper, bool dark)
    {
        // A soft shadow that is heavier below: a few translucent steps, cheap enough for a tile repaint.
        for (int i = 3; i >= 1; i--)
        {
            float g = i * 1.5f;
            ds.FillRoundedRectangle(new Rect(r.Left - g * 0.6, r.Top - g * 0.2, r.Width + g * 1.2, r.Height + g * 1.2), 3 + g, 3 + g, Color.FromArgb(dark ? (byte)46 : (byte)13, 0, 0, 0));
        }
        var rect = new Rect(r.Left, r.Top, r.Width, r.Height);
        ds.FillRoundedRectangle(rect, 3, 3, Colors2D.From(paper));
        ds.DrawRoundedRectangle(rect, 3, 3, dark ? Color.FromArgb(0x1E, 255, 255, 255) : Color.FromArgb(0x16, 0, 0, 0), 0.75f);
    }

    /// <summary>Draws the visible part of a picture into its turned frame.</summary>
    public static void Picture(CanvasDrawingSession ds, ImageItem i, CanvasBitmap bitmap)
    {
        var old = ds.Transform;
        if (i.Rotation != 0f) ds.Transform = i.RotationMatrix * old;
        var size = bitmap.Size;
        var src = new Rect(i.Crop.Left * size.Width, i.Crop.Top * size.Height, i.Crop.Width * size.Width, i.Crop.Height * size.Height);
        ds.DrawImage(bitmap, new Rect(i.Frame.Left, i.Frame.Top, i.Frame.Width, i.Frame.Height), src, 1f, CanvasImageInterpolation.HighQualityCubic);
        ds.Transform = old;
    }

    /// <summary>Stands in for a picture that is still being decoded, or that can't be read.</summary>
    public static void Placeholder(CanvasDrawingSession ds, ImageItem i, bool dark, bool failed, float pixel)
    {
        var old = ds.Transform;
        if (i.Rotation != 0f) ds.Transform = i.RotationMatrix * old;
        var f = i.Frame;
        ds.FillRectangle(f.Left, f.Top, f.Width, f.Height, dark ? Color.FromArgb(255, 0x2A, 0x2B, 0x31) : Color.FromArgb(255, 0xEE, 0xEF, 0xF3));
        if (failed)
        {
            var line = dark ? Color.FromArgb(255, 0x77, 0x79, 0x82) : Color.FromArgb(255, 0xA5, 0xA8, 0xB2);
            ds.DrawRectangle(f.Left, f.Top, f.Width, f.Height, line, pixel);
            ds.DrawLine(new Vector2(f.Left, f.Top), new Vector2(f.Right, f.Bottom), line, pixel);
            ds.DrawLine(new Vector2(f.Left, f.Bottom), new Vector2(f.Right, f.Top), line, pixel);
        }
        ds.Transform = old;
    }
}
