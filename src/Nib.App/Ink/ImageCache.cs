using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Nib.App.Services;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Windows.Graphics.DirectX;

namespace Nib.App.Ink;

/// <summary>
/// Bitmaps of the pictures and PDF pages in view. Owned by the ink thread: <see cref="Get"/> never waits. It returns the best
/// bitmap it has and, when that is too coarse, has a sharper one decoded on a worker; <see cref="Loaded"/> then asks for a
/// repaint.
/// </summary>
internal sealed class ImageCache : IDisposable
{
    private static readonly int[] Widths = { 360, 900, 1800, 3600 };
    private const long Budget = 256L << 20;

    private sealed class Entry
    {
        public CanvasBitmap? Bitmap;
        public int Width;      // the width it was asked at
        public bool Full;      // the picture's own size: nothing sharper exists
        public int Loading;
        public bool Failed;
        public long Used, Bytes;
    }

    private readonly Dictionary<(string Asset, int Page), Entry> _entries = new();
    private CanvasDevice _device;
    private long _clock, _bytes;
    private bool _dark;
    private uint _paper, _ink;
    private int _generation;

    /// <summary>The app's picture source; null in places that show none.</summary>
    public ImageStore? Store { get; set; }
    public Action<Action>? PostToInk { get; set; }
    public Action<string, int>? Loaded { get; set; }

    public ImageCache(CanvasDevice device) => _device = device;

    /// <summary>PDF pages are shown in page colors on dark pages; photos keep theirs.</summary>
    public void SetLook(bool dark, uint paper, uint ink)
    {
        if (_dark == dark && (!dark || (_paper == paper && _ink == ink))) return;
        _dark = dark; _paper = paper; _ink = ink;
        foreach (var key in new List<(string Asset, int Page)>(_entries.Keys))
            if (key.Page >= 0) Drop(key);
    }

    public void ResetDevice(CanvasDevice device)
    {
        Clear();
        _device = device;
    }

    public void Clear()
    {
        foreach (var e in _entries.Values) e.Bitmap?.Dispose();
        _entries.Clear();
        _bytes = 0;
        _generation++;
    }

    private void Drop((string, int) key)
    {
        if (!_entries.Remove(key, out var e)) return;
        e.Bitmap?.Dispose();
        _bytes -= e.Bytes;
    }

    /// <param name="pixelsPerUnit">Device pixels per page unit it will be drawn at.</param>
    public CanvasBitmap? Get(ImageItem item, float pixelsPerUnit, out bool failed)
    {
        var key = (item.AssetId, item.PageIndex);
        if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new Entry();
        e.Used = ++_clock;
        failed = e.Failed || Store is null;
        if (failed) return e.Bitmap;
        float need = item.Frame.Width / item.Crop.Width * pixelsPerUnit;
        int want = Widths[^1];
        foreach (int w in Widths) if (w >= need * 0.9f) { want = w; break; }
        if (!e.Full && e.Width < want && e.Loading < want) Load(key, e, want);
        return e.Bitmap;
    }

    private void Load((string Asset, int Page) key, Entry e, int width)
    {
        if (PostToInk is not { } post || Store is not { } store) return;
        e.Loading = width;
        int generation = _generation;
        var device = _device;
        bool recolor = _dark && key.Page >= 0;
        uint paper = _paper, ink = _ink;
        _ = Task.Run(async () =>
        {
            CanvasBitmap? made = null;
            bool full = false, read = false;
            try
            {
                if (await store.Decode(key.Asset, key.Page, width).ConfigureAwait(false) is { } p)
                {
                    read = true;
                    if (recolor) DarkPicture.Invert(p.Bgra, paper, ink);
                    made = CanvasBitmap.CreateFromBytes(device, p.Bgra, p.Width, p.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f, CanvasAlphaMode.Premultiplied);
                    full = key.Page < 0 && p.Width < width;
                }
            }
            catch (Exception x) { CrashLog.Write(x); } // a lost device: the next frame asks again on the new one
            post(() =>
            {
                if (generation != _generation || !_entries.TryGetValue(key, out var now) || !ReferenceEquals(now, e)) { made?.Dispose(); return; }
                if (e.Loading == width) e.Loading = 0;
                if (made is null)
                {
                    if (read || e.Bitmap is not null) return;
                    e.Failed = true;
                    Loaded?.Invoke(key.Asset, key.Page);
                    return;
                }
                if (e.Width >= width) { made.Dispose(); return; }
                e.Bitmap?.Dispose();
                _bytes -= e.Bytes;
                e.Bitmap = made;
                e.Width = width;
                e.Full = full;
                var size = made.SizeInPixels;
                e.Bytes = 4L * size.Width * size.Height;
                _bytes += e.Bytes;
                Trim(key);
                Loaded?.Invoke(key.Asset, key.Page);
            });
        });
    }

    private void Trim((string, int) keep)
    {
        while (_bytes > Budget)
        {
            (string, int)? oldest = null;
            long used = long.MaxValue;
            foreach (var (k, e) in _entries)
                if (e.Bytes > 0 && e.Used < used && k != keep) { used = e.Used; oldest = k; }
            if (oldest is not { } o) return;
            Drop(o);
        }
    }

    /// <summary>True while something asked for is not there yet.</summary>
    public bool Busy
    {
        get
        {
            foreach (var e in _entries.Values) if (e.Loading > 0) return true;
            return false;
        }
    }

    public void Dispose() => Clear();
}
