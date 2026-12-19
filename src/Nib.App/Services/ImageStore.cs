using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nib.Core.Export;
using Nib.Core.Model;
using Nib.Storage;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Nib.App.Services;

/// <summary>Decoded picture, premultiplied BGRA.</summary>
internal sealed record Pixels(int Width, int Height, byte[] Bgra);

/// <summary>
/// Reads pictures and PDF pages out of the notebook and decodes them at the size asked for. Everything here runs on worker
/// threads and can be called from any thread.
/// </summary>
internal sealed class ImageStore
{
    private readonly StorageService _storage;
    private readonly SemaphoreSlim _busy = new(2); // two at a time: decoding is memory hungry
    private readonly object _gate = new();
    private readonly List<(string Id, Task<PdfDocument?> Doc)> _pdfs = new(); // the last few documents stay open

    public ImageStore(StorageService storage) => _storage = storage;

    /// <summary>Decodes the whole picture (not just its crop), at most <paramref name="maxWidth"/> pixels wide. Null when it can't be read.</summary>
    public async Task<Pixels?> Decode(string asset, int pageIndex, int maxWidth)
    {
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            if (pageIndex >= 0)
                return await OpenPdf(asset).ConfigureAwait(false) is { } doc ? await RenderPdf(doc, pageIndex, maxWidth).ConfigureAwait(false) : null;
            var a = await _storage.Read(s => s.GetAsset(asset)).ConfigureAwait(false);
            return a is null ? null : await DecodePicture(a.Data, maxWidth).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return null;
        }
        finally { _busy.Release(); }
    }

    private Task<PdfDocument?> OpenPdf(string asset)
    {
        lock (_gate)
        {
            int i = _pdfs.FindIndex(p => p.Id == asset);
            if (i >= 0)
            {
                var hit = _pdfs[i];
                _pdfs.RemoveAt(i);
                if (!hit.Doc.IsFaulted) { _pdfs.Add(hit); return hit.Doc; }
            }
            if (_pdfs.Count >= 3) _pdfs.RemoveAt(0);
            var doc = Load();
            _pdfs.Add((asset, doc));
            return doc;
        }

        async Task<PdfDocument?> Load()
        {
            var a = await _storage.Read(s => s.GetAsset(asset)).ConfigureAwait(false);
            return a is null ? null : await PdfDocument.LoadFromStreamAsync(await ToStream(a.Data).ConfigureAwait(false));
        }
    }

    public static async Task<InMemoryRandomAccessStream> ToStream(byte[] data)
    {
        var s = new InMemoryRandomAccessStream();
        using (var w = new DataWriter(s.GetOutputStreamAt(0)))
        {
            w.WriteBytes(data);
            await w.StoreAsync();
            w.DetachStream();
        }
        s.Seek(0);
        return s;
    }

    private static async Task<Pixels?> RenderPdf(PdfDocument doc, int pageIndex, int width)
    {
        if (pageIndex >= doc.PageCount) return null;
        using var page = doc.GetPage((uint)pageIndex);
        using var s = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(s, new PdfPageRenderOptions { DestinationWidth = (uint)Math.Max(width, 16), BitmapEncoderId = BitmapEncoder.BmpEncoderId });
        s.Seek(0);
        return await ReadPixels(await BitmapDecoder.CreateAsync(s), int.MaxValue, BitmapAlphaMode.Premultiplied).ConfigureAwait(false);
    }

    private static async Task<Pixels?> DecodePicture(byte[] data, int maxWidth, BitmapAlphaMode alpha = BitmapAlphaMode.Premultiplied)
    {
        using var s = await ToStream(data).ConfigureAwait(false);
        return await ReadPixels(await BitmapDecoder.CreateAsync(s), maxWidth, alpha).ConfigureAwait(false);
    }

    private static async Task<Pixels> ReadPixels(BitmapDecoder d, int maxWidth, BitmapAlphaMode alpha)
    {
        // Photos from phones are often stored sideways with a note to turn them; the scaled size is given before that turn.
        bool turned = d.OrientedPixelWidth != d.PixelWidth;
        double scale = Math.Min(1.0, Math.Min(maxWidth / (double)d.OrientedPixelWidth, 8192.0 / Math.Max(d.PixelWidth, d.PixelHeight)));
        uint w = (uint)Math.Max(1, Math.Round(d.PixelWidth * scale)), h = (uint)Math.Max(1, Math.Round(d.PixelHeight * scale));
        var t = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
        var data = await d.GetPixelDataAsync(BitmapPixelFormat.Bgra8, alpha, t, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        return turned ? new Pixels((int)h, (int)w, data.DetachPixelData()) : new Pixels((int)w, (int)h, data.DetachPixelData());
    }

    /// <summary>A copied picture as a PNG file: the clipboard hands out device bitmaps, which are ten times the size.</summary>
    public static async Task<byte[]> ToPng(IRandomAccessStream s)
    {
        var d = await BitmapDecoder.CreateAsync(s);
        using var made = new InMemoryRandomAccessStream();
        var e = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, made);
        var px = await d.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        e.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, d.OrientedPixelWidth, d.OrientedPixelHeight, 96, 96, px.DetachPixelData());
        await e.FlushAsync();
        var bytes = new byte[made.Size];
        using var r = new DataReader(made.GetInputStreamAt(0));
        await r.LoadAsync((uint)made.Size);
        r.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>Reads a picture file: checks that Windows can show it and finds its size. Null when it is not a picture.</summary>
    public static async Task<Asset?> ReadPicture(byte[] data, string? name)
    {
        try
        {
            using var s = await ToStream(data).ConfigureAwait(false);
            var d = await BitmapDecoder.CreateAsync(s);
            if (d.OrientedPixelWidth == 0 || d.OrientedPixelHeight == 0) return null;
            return new Asset(Asset.IdFor(data), AssetKind.Picture, d.OrientedPixelWidth, d.OrientedPixelHeight, name, data);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Opens a PDF and returns it with the size of every page in page units, or null when it is not a PDF or needs a password.</summary>
    public static async Task<(Asset Asset, List<(float Width, float Height)> Pages)?> ReadPdf(byte[] data, string? name)
    {
        try
        {
            using var s = await ToStream(data).ConfigureAwait(false);
            var doc = await PdfDocument.LoadFromStreamAsync(s);
            if (doc.PageCount == 0) return null;
            var sizes = new List<(float Width, float Height)>();
            for (uint i = 0; i < doc.PageCount; i++)
            {
                using var p = doc.GetPage(i);
                sizes.Add(((float)p.Size.Width, (float)p.Size.Height)); // DIPs: 1/96 inch, the same as page units
            }
            return (new Asset(Asset.IdFor(data), AssetKind.Pdf, sizes[0].Width, sizes[0].Height, name, data), sizes);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Pictures for an export, at a resolution that prints well.</summary>
    public sealed class Exporter(ImageStore store) : IExportImages
    {
        private readonly Dictionary<(string, int), ExportImage?> _last = new();

        public ExportImage? Load(ImageItem image)
        {
            var key = (image.AssetId, image.PageIndex);
            if (_last.TryGetValue(key, out var known)) return known;
            var made = Task.Run(() => Make(image)).GetAwaiter().GetResult(); // exports run on their own worker thread
            if (_last.Count >= 4) _last.Clear();
            _last[key] = made;
            return made;
        }

        private async Task<ExportImage?> Make(ImageItem image)
        {
            try
            {
                if (image.IsPdf)
                {
                    int width = (int)Math.Clamp(image.Frame.Width / image.Crop.Width / 96f * 220f, 400, 4000);
                    return await store.Decode(image.AssetId, image.PageIndex, width).ConfigureAwait(false) is { } p ? new ExportImage(p.Width, p.Height, p.Bgra) : null;
                }
                var a = await store._storage.Read(s => s.GetAsset(image.AssetId)).ConfigureAwait(false);
                if (a is null) return null;
                // A JPEG that is not stored sideways goes in as it is: smaller, and nothing is lost.
                if (JpegComponents(a.Data) == 3 && !await IsTurned(a.Data).ConfigureAwait(false))
                    return new ExportImage((int)a.Width, (int)a.Height, Array.Empty<byte>(), a.Data);
                return await DecodePicture(a.Data, 4000, BitmapAlphaMode.Straight).ConfigureAwait(false) is { } q ? new ExportImage(q.Width, q.Height, q.Bgra) : null;
            }
            catch (Exception e) { CrashLog.Write(e); return null; }
        }

        private static async Task<bool> IsTurned(byte[] data)
        {
            using var s = await ToStream(data).ConfigureAwait(false);
            var d = await BitmapDecoder.CreateAsync(s);
            try
            {
                var p = await d.BitmapProperties.GetPropertiesAsync(new[] { "System.Photo.Orientation" });
                return p.TryGetValue("System.Photo.Orientation", out var o) && o.Value is ushort n && n > 1;
            }
            catch (Exception) { return false; } // no such note in the file
        }

        /// <summary>3 for a color JPEG, 0 when it is no JPEG; gray and CMYK files need converting.</summary>
        private static int JpegComponents(byte[] d)
        {
            if (d.Length < 12 || d[0] != 0xFF || d[1] != 0xD8) return 0;
            for (int i = 2; i + 9 < d.Length && d[i] == 0xFF;)
            {
                byte marker = d[i + 1];
                if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC)) return d[i + 9];
                i += 2 + (d[i + 2] << 8 | d[i + 3]);
            }
            return 0;
        }
    }
}
