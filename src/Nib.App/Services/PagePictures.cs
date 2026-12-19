using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Nib.App.Ink;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Nib.Storage;
using Windows.Storage.Streams;

namespace Nib.App.Services;

/// <summary>How pages look right now, for their small pictures.</summary>
internal readonly record struct PageLook(bool Dark, bool TrueBlack, uint PaperDark)
{
    /// <summary>Stored with a picture. Raise the first number when the drawing itself changes.</summary>
    public int Key => (1 << 26) | (Dark ? (1 << 25) | (TrueBlack ? 1 << 24 : 0) | (int)(PaperDark & 0xFFFFFF) : 0);
}

/// <summary>
/// Draws pages, templates and saved elements small. It has a graphics device of its own, so it never holds up the one that
/// draws ink, and makes one picture at a time on a worker thread.
/// </summary>
internal sealed class PagePictures(StorageService storage, ImageStore pictures, Func<IReadOnlyDictionary<int, TagDefinition>> tags)
{
    private readonly SemaphoreSlim _one = new(1);
    private CanvasDevice? _device;

    /// <summary>The picture of a page (PNG), from the notebook when it is still right. Null when the page is gone, or <paramref name="wanted"/> says nobody looks any more.</summary>
    public async Task<byte[]?> PageAsync(long pageId, int maxWidth, int maxHeight, PageLook look, Func<bool> wanted)
    {
        int key = look.Key ^ (maxWidth * 4099 + maxHeight);
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!wanted()) return null;
            if (await storage.Read(s => s.GetThumb(pageId, key)).ConfigureAwait(false) is { } known) return known;
            var (modified, content) = await storage.Read(s =>
            {
                long at = s.PageModifiedMs(pageId);
                return s.LoadPage(pageId) is { } p ? (at, (PageContent?)new PageContent(p.Layout, p.Strokes.ToArray(), p.Texts.ToArray(), p.Images.ToArray())) : (0L, null);
            }).ConfigureAwait(false);
            if (content is null) return null;
            var made = await DrawAsync(content, maxWidth, maxHeight, look, closer: false).ConfigureAwait(false);
            await storage.Write(s => { s.PutThumb(pageId, modified, key, made); }).ConfigureAwait(false);
            return made;
        }
        catch (Exception e) { CrashLog.Write(e); return null; }
        finally { _one.Release(); }
    }

    public async Task<byte[]?> ContentAsync(PageContent c, int maxWidth, int maxHeight, PageLook look)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => DrawAsync(c, maxWidth, maxHeight, look, closer: true)).ConfigureAwait(false); }
        catch (Exception e) { CrashLog.Write(e); return null; }
        finally { _one.Release(); }
    }

    /// <summary>
    /// The part of the page that the pictures of its layers show: around everything on it, the same for every layer, so the
    /// pictures can be compared and are not mostly empty paper.
    /// </summary>
    public static RectF LayerArea(PageContent page, int width, int height)
    {
        var sheet = page.Layout is { Mode: PageMode.Fixed } p ? new RectF(0, 0, p.SheetWidth, p.SheetHeight) : new RectF(0, 0, 800, 1000);
        var b = page.Bounds;
        if (b.IsEmpty) b = sheet;
        b = b.Inflate(MathF.Max(8f, MathF.Max(b.Width, b.Height) * 0.05f));
        float unit = MathF.Max(MathF.Max(b.Width / width, b.Height / height), sheet.Width * 0.25f / width);
        return RectF.FromCenter(b.CenterX, b.CenterY, unit * width / 2, unit * height / 2);
    }

    /// <summary>One layer of a page on empty paper.</summary>
    public async Task<byte[]?> LayerAsync(PageContent page, PageContent layer, int maxWidth, int maxHeight, PageLook look)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            var alone = layer with { Layout = page.Layout! with { Layers = null, Background = BackgroundSpec.Blank } };
            return await Task.Run(() => DrawAsync(alone, maxWidth, maxHeight, look, closer: false, LayerArea(page, maxWidth, maxHeight))).ConfigureAwait(false);
        }
        catch (Exception e) { CrashLog.Write(e); return null; }
        finally { _one.Release(); }
    }

    private async Task<byte[]> DrawAsync(PageContent c, int maxWidth, int maxHeight, PageLook look, bool closer, RectF? part = null)
    {
        try { return await DrawOnceAsync(c, maxWidth, maxHeight, look, closer, part).ConfigureAwait(false); }
        catch (Exception e) when (_device is { } d && d.IsDeviceLost(e.HResult))
        {
            d.Dispose();
            _device = null;
            return await DrawOnceAsync(c, maxWidth, maxHeight, look, closer, part).ConfigureAwait(false);
        }
    }

    /// <summary>The part of the page to show.</summary>
    private static RectF AreaOf(PageContent c, int maxWidth, int maxHeight, bool closer)
    {
        // Empty paper is shown closer: its lines would be too fine to see.
        if (c is { Layout: { Mode: PageMode.Fixed } paper, IsEmpty: true } && closer) return new RectF(0, 0, paper.SheetWidth * 0.4f, paper.SheetHeight * 0.4f);
        if (c.Layout is { Mode: PageMode.Fixed } sheet) return new RectF(0, 0, sheet.SheetWidth, sheet.SheetHeight);
        var area = c.Bounds;
        area = area.IsEmpty ? new RectF(0, 0, 600, 800) : area.Inflate(MathF.Max(6f, MathF.Max(area.Width, area.Height) * 0.06f));
        if (c.Layout is not null)
        {
            // An endless page in the shape of a sheet, from the top of what is on it.
            float w = MathF.Max(area.Width, 600f);
            return RectF.FromXYWH(area.Left, area.Top, w, w * maxHeight / maxWidth);
        }
        // A saved element in the middle of its card; a small one is not blown up.
        float unit = MathF.Max(MathF.Max(area.Width / maxWidth, area.Height / maxHeight), 0.6f);
        return RectF.FromCenter(area.CenterX, area.CenterY, unit * maxWidth / 2, unit * maxHeight / 2);
    }

    private async Task<byte[]> DrawOnceAsync(PageContent c, int maxWidth, int maxHeight, PageLook look, bool closer, RectF? part)
    {
        var device = _device ??= new CanvasDevice();
        var layout = c.Layout;
        var area = part ?? AreaOf(c, maxWidth, maxHeight, closer);
        float scale = MathF.Min(maxWidth / area.Width, maxHeight / area.Height);
        int width = Math.Max(8, (int)MathF.Round(area.Width * scale)), height = Math.Max(8, (int)MathF.Round(area.Height * scale));

        uint Map(uint color) => !look.Dark ? color
            : !look.TrueBlack && (color & 0x00FFFFFFu) == 0x00FFFFFFu ? (color & 0xFF000000u) | (look.PaperDark & 0x00FFFFFFu)
            : ColorUtil.ToDarkMode(color, look.TrueBlack);
        // The lines of a template are meant to stay in the background of a page. On a card the size of a stamp they are what to look at.
        uint paper0 = Map(0xFFFFFFFFu);
        uint Strong(uint color)
        {
            uint m = Map(color);
            uint Lift(int shift)
            {
                int from = (int)(paper0 >> shift & 0xFF), to = (int)(m >> shift & 0xFF);
                return (uint)Math.Clamp(from + (to - from) * 2, 0, 255) << shift;
            }
            return (uint)Math.Min(255, (m >> 24) * 2) << 24 | Lift(16) | Lift(8) | Lift(0);
        }
        Func<uint, uint> shown = closer && layout is not null ? Strong : Map;
        var bitmaps = new Dictionary<long, CanvasBitmap>();
        try
        {
            foreach (var i in c.Images)
                if (i.Bounds.Intersects(area) && await pictures.Decode(i.AssetId, i.PageIndex, Math.Clamp((int)(i.Frame.Width / i.Crop.Width * scale * 1.5f), 32, 1200)).ConfigureAwait(false) is { } p)
                {
                    if (i.IsPdf && look.Dark) DarkPicture.Invert(p.Bgra, Map(0xFFFFFFFFu), Map(0xFF000000u)); // the same as on the page
                    bitmaps[i.Id] = CanvasBitmap.CreateFromBytes(device, p.Bgra, p.Width, p.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);
                }

            using var target = new CanvasRenderTarget(device, width, height, 96f);
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(Colors2D.From(Map(0xFFFFFFFF)));
                ds.Transform = Matrix3x2.CreateTranslation(-area.Left, -area.Top) * Matrix3x2.CreateScale(scale);
                if (layout is not null) BackgroundPattern.Emit(layout, area, scale, new Win2DBackgroundSink { Session = ds, MinLineWidth = 0.7f / scale, MapColor = shown });
                new PaintOrder().Paint(layout ?? new PageLayout(), c.Strokes, c.Texts, c.Images,
                    new Painter { Session = ds, Device = device, Area = area, Tags = tags(), Bitmaps = bitmaps, Pixel = 1f / scale, Look = look, Map = shown });
            }
            using var stream = new InMemoryRandomAccessStream();
            await target.SaveAsync(stream, CanvasBitmapFileFormat.Png);
            var bytes = new byte[stream.Size];
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes;
        }
        finally
        {
            foreach (var b in bitmaps.Values) b.Dispose();
            device.Trim();
        }
    }

    private sealed class Painter : IPagePainter
    {
        public required CanvasDrawingSession Session;
        public required CanvasDevice Device;
        public required RectF Area;
        public required IReadOnlyDictionary<int, TagDefinition> Tags;
        public required Dictionary<long, CanvasBitmap> Bitmaps;
        public required float Pixel;
        public required PageLook Look;
        public required Func<uint, uint> Map;
        private readonly StrokeGeometryBuilder _builder = new();

        public void Stroke(Stroke s)
        {
            if (!s.Bounds.Intersects(Area)) return;
            var sink = new Win2DRunSink(Device);
            _builder.Build(s, sink);
            using var v = sink.TakeVisual();
            for (int i = 0; i < v.Geometries.Length; i++)
            {
                var run = v.Runs[i];
                bool darken = run.Multiply && !Look.Dark;
                if (darken) Session.Blend = CanvasBlend.Min;
                uint color = s.IsTape ? NotePaper.TapeForDisplay(s.Color, Look.Dark, Look.TrueBlack)
                    : run.Multiply && Look.Dark ? (ColorUtil.ToDarkMode(run.BaseColor, Look.TrueBlack) & 0x00FFFFFF) | ((uint)(run.Strength * 200) << 24)
                    : run.Multiply ? run.FillColor : Map(run.FillColor);
                Session.FillGeometry(v.Geometries[i], Colors2D.From(color));
                // Thin ink stays visible when a page is the size of a stamp.
                if (!run.Multiply && !s.IsTape && s.Width > 0 && s.Width < Pixel)
                    Session.DrawGeometry(v.Geometries[i], Colors2D.From((color & 0x00FFFFFF) | 0x60000000), Pixel * 0.5f);
                if (darken) Session.Blend = CanvasBlend.SourceOver;
            }
        }

        public void Text(TextContainer t)
        {
            if (!t.Bounds.Intersects(Area)) return;
            using var visual = new TextVisual(Device, t);
            if (t.IsNote) CardArt.NotePaper(Session, t.WithMeasuredHeight(visual.Height).NoteRect, NotePaper.ForDisplay(t.Paper, Look.Dark, Look.TrueBlack), Look.Dark);
            visual.Draw(Session, t.IsNote ? c => NotePaper.TextForDisplay(Map(c), Look.Dark) : Map, new Win2DShapeCanvas { Session = Session }, Tags);
        }

        public void Image(ImageItem i)
        {
            if (!i.Bounds.Intersects(Area)) return;
            if (Bitmaps.TryGetValue(i.Id, out var b)) CardArt.Picture(Session, i, b);
            else CardArt.Placeholder(Session, i, Look.Dark, failed: true, Pixel);
        }
    }
}
