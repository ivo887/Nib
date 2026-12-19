using System;
using System.Collections.Generic;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.Core.Rendering;

/// <summary>Draws the things on a page, called in paint order by <see cref="PaintOrder"/>.</summary>
public interface IPagePainter
{
    void Stroke(Stroke s);
    void Text(TextContainer t);
    void Image(ImageItem i);
}

/// <summary>
/// The one paint order of a page, shared by the screen and every export. Layers go bottom to top. Pictures, sticky notes and
/// tape are cards that cover whatever is older than them; between two cards the order is highlighter and fills, text, ink, so
/// highlighting never hides words. Reusable: keeps its lists.
/// </summary>
public sealed class PaintOrder
{
    private readonly List<(long Z, object Item)> _cards = new();

    /// <summary>All three lists must be sorted by Z (as <see cref="Page"/> keeps them).</summary>
    public void Paint(PageLayout layout, IReadOnlyList<Stroke> strokes, IReadOnlyList<TextContainer> texts, IReadOnlyList<ImageItem> images, IPagePainter painter)
    {
        _cards.Clear();
        for (int i = 0; i < images.Count; i++) _cards.Add((images[i].Z, images[i]));
        for (int i = 0; i < texts.Count; i++) if (texts[i].IsNote) _cards.Add((texts[i].Z, texts[i]));
        for (int i = 0; i < strokes.Count; i++) if (strokes[i].IsTape) _cards.Add((strokes[i].Z, strokes[i]));
        if (_cards.Count > 1) _cards.Sort(static (a, b) => a.Z.CompareTo(b.Z));

        if (layout.Layers is null) PaintLayer(layout, -1, strokes, texts, painter);
        else
        {
            var layers = PageLayers.Of(layout);
            for (int l = 0; l < layers.Count; l++)
                if (!layers[l].Hidden) PaintLayer(layout, l, strokes, texts, painter);
        }
        _cards.Clear();
    }

    private void PaintLayer(PageLayout layout, int layer, IReadOnlyList<Stroke> strokes, IReadOnlyList<TextContainer> texts, IPagePainter painter)
    {
        int s0 = 0, t0 = 0;
        for (int c = 0; c <= _cards.Count; c++)
        {
            long until = c < _cards.Count ? _cards[c].Z : long.MaxValue;
            bool onThisLayer = c == _cards.Count || On(LayerOf(_cards[c].Item));
            if (!onThisLayer) continue; // a card of another layer does not split this one
            int s1 = s0, t1 = t0;
            while (s1 < strokes.Count && (c == _cards.Count || strokes[s1].Z < until)) s1++;
            while (t1 < texts.Count && (c == _cards.Count || texts[t1].Z < until)) t1++;
            bool ink = false;
            for (int i = s0; i < s1; i++)
            {
                var s = strokes[i];
                if (s.IsTape || !On(s.Layer)) continue;
                if (s.IsBackground) painter.Stroke(s); else ink = true;
            }
            for (int i = t0; i < t1; i++)
                if (!texts[i].IsNote && On(texts[i].Layer)) painter.Text(texts[i]);
            if (ink)
                for (int i = s0; i < s1; i++)
                {
                    var s = strokes[i];
                    if (!s.IsTape && !s.IsBackground && On(s.Layer)) painter.Stroke(s);
                }
            s0 = s1; t0 = t1;
            if (c == _cards.Count) break;
            switch (_cards[c].Item)
            {
                case ImageItem i: painter.Image(i); break;
                case TextContainer t: painter.Text(t); break;
                case Stroke s: painter.Stroke(s); break;
            }
        }

        bool On(int id) => layer < 0 || PageLayers.IndexOf(layout, id) == layer;
    }

    private static int LayerOf(object item) => item switch { ImageItem i => i.Layer, TextContainer t => t.Layer, Stroke s => s.Layer, _ => 0 };
}

/// <summary>Colors of sticky note paper and tape.</summary>
public static class NotePaper
{
    /// <summary>On dark pages a note keeps its color at a medium lightness: it stands out from the page, and light text stays readable on it.</summary>
    public static uint ForDisplay(uint paper, bool dark, bool trueBlack = false) => dark ? AtLightness(paper, trueBlack ? 0.135f : 0.15f) : paper;

    /// <summary>Typed words on a note: nearer to white than on the page, because the paper under them is lighter.</summary>
    public static uint TextForDisplay(uint mapped, bool dark)
    {
        // Highlighting under the words stays as dark as it is.
        if (!dark || ColorUtil.R(mapped) + ColorUtil.G(mapped) + ColorUtil.B(mapped) < 384) return mapped;
        static byte Up(byte c) => (byte)(c + (255 - c) * 3 / 4);
        return ColorUtil.Argb(ColorUtil.A(mapped), Up(ColorUtil.R(mapped)), Up(ColorUtil.G(mapped)), Up(ColorUtil.B(mapped)));
    }

    /// <summary>Tape has no text on it, so it can be lighter than a note.</summary>
    public static uint TapeForDisplay(uint color, bool dark, bool trueBlack = false) => dark ? AtLightness(color, trueBlack ? 0.27f : 0.32f) : color;

    /// <summary>The color with this relative luminance (0..1), so every hue looks equally light.</summary>
    private static uint AtLightness(uint color, float luminance)
    {
        float r = ColorUtil.R(color) / 255f, g = ColorUtil.G(color) / 255f, b = ColorUtil.B(color) / 255f;
        float max = MathF.Max(r, MathF.Max(g, b)), min = MathF.Min(r, MathF.Min(g, b));
        if (max < 0.01f) r = g = b = max = min = 1f;
        // Pastels hold little color: spread the channels so that yellow still looks yellow when it is darker.
        float spread = max - min < 0.02f ? 0f : MathF.Min(0.5f / ((max - min) / max), 1.5f);
        float Lin(float c) => MathF.Pow(MathF.Max(1f - (1f - c / max) * spread, 0f), 2.2f);
        (r, g, b) = (Lin(r), Lin(g), Lin(b));
        float k = luminance / (0.2126f * r + 0.7152f * g + 0.0722f * b);
        byte C(float c) => (byte)Math.Clamp(MathF.Round(MathF.Pow(c * k, 1f / 2.2f) * 255f), 0, 255);
        return ColorUtil.Argb(255, C(r), C(g), C(b));
    }
}
