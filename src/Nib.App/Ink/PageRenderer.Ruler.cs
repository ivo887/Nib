using System;
using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Nib.Core.Geometry;
using Nib.Core.Input;
using Windows.Foundation;
using Windows.UI;

namespace Nib.App.Ink;

/// <summary>The ruler on top of the page. Its scale is in centimeters of the paper, so it grows with the zoom.</summary>
internal sealed partial class PageRenderer
{
    public Ruler? Ruler { get; set; }

    private CanvasCommandList? _rulerArt;
    private (CanvasDevice? Device, float Zoom, bool Dark) _rulerArtFor;
    private CanvasTextFormat? _rulerLabel, _rulerAngle;

    private const float CloseInset = 30f;

    /// <summary>The X at the right end.</summary>
    public static bool RulerCloseHit(Ruler r, Vector2 screen) => Vector2.Distance(screen, CloseAt(r)) < 18f;

    private static Vector2 CloseAt(Ruler r) => r.Center + r.Along * (Nib.Core.Input.Ruler.HalfLength - CloseInset);

    private void DrawRuler(CanvasDrawingSession ds, Nib.Core.Input.ViewState view, Ruler r)
    {
        var want = (_device, view.Zoom, DarkMode);
        if (_rulerArt is null || _rulerArtFor != want)
        {
            _rulerArt?.Dispose();
            _rulerArt = DrawRulerArt(view.Zoom);
            _rulerArtFor = want;
        }
        var old = ds.Transform;
        ds.Transform = r.ToScreen * old;
        ds.DrawImage(_rulerArt);
        _rulerAngle ??= new CanvasTextFormat { FontFamily = "Segoe UI Variable Text", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center };
        ds.DrawText(r.Degrees.ToString(CultureInfo.InvariantCulture) + "°", new Rect(-30, -12, 60, 24), RulerInk(0xFF), _rulerAngle);
        ds.Transform = old;
    }

    private Color RulerInk(byte a) => DarkMode ? Color.FromArgb(a, 0xF0, 0xF0, 0xF4) : Color.FromArgb(a, 0x22, 0x23, 0x2A);

    private CanvasCommandList DrawRulerArt(float zoom)
    {
        const float hw = Nib.Core.Input.Ruler.HalfWidth, hl = Nib.Core.Input.Ruler.HalfLength;
        var list = new CanvasCommandList(_device);
        using var ds = list.CreateDrawingSession();
        for (int i = 3; i >= 1; i--) ds.FillRoundedRectangle(new Rect(-hl - i * 2, -hw - i, 2 * hl + i * 4, 2 * hw + i * 4), 6 + i * 2, 6 + i * 2, Color.FromArgb(DarkMode ? (byte)30 : (byte)10, 0, 0, 0));
        var body = new Rect(-hl, -hw, 2 * hl, 2 * hw);
        ds.FillRoundedRectangle(body, 5, 5, DarkMode ? Color.FromArgb(0xE8, 0x2B, 0x2C, 0x33) : Color.FromArgb(0xE8, 0xF7, 0xF7, 0xFA));
        ds.DrawRoundedRectangle(body, 5, 5, RulerInk(0x38), 1f);
        // The middle, which moves it, is set apart from the two edges, which are for drawing.
        _rulerLabel ??= new CanvasTextFormat { FontFamily = "Segoe UI Variable Small", FontSize = 10, HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center };
        ds.FillRoundedRectangle(new Rect(-30, -12, 60, 24), 12, 12, RulerInk(0x14));

        float mm = PageUnits.FromMillimeters(1f) * zoom;
        int step = mm >= 3f ? 1 : mm >= 1.5f ? 5 : 10;                  // no finer ticks than can be told apart
        int label = mm * 10 >= 22f ? 10 : mm * 50 >= 22f ? 50 : 100;
        int last = (int)((2 * hl - 24) / mm);
        for (int i = 0; i <= last; i += step)
        {
            float x = -hl + 12 + i * mm;
            float len = i % 10 == 0 ? 11f : i % 5 == 0 ? 8f : 5f;
            var c = RulerInk(i % 10 == 0 ? (byte)0xC8 : (byte)0x80);
            ds.DrawLine(x, -hw, x, -hw + len, c, 1f);
            ds.DrawLine(x, hw, x, hw - len, c, 1f);
            if (i % label != 0) continue;
            string n = (i / 10).ToString(CultureInfo.InvariantCulture);
            ds.DrawText(n, new Rect(x - 12, -hw + 11, 24, 13), RulerInk(0xB0), _rulerLabel);
            ds.DrawText(n, new Rect(x - 12, hw - 24, 24, 13), RulerInk(0xB0), _rulerLabel);
        }
        float cx = hl - CloseInset;
        ds.FillCircle(cx, 0, 11, DarkMode ? Color.FromArgb(0xFF, 0x3C, 0x3D, 0x46) : Color.FromArgb(0xFF, 0xE4, 0xE5, 0xEB));
        ds.DrawLine(cx - 3.5f, -3.5f, cx + 3.5f, 3.5f, RulerInk(0xE0), 1.4f);
        ds.DrawLine(cx + 3.5f, -3.5f, cx - 3.5f, 3.5f, RulerInk(0xE0), 1.4f);
        return list;
    }
}
