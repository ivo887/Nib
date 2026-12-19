using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Nib.App.Ink;
using Nib.Core.Export;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Windows.Foundation;

namespace Nib.App.Services;

/// <summary>
/// Renders one page sheet to a PNG image at a chosen resolution, using the same stroke geometry, paper patterns and
/// text layout as the screen (white paper, real colors; the dark-page display option never applies to exports).
/// </summary>
internal static class PngExporter
{
    /// <summary>Largest image edge Direct2D renders reliably.</summary>
    private const int MaxEdge = 16000;

    public static async Task WriteSheetAsync(ExportPage page, PdfExporter.Sheet sheet, bool includeBackground, int dpi,
        IReadOnlyDictionary<int, TagDefinition> tags, string path, ImageStore? pictures = null)
    {
        // Page units are 1/96 inch. Pixels per unit = (dpi / 96) * the sheet's own scale (infinite canvases are scaled to the paper).
        float pxPerUnit = dpi / 96f * sheet.Scale;
        int w = Math.Max(1, (int)MathF.Round(sheet.WidthPt / 72f * dpi));
        int h = Math.Max(1, (int)MathF.Round(sheet.HeightPt / 72f * dpi));
        if (Math.Max(w, h) > MaxEdge)
        {
            float shrink = MaxEdge / (float)Math.Max(w, h);
            pxPerUnit *= shrink;
            w = Math.Max(1, (int)(w * shrink)); h = Math.Max(1, (int)(h * shrink));
        }
        float originX = sheet.Origin.Left - sheet.MarginUnits, originY = sheet.Origin.Top - sheet.MarginUnits;

        var device = CanvasDevice.GetSharedDevice();
        // Pictures first: they are decoded asynchronously, and a drawing session must not stay open across an await.
        var bitmaps = new Dictionary<long, CanvasBitmap>();
        foreach (var i in page.Images)
            if (pictures is not null && i.Bounds.Intersects(sheet.Origin) &&
                await pictures.Decode(i.AssetId, i.PageIndex, Math.Clamp((int)(i.Frame.Width / i.Crop.Width * pxPerUnit), 64, 6000)) is { } p)
                bitmaps[i.Id] = CanvasBitmap.CreateFromBytes(device, p.Bgra, p.Width, p.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);

        using var target = new CanvasRenderTarget(device, w, h, 96f); // 96 dpi: one DIP is one pixel
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Colors2D.From(0xFFFFFFFF));
            ds.Transform = Matrix3x2.CreateTranslation(-originX, -originY) * Matrix3x2.CreateScale(pxPerUnit);
            var o = sheet.Origin;
            using var layer = ds.CreateLayer(1f, new Rect(o.Left, o.Top, o.Width, o.Height));

            if (includeBackground)
            {
                var bg = new Win2DBackgroundSink { Session = ds, MinLineWidth = 0.7f / pxPerUnit };
                BackgroundPattern.Emit(page.Layout, sheet.Origin, pxPerUnit, bg);
            }

            new PaintOrder().Paint(page.Layout, page.Strokes, page.Texts, page.Images,
                new Painter { Session = ds, Device = device, Area = sheet.Origin, Tags = tags, Bitmaps = bitmaps, PixelsPerUnit = pxPerUnit });
        }
        foreach (var b in bitmaps.Values) b.Dispose();
        string tmp = path + ".tmp";
        try
        {
            await target.SaveAsync(tmp, CanvasBitmapFileFormat.Png);
            System.IO.File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
            throw;
        }
    }

    private sealed class Painter : IPagePainter
    {
        public required CanvasDrawingSession Session;
        public required CanvasDevice Device;
        public required Nib.Core.Geometry.RectF Area;
        public required IReadOnlyDictionary<int, TagDefinition> Tags;
        public required Dictionary<long, CanvasBitmap> Bitmaps;
        public required float PixelsPerUnit;
        private readonly StrokeGeometryBuilder _builder = new();

        public void Stroke(Stroke s)
        {
            if (s.Bounds.Intersects(Area)) DrawStroke(Session, Device, _builder, s);
        }

        public void Text(TextContainer t)
        {
            if (!t.Bounds.Intersects(Area)) return;
            using var visual = new TextVisual(Device, t);
            if (t.IsNote) CardArt.NotePaper(Session, t.WithMeasuredHeight(visual.Height).NoteRect, t.Paper, dark: false);
            visual.Draw(Session, static c => c, new Win2DShapeCanvas { Session = Session }, Tags);
        }

        public void Image(ImageItem i)
        {
            if (!i.Bounds.Intersects(Area)) return;
            if (Bitmaps.TryGetValue(i.Id, out var b)) CardArt.Picture(Session, i, b);
            else CardArt.Placeholder(Session, i, dark: false, failed: true, 1f / PixelsPerUnit);
        }
    }

    private static void DrawStroke(CanvasDrawingSession ds, CanvasDevice device, StrokeGeometryBuilder builder, Stroke s)
    {
        var sink = new Win2DRunSink(device);
        builder.Build(s, sink);
        using var visual = sink.TakeVisual();
        for (int i = 0; i < visual.Geometries.Length; i++)
        {
            var run = visual.Runs[i];
            if (run.Multiply)
            {
                ds.Blend = CanvasBlend.Min; // darken: translucent ink never stacks on itself
                ds.FillGeometry(visual.Geometries[i], Colors2D.From(run.FillColor));
                ds.Blend = CanvasBlend.SourceOver;
            }
            else ds.FillGeometry(visual.Geometries[i], Colors2D.From(run.FillColor));
        }
    }
}
