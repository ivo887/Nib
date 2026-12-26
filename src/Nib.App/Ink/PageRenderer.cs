using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Nib.Core.Device;
using Nib.Core.Diagnostics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Input;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Windows.Foundation;
using Windows.UI;

namespace Nib.App.Ink;

/// <summary>Everything about the stroke currently being written that the renderer needs.</summary>
internal sealed class WetInk
{
    public PenKind Kind;
    public uint Color;
    public float Width;
    public PenDynamics Dynamics = PenDynamics.Default;
    public StrokeFlags Flags;
    public int Drawn;
}

/// <summary>
/// GPU renderer for the page on the ink thread. A frame is: cached tiles (paper + committed ink + text),
/// the selection being dragged, the active ("wet") stroke drawn incrementally into its own layer, the
/// predicted tail, and overlays (lasso, handles, cursors). Committed ink is never redrawn per frame,
/// so a page with 10,000+ strokes pans as fast as an empty one.
/// </summary>
internal sealed partial class PageRenderer : IPageObserver, IPagePainter, IDisposable
{
    private float _fineBudgetMs = 4f;
    private float _tileBudgetScale = 1f;
    private int _workerParallelism = 4;
    private bool _skipPaperShadow;
    private bool _simplePointerHalo;
    public LowLatencyMode LowLatencyMode { get; set; } = LowLatencyMode.Off;
    public double TargetFps { get; set; } = 60.0;
    private const float PageSwitchBudgetMs = 60f;
    private const int CoarseKeyDelta = 64; // 4× lower resolution fallback tiles
    // While the view is moving, new tiles per frame are also capped by count: the time budgets only see the CPU side of a
    // raster, and the GPU work it queues (most of the cost on a 2.8K panel) landed in later frames and piled up during fast
    // touchpad flicks. Areas not reached yet show the coarse tile or the paper stand-in and sharpen over the next frames.
    private const int MaxNewTilesWhileMoving = 2;
    private const int MaxNewCoarseTilesWhileMoving = 1;

    private CanvasDevice _device;
    private PageSwapChain? _swap;
    internal PageSwapChain? SwapChain => _swap;
    public bool CanTear => _swap is { CanTear: true };
    /// <summary>Show frames without waiting for the display (needs <see cref="CanTear"/>).</summary>
    public bool PresentAtOnce { get; set; }
    /// <summary>How long handing over the last frame took: a few tenths of a millisecond, or most of a refresh when it waited for the display.</summary>
    internal float LastPresentMs { get; private set; }
    private readonly TileCache _tiles;
    private readonly StrokeGeometryBuilder _builder = new();
    private readonly WetStrokeGeometryBuilder _wetBuilder = new();
    private Win2DRunSink _wetSink; // bakes confirmed segments onto _wet (replaced by ResetDevice)
    private Win2DRunSink _wetLiveSink; // draws live trailing tail + prediction directly onto the frame
    private Win2DRunSink? _buildSink;
    private readonly Win2DBackgroundSink _bg = new();
    private readonly Win2DShapeCanvas _shapes = new();
    private readonly List<Stroke> _query = new(512);
    private readonly List<TextContainer> _textQuery = new(32);
    private readonly HashSet<long> _hidden = new();
    private readonly PaintOrder _order = new();
    /// <summary>Pictures and PDF pages in view.</summary>
    public ImageCache Images { get; }
    /// <summary>Strips of tape the user has lifted: what is under them shows. Lasts until another page is opened.</summary>
    public readonly HashSet<long> Lifted = new();
    private static readonly Comparison<Stroke> ByZ = static (a, b) => a.Z.CompareTo(b.Z);
    private static readonly Comparison<TextContainer> TextByZ = static (a, b) => a.Z.CompareTo(b.Z);
    private CanvasRenderTarget? _wet;
    private CanvasDrawingSession? _wetSession;
    private CanvasDrawingSession? _wetLiveSession;
    private bool _wetClearWhite;
    private bool _wetHasBaked;
    /// <summary>
    /// Opacity for a layer that has to be a surface of its own. Direct2D turns a fully opaque layer with a straight clip into
    /// just the clip, and the Copy blend inside it would then cut through the page. Too close to 1 to change any pixel.
    /// </summary>
    internal const float RealLayer = 0.9995f;
    private RectF _wetPointBounds;
    /// <summary><see cref="_wet"/> as a brush; dropped together with it.</summary>
    private Microsoft.Graphics.Canvas.Brushes.CanvasImageBrush? _wetBrush;
    /// <summary>The part of the wet layer (DIPs) the active stroke has drawn into since the layer was cleared.</summary>
    private RectF _wetDirty = RectF.Empty;
    private CanvasStrokeStyle? _dash;
    private CanvasGeometry? _lassoGeom;
    private int _lassoGeomCount;
    private Page? _page;
    private float _w = 1, _h = 1, _scale = 1;
    private int _settledKey = int.MinValue;
    private bool _forceComplete = true;
    private long _lastFrameTicks;

    public ViewState View;
    public bool ZoomGestureActive;
    public bool PanGestureActive;
    /// <summary>True while an erase sweep is active: avoids GPU tessellation &amp; D2D lock contention on short-lived cut fragments.</summary>
    public bool IsErasing;
    public bool DarkMode { get; private set; }
    public long EditingTextId { get; set; }
    public RichText? EditingDraft { get; set; }
    public IReadOnlyDictionary<int, TagDefinition> Tags { get; set; } = new Dictionary<int, TagDefinition>();

    // Overlays set by the engine.
    public WetInk? Wet;
    public Func<ReadOnlySpan<InkPoint>>? WetPoints;
    public readonly List<Vector2> Predicted = new(16);
    public readonly List<Vector2> Lasso = new(512);
    public RectF SelectionBounds = RectF.Empty;
    public Matrix3x2 SelectionTransform = Matrix3x2.Identity;
    public IReadOnlyList<Stroke>? SelectionStrokes;
    public IReadOnlyList<TextContainer>? SelectionTexts;
    public IReadOnlyList<ImageItem>? SelectionImages;
    /// <summary>The picture being cropped, as it will look, and null otherwise. Drawn over the page with the rest of it dimmed.</summary>
    public ImageItem? Cropping;
    /// <summary>Tape being pulled over the page.</summary>
    public Stroke? TapePreview;
    public Vector2? Hover;
    /// <summary>User-chosen pointer look. Written and read on the ink thread.</summary>
    public PointerSettings Pointer = new();
    public Footprint HoverFootprint;
    public bool HoverEraser;
    public float EraserRadiusDips = 7;
    public uint HoverColor;
    public float? InsertSpaceAt;
    public float InsertSpaceDelta;
    public bool InsertSpaceVertical = true;

    // The hover pointer as the last presented frame drew it (see HoverChanged).
    private Vector2? _shownHover;
    private ViewState _shownView;
    private PointerSettings? _shownPointer;
    private Footprint _shownFootprint;
    private bool _shownEraser;
    private uint _shownHoverColor;
    private float _shownEraserRadius;

    private bool HoverVisible => Hover is not null && (HoverEraser || Pointer.Style != PointerStyle.None);

    public CanvasDevice Device => _device;
    public Page? Page => _page;
    public float Width => _w;
    public float Height => _h;
    public float Scale => _scale;

    public PageRenderer(CanvasDevice device)
    {
        _device = device;
        _tiles = new TileCache(device);
        Images = new ImageCache(device) { PostToInk = a => PostToInk?.Invoke(a), Loaded = OnPictureLoaded };
        _wetSink = new Win2DRunSink(device) { Immediate = DrawWetRun, TrackBounds = true };
        _wetLiveSink = new Win2DRunSink(device) { Immediate = DrawWetLiveRun, TrackBounds = false };
    }

    private uint _deskLight = 0xFFF1F2F5u, _deskDark = 0xFF15161Au, _paperDark = 0xFF1C1C21u;
    private uint _accentLight = 0xFF2B6CB0u, _accentDark = 0xFF6EB3FFu;

    private uint MapOnNote(uint c) => NotePaper.TextForDisplay(Map(c), DarkMode);

    private uint Map(uint c)
    {
        if (!DarkMode) return c;
        if (!TrueBlack && (c & 0x00FFFFFFu) == 0x00FFFFFFu)
            return (c & 0xFF000000u) | (_paperDark & 0x00FFFFFFu);
        return ColorUtil.ToDarkMode(c, TrueBlack);
    }
    private Color DeskColor => Colors2D.From(DarkMode ? _deskDark : _deskLight);

    public bool ApplyThemeColors(uint deskLight, uint deskDark, uint accentLight, uint accentDark, uint paperDark = 0xFF1C1C21u)
    {
        bool deskChanged = _deskLight != deskLight || _deskDark != deskDark || _paperDark != paperDark;
        bool accentChanged = _accentLight != accentLight || _accentDark != accentDark;
        _deskLight = deskLight;
        _deskDark = deskDark;
        _paperDark = paperDark;
        _accentLight = accentLight;
        _accentDark = accentDark;
        if (deskChanged)
        {
            ApplyPictureLook();
            _tiles.Clear();
            _forceComplete = true;
        }
        return deskChanged || accentChanged;
    }

    // ------------------------------------------------------------------ setup

    public void AttachSwapChain(PageSwapChain swap, float w, float h, float scale)
    {
        _swap?.Dispose();
        _swap = swap;
        _w = w; _h = h; _scale = scale;
        UpdateBudget();
        _forceComplete = true;
    }

    /// <summary>False when the swap chain has to be made again for the new size.</summary>
    public bool Resize(float w, float h, float scale)
    {
        if (_swap is null) return true;
        if (w == _w && h == _h && scale == _scale) return true;
        _w = MathF.Max(w, 1); _h = MathF.Max(h, 1); _scale = scale;
        bool resized = _swap.Resize(_w, _h, 96f * _scale);
        ResetWet();
        UpdateBudget();
        _forceComplete = true; // resize must never show blank areas
        return resized;
    }

    /// <summary>Smoothing of ink edges. The stroke being written always has Direct2D's own (or none); it gets the chosen level when it is finished.</summary>
    public AntiAliasing AntiAliasing
    {
        get => _antiAliasing;
        set
        {
            if (value == _antiAliasing) return;
            _antiAliasing = value;
            _tiles.Clear();
            DropLargeTile();
        }
    }

    private AntiAliasing _antiAliasing;
    private readonly CanvasRenderTarget?[] _largeTiles = new CanvasRenderTarget?[2]; // one tile at 2 and at 4 times the size, shared by all of them

    private void DropLargeTile()
    {
        for (int i = 0; i < _largeTiles.Length; i++)
        {
            _largeTiles[i]?.Dispose();
            _largeTiles[i] = null;
        }
    }

    private CanvasRenderTarget LargeTile(int scale)
    {
        ref var tile = ref _largeTiles[scale == 2 ? 0 : 1];
        if (tile is not null && !ReferenceEquals(tile.Device, _device)) { tile.Dispose(); tile = null; }
        return tile ??= new CanvasRenderTarget(_device, TileMath.TileSize * scale, TileMath.TileSize * scale, 96f);
    }

    public void ApplyTuning(HardwareTuning tuning)
    {
        _fineBudgetMs = Math.Clamp(tuning.TileFineBudgetMs, 1.5f, 8f);
        _tileBudgetScale = Math.Clamp(tuning.TileBudgetScale, 0.35f, 1.5f);
        _workerParallelism = Math.Clamp(tuning.WorkerParallelism, 1, 8);
        bool shadowChanged = _skipPaperShadow != tuning.SkipPaperShadow;
        _skipPaperShadow = tuning.SkipPaperShadow;
        _simplePointerHalo = tuning.SimplePointerHalo;
        _tiles.PoolCap = Math.Clamp(tuning.TilePoolCap, 8, 64);
        _tiles.TrimAgeFrames = Math.Clamp(tuning.TileTrimAgeFrames, 4, 60);
        StrokeVisual.FlatteningTolerance = Math.Clamp(tuning.FlatteningTolerance, 0.03f, 0.25f);
        StrokeVisual.MaxCachedRuns = Math.Clamp(tuning.MaxCachedStrokeRuns, 1000, 12000);
        UpdateBudget();
        _tiles.TrimToBudget();
        if (shadowChanged) _tiles.Clear();
    }

    public void TrimIdleMemory()
    {
        _tiles.TrimPool();
        DropLargeTile();
        if (Wet is null && _wet is not null)
        {
            _wetBrush?.Dispose();
            _wetBrush = null;
            _wet.Dispose();
            _wet = null;
        }
    }

    private void UpdateBudget()
    {
        int across = (int)MathF.Ceiling(_w * _scale / TileMath.TileSize) + 1;
        int down = (int)MathF.Ceiling(_h * _scale / TileMath.TileSize) + 1;
        int scaled = (int)MathF.Ceiling((across * down * 3 + 8) * _tileBudgetScale);
        int minBudget = Math.Max(across * down + 4, 16);
        int maxBudget = _tileBudgetScale < 0.6f ? 56 : (_tileBudgetScale < 0.85f ? 96 : 160);
        _tiles.Budget = Math.Clamp(scaled, minBudget, Math.Max(minBudget, maxBudget));
    }

    public void SetPage(Page page)
    {
        if (ReferenceEquals(page, _page)) return;
        _page?.RemoveObserver(this);
        _page = page;
        page.AddObserver(this);
        _hidden.Clear();
        Lifted.Clear();
        Cropping = null;
        TapePreview = null;
        _settledKey = int.MinValue;
        _forceComplete = true;
        ResetWet();
    }

    /// <summary>Dark pages with pure black paper (OLED: those pixels switch off).</summary>
    public bool TrueBlack { get; private set; }

    public void SetDarkMode(bool dark, bool trueBlack)
    {
        if (dark == DarkMode && trueBlack == TrueBlack) return;
        DarkMode = dark;
        TrueBlack = trueBlack;
        ApplyPictureLook();
        _tiles.Clear();
        if (_page is not null)
            foreach (var t in _page.Texts) { (t.RenderCache as IDisposable)?.Dispose(); t.RenderCache = null; }
        if (Wet is not null) ResetWet();
        _forceComplete = true;
    }

    public void ResetDevice(CanvasDevice device)
    {
        _device = device;
        _buildSink = null;
        _wetSink = new Win2DRunSink(device) { Immediate = DrawWetRun, TrackBounds = true };
        _wetLiveSink = new Win2DRunSink(device) { Immediate = DrawWetLiveRun, TrackBounds = false };
        _tiles.ResetDevice(device);
        Images.ResetDevice(device);
        _lassoGeom?.Dispose(); _lassoGeom = null; _lassoGeomCount = 0;
        _wetSession?.Dispose(); _wetSession = null;
        _wetLiveSession = null;
        _wetHasBaked = false;
        _wetDirty = RectF.Empty;
        _wetBrush?.Dispose();
        _wetBrush = null;
        _wet?.Dispose(); _wet = null;
        _swap?.Dispose();
        _swap = null;
        _forceComplete = true;
    }

    /// <summary>Takes the selection out of the tiles while it is dragged (the overlay draws it meanwhile).</summary>
    public void Hide(Selection sel)
    {
        if (_page is null) return;
        foreach (var s in sel.Strokes)
            if (_hidden.Add(s.Id)) _tiles.Invalidate(_page.Id, s.Bounds);
        foreach (var t in sel.Texts)
            if (_hidden.Add(t.Id)) InvalidateText(t);
        foreach (var i in sel.Images) Hide(i);
    }

    public void Hide(ImageItem i)
    {
        if (_page is not null && _hidden.Add(i.Id)) _tiles.Invalidate(_page.Id, i.Bounds.Inflate(1));
    }

    public void UnhideAll()
    {
        if (_page is null) return;
        foreach (var id in _hidden)
        {
            if (_page.FindStroke(id) is { } s) _tiles.Invalidate(_page.Id, s.Bounds);
            else if (_page.FindText(id) is { } t) InvalidateText(t);
            else if (_page.FindImage(id) is { } i) _tiles.Invalidate(_page.Id, i.Bounds.Inflate(1));
        }
        _hidden.Clear();
    }

    public void InvalidateText(TextContainer? t)
    {
        if (t is null || _page is null) return;
        _tiles.Invalidate(_page.Id, t.Bounds.Inflate(t.IsNote ? CardArt.Shadow : 4));
        if (t.RenderCache is TextVisual v) _tiles.Invalidate(_page.Id, RectF.FromXYWH(t.X - TextContainer.TagGutter, t.Y, t.Width + TextContainer.TagGutter, v.Height).Inflate(4));
    }

    // ------------------------------------------------------------------ IPageObserver

    public void OnStrokesChanged(Page page, IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> added)
    {
        if (removed.Count == 0)
        {
            // A fill paints underneath the ink, so it can't simply be drawn over the tiles: repaint what it covers.
            foreach (var s in added)
                if (s.IsFill || !IsOnTop(page, s)) _tiles.Invalidate(page.Id, s.Bounds);
                else _tiles.AppendStroke(page.Id, s);
            return;
        }
        if (page.DirtyHint is { } hint)
        {
            if (added.Count > 0 && PostToInk is not null)
            {
                // An eraser cut made new pieces. Build lightweight CPU geometry off-thread (skipping GPU tessellation while
                // erasing so we never contend on the D2D device lock or tessellate ephemeral pieces that get cut again next frame).
                long pid = page.Id;
                PrepareAsync(added, () => { _tiles.Invalidate(pid, hint); NeedFrame?.Invoke(); }, warm: !IsErasing);
                return;
            }
            // An eraser sweep changed only the area around the eraser; the rest of the old strokes looks the same.
            _tiles.Invalidate(page.Id, hint);
            return;
        }
        for (int i = 0; i < removed.Count; i++) _tiles.Invalidate(page.Id, removed[i].Bounds);
        for (int i = 0; i < added.Count; i++) _tiles.Invalidate(page.Id, added[i].Bounds);
    }

    /// <summary>Whether a stroke that joins the page is above everything there, so it can be drawn over the finished tiles.</summary>
    private static bool IsOnTop(Page page, Stroke s)
    {
        if (page.Layout.Layers is not null)
        {
            if (!page.IsVisible(s.Layer)) return false;
            var layers = PageLayers.Of(page.Layout);
            for (int l = PageLayers.IndexOf(page.Layout, s.Layer) + 1; l < layers.Count; l++) if (!layers[l].Hidden) return false;
        }
        foreach (var i in page.Images) if (i.Z > s.Z) return false;
        if (page.Texts.Count > 0 && page.Texts[^1].Z > s.Z)
            foreach (var t in page.Texts) if (t.IsNote && t.Z > s.Z && t.NoteRect.Intersects(s.Bounds)) return false;
        return true;
    }

    public void OnImageChanged(Page page, ImageItem? oldImage, ImageItem? newImage)
    {
        if (oldImage is not null) _tiles.Invalidate(page.Id, oldImage.Bounds.Inflate(1));
        if (newImage is not null) _tiles.Invalidate(page.Id, newImage.Bounds.Inflate(1));
    }

    private void OnPictureLoaded(string asset, int pdfPage)
    {
        if (_page is null) return;
        foreach (var i in _page.Images)
            if (i.AssetId == asset && i.PageIndex == pdfPage) _tiles.Invalidate(_page.Id, i.Bounds.Inflate(1));
        NeedFrame?.Invoke();
    }

    /// <summary>PDF pages turn dark together with the paper.</summary>
    private void ApplyPictureLook() => Images.SetLook(DarkMode, Map(0xFFFFFFFFu), Map(0xFF000000u));

    /// <summary>Lifts a strip of tape, or puts it back.</summary>
    public void ToggleTape(Stroke tape)
    {
        if (!Lifted.Remove(tape.Id)) Lifted.Add(tape.Id);
        if (_page is not null) _tiles.Invalidate(_page.Id, tape.Bounds.Inflate(1));
    }

    public void OnTextChanged(Page page, TextContainer? oldText, TextContainer? newText)
    {
        InvalidateText(oldText);
        InvalidateText(newText);
    }

    public void OnLayoutChanged(Page page, PageLayout oldLayout)
    {
        if (oldLayout with { SheetCount = page.Layout.SheetCount } == page.Layout && page.Layout.Mode == PageMode.Fixed)
        {
            // Only sheets were added: repaint just the area below the old last sheet.
            _tiles.Invalidate(page.Id, new RectF(-1e6f, oldLayout.Bounds.Bottom - 2, 1e6f, 1e7f));
            return;
        }
        _tiles.RemovePage(page.Id);
        _forceComplete = true;
    }

    public void OnTitleChanged(Page page) { }

    // ------------------------------------------------------------------ visuals

    private StrokeVisual GetVisual(Stroke s)
    {
        if (s.RenderCache is StrokeVisual v)
        {
            if (ReferenceEquals(v.Device, _device)) return v;
            v.Dispose(); // made on a device that was lost
        }
        var sink = _buildSink ??= new Win2DRunSink(_device);
        sink.Reset();
        try
        {
            _builder.Build(s, sink);
            v = sink.TakeVisual();
        }
        catch
        {
            sink.Reset();
            throw;
        }
        s.RenderCache = v;
        return v;
    }

    /// <summary>Set by the engine: runs an action on the ink thread / asks for another frame.</summary>
    public Action<Action>? PostToInk;
    public Action? NeedFrame;

    [ThreadStatic] private static StrokeGeometryBuilder? t_workerBuilder;
    [ThreadStatic] private static Win2DRunSink? t_workerSink;
    [ThreadStatic] private static CanvasDevice? t_workerDevice;

    private static StrokeVisual BuildVisualOnWorker(CanvasDevice device, Stroke s, bool warm = true)
    {
        var builder = t_workerBuilder ??= new StrokeGeometryBuilder();
        if (!ReferenceEquals(t_workerDevice, device) || t_workerSink is null)
        {
            t_workerDevice = device;
            t_workerSink = new Win2DRunSink(device);
        }
        var sink = t_workerSink;
        sink.Reset();
        try
        {
            builder.Build(s, sink);
            var v = sink.TakeVisual();
            if (warm) v.Warm();
            return v;
        }
        catch
        {
            sink.Reset();
            throw;
        }
    }

    /// <summary>Single-stroke fast path for pen-up commit: zero list/array/Parallel overhead.</summary>
    public void PrepareAsync(Stroke stroke, Action onReady, bool warm = true)
    {
        var post = PostToInk;
        var device = _device;
        if (post is null || (stroke.RenderCache is StrokeVisual ready && ReferenceEquals(ready.Device, device) && (!warm || ready.IsWarmed)))
        {
            onReady();
            return;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            StrokeVisual? v = null;
            try { v = BuildVisualOnWorker(device, stroke, warm); }
            catch (Exception) { /* the ink thread builds it itself if this failed */ }
            post(() =>
            {
                if (v is not null)
                {
                    if (ReferenceEquals(device, _device) && (stroke.RenderCache is null || (warm && stroke.RenderCache is StrokeVisual existing && !existing.IsWarmed)))
                    {
                        (stroke.RenderCache as IDisposable)?.Dispose();
                        stroke.RenderCache = v;
                    }
                    else v.Dispose();
                }
                onReady();
            });
        });
    }

    /// <summary>
    /// Builds (and optionally tessellates) the visuals of <paramref name="strokes"/> on worker threads, then (on the ink thread)
    /// attaches them and calls <paramref name="onReady"/>. Small batches run on one worker to save battery and thread-wakeup overhead.
    /// </summary>
    public void PrepareAsync(IReadOnlyList<Stroke> strokes, Action onReady, bool warm = true)
    {
        var post = PostToInk;
        var device = _device;
        var todo = new List<Stroke>(strokes.Count);
        for (int i = 0; i < strokes.Count; i++) if (strokes[i].RenderCache is null) todo.Add(strokes[i]);
        if (todo.Count == 0 || post is null) { onReady(); return; }
        if (todo.Count == 1) { PrepareAsync(todo[0], onReady, warm); return; }
        System.Threading.Tasks.Task.Run(() =>
        {
            var visuals = new StrokeVisual?[todo.Count];
            int maxPar = _workerParallelism;
            if (todo.Count >= 8 && maxPar > 1)
            {
                var opts = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = maxPar };
                System.Threading.Tasks.Parallel.For(0, todo.Count, opts, i =>
                {
                    try { visuals[i] = BuildVisualOnWorker(device, todo[i], warm); }
                    catch (Exception) { /* the ink thread builds it itself if this failed */ }
                });
            }
            else
            {
                for (int i = 0; i < todo.Count; i++)
                {
                    try { visuals[i] = BuildVisualOnWorker(device, todo[i], warm); }
                    catch (Exception) { }
                }
            }
            post(() =>
            {
                bool sameDevice = ReferenceEquals(device, _device);
                for (int i = 0; i < todo.Count; i++)
                {
                    if (visuals[i] is not { } v) continue;
                    if (sameDevice && todo[i].RenderCache is null) todo[i].RenderCache = v; else v.Dispose();
                }
                onReady();
            });
        });
    }

    /// <summary>Builds stroke geometry ahead of time (called on a background thread for preloaded pages).</summary>
    public static void Prepare(CanvasDevice device, Page page, StrokeGeometryBuilder builder, int maxParallelism = 4)
    {
        var strokes = page.Strokes;
        if (strokes.Count >= 64 && maxParallelism > 1)
        {
            var opts = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(maxParallelism, 1, 8) };
            System.Threading.Tasks.Parallel.For(0, strokes.Count, opts, i =>
            {
                var s = strokes[i];
                if (s.RenderCache is not null) return;
                s.RenderCache = BuildVisualOnWorker(device, s, warm: false);
            });
            return;
        }
        var seqSink = new Win2DRunSink(device);
        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.RenderCache is not null) continue;
            seqSink.Reset();
            builder.Build(s, seqSink);
            s.RenderCache = seqSink.TakeVisual();
        }
    }

    /// <summary>
    /// Tessellates prepared strokes, on one worker thread: Direct2D does this under a lock, so more threads only wait for each
    /// other and for the ink thread. Strokes that were drawn, erased or released meanwhile are skipped.
    /// </summary>
    public static void Warm(IReadOnlyList<StrokeVisual> visuals)
    {
        for (int i = 0; i < visuals.Count; i++) visuals[i].Warm();
    }

    /// <summary>The prepared strokes of a page not yet shown, split into those touching <paramref name="first"/> and the rest.</summary>
    public static (List<StrokeVisual> Near, List<StrokeVisual> Far) Split(Page page, RectF first)
    {
        var strokes = page.Strokes;
        var near = new List<StrokeVisual>(strokes.Count);
        var rest = new List<StrokeVisual>();
        foreach (var s in strokes)
            if (s.RenderCache is StrokeVisual v) (s.Bounds.Intersects(first) ? near : rest).Add(v);
        return (near, rest);
    }

    public TextVisual GetTextVisual(TextContainer t)
    {
        bool editing = t.Id == EditingTextId && EditingDraft is not null;
        if (!editing && t.RenderCache is TextVisual v && !v.IsDisposed && ReferenceEquals(v.Device, _device)) return v;
        var visual = new TextVisual(_device, t, editing ? EditingDraft : null);
        if (!editing)
        {
            t.RenderCache = visual;
            _page?.UpdateMeasuredHeight(t.Id, visual.Height);
        }
        return visual;
    }

    private void DrawStroke(CanvasDrawingSession ds, Stroke s, bool allowTessellate, ref CanvasBlend activeBlend)
    {
        var v = GetVisual(s);
        // On dark pages translucent ink is drawn with alpha. A stroke whose strength follows the pen is several runs that overlap
        // where they meet; composited one by one those overlaps showed as brighter bands across the stroke. In a layer of its
        // own each run replaces what it covers instead, so the stroke reaches the page as one piece.
        bool asOnePiece = DarkMode && v.Geometries.Length > 1 && v.Runs[0].Multiply;
        Microsoft.Graphics.Canvas.CanvasActiveLayer? layer = null;
        if (asOnePiece)
        {
            if (activeBlend != CanvasBlend.SourceOver) { ds.Blend = CanvasBlend.SourceOver; activeBlend = CanvasBlend.SourceOver; }
            var b = s.Bounds.Inflate(1f);
            layer = ds.CreateLayer(RealLayer, new Rect(b.Left, b.Top, b.Width, b.Height));
        }
        for (int i = 0; i < v.Geometries.Length; i++)
        {
            var cached = (allowTessellate && !IsErasing) ? v.TryFill(i) : v.PeekFill(i);
            ref readonly var run = ref v.Runs[i];
            CanvasBlend needed = asOnePiece ? CanvasBlend.Copy : (run.Multiply && !DarkMode) ? CanvasBlend.Min : CanvasBlend.SourceOver;
            if (activeBlend != needed) { ds.Blend = needed; activeBlend = needed; }
            uint fill = run.Multiply
                ? (DarkMode ? ((ColorUtil.ToDarkMode(run.BaseColor, TrueBlack) & 0x00FFFFFF) | ((uint)(run.Strength * 200) << 24)) : run.FillColor)
                : Map(run.FillColor);
            if (cached is not null) ds.DrawCachedGeometry(cached, Colors2D.From(fill));
            else ds.FillGeometry(v.Geometries[i], Colors2D.From(fill));
        }
        if (layer is not null)
        {
            ds.Blend = CanvasBlend.SourceOver;
            activeBlend = CanvasBlend.SourceOver;
            layer.Dispose();
        }
    }

    private void DrawStroke(CanvasDrawingSession ds, Stroke s, bool allowTessellate = true)
    {
        var blend = CanvasBlend.SourceOver;
        DrawStroke(ds, s, allowTessellate, ref blend);
        if (blend != CanvasBlend.SourceOver) ds.Blend = CanvasBlend.SourceOver;
    }

    private void FillRun(CanvasDrawingSession ds, CanvasGeometry g, in StrokeRun run)
    {
        if (run.Multiply)
        {
            if (!DarkMode)
            {
                // Darken blend: translucent ink never stacks, and dark ink below stays dark.
                ds.Blend = CanvasBlend.Min;
                ds.FillGeometry(g, Colors2D.From(run.FillColor));
                ds.Blend = CanvasBlend.SourceOver;
            }
            else
            {
                uint c = ColorUtil.ToDarkMode(run.BaseColor, TrueBlack);
                ds.FillGeometry(g, Colors2D.From((c & 0x00FFFFFF) | ((uint)(run.Strength * 200) << 24)));
            }
        }
        else
        {
            ds.FillGeometry(g, Colors2D.From(Map(run.FillColor)));
        }
    }

    // ------------------------------------------------------------------ tiles

    /// <param name="ss">Supersampling: drawn this many times larger in each direction, then scaled down into the tile.</param>
    private void RasterTile(TileKey key, TileEntry entry, bool allowTessellate = true, int ss = 1)
    {
        if (ss <= 1)
        {
            RasterTile(key, entry, entry.Target, allowTessellate, 1);
            return;
        }
        var large = LargeTile(ss);
        if (RasterTile(key, entry, large, allowTessellate, ss) is not { } drawn) return;
        // Halved until it fits: linear filtering then averages blocks of 2 x 2 pixels exactly.
        for (var from = large; ss > 1; ss /= 2)
        {
            var to = ss == 2 ? entry.Target : LargeTile(ss / 2);
            double k = ss / 2;
            using (var ds = to.CreateDrawingSession())
            {
                ds.Antialiasing = CanvasAntialiasing.Aliased;
                ds.Blend = CanvasBlend.Copy;
                ds.DrawImage(from, new Rect(drawn.X * k, drawn.Y * k, drawn.Width * k, drawn.Height * k),
                    new Rect(drawn.X * ss, drawn.Y * ss, drawn.Width * ss, drawn.Height * ss), 1f, CanvasImageInterpolation.Linear);
            }
            from = to;
        }
    }

    /// <returns>The part of the tile that was painted, in tile pixels; null for nothing.</returns>
    private Rect? RasterTile(TileKey key, TileEntry entry, CanvasRenderTarget target, bool allowTessellate, int ss)
    {
        var page = _page!;
        float ppu = TileMath.PixelsPerUnit(key.ZoomKey);
        var painted = new Rect(0, 0, TileMath.TileSize, TileMath.TileSize);
        var rect = TileMath.TileRect(key.X, key.Y, ppu);
        using var ds = target.CreateDrawingSession();
        // A patch (an eraser sweep) repaints only its own pixels: clip to them and look up only what touches them.
        RectF? patch = entry.Dirty ? entry.DirtyRect : null;
        // Cleared first: measuring a text for the first time can add a sheet and mark this very tile again.
        entry.Dirty = false;
        entry.DirtyRect = null;
        entry.PendingAdds = null;
        Microsoft.Graphics.Canvas.CanvasActiveLayer? clip = null;
        if (patch is { } pr)
        {
            float ox = key.X * (float)TileMath.TileSize, oy = key.Y * (float)TileMath.TileSize;
            float x0 = MathF.Max(0, MathF.Floor(pr.Left * ppu - ox) - 1), y0 = MathF.Max(0, MathF.Floor(pr.Top * ppu - oy) - 1);
            float x1 = MathF.Min(TileMath.TileSize, MathF.Ceiling(pr.Right * ppu - ox) + 1), y1 = MathF.Min(TileMath.TileSize, MathF.Ceiling(pr.Bottom * ppu - oy) + 1);
            if (x1 <= x0 || y1 <= y0) return null;
            painted = new Rect(x0, y0, x1 - x0, y1 - y0);
            clip = ds.CreateLayer(1f, new Rect(x0 * ss, y0 * ss, (x1 - x0) * ss, (y1 - y0) * ss));
            rect = RectF.FromXYWH((x0 + ox) / ppu, (y0 + oy) / ppu, (x1 - x0) / ppu, (y1 - y0) / ppu);
        }
        ds.Clear(DeskColor);
        ds.Transform = Matrix3x2.CreateScale(ppu * ss) * Matrix3x2.CreateTranslation(-key.X * TileMath.TileSize * ss, -key.Y * TileMath.TileSize * ss);

        var layout = page.Layout;
        if (layout.Mode == PageMode.Fixed && !_skipPaperShadow)
        {
            // Soft sheet shadow + whisper hairline frame, then paper.
            var b = layout.Bounds;
            if (b.Inflate(6).Intersects(rect))
            {
                ds.FillRectangle(b.Left + 1f, b.Top + 2f, b.Width, b.Height, DarkMode ? Colors2D.From(0xFF0A0A0C) : Colors2D.From(0xFFDADCE2));
                ds.DrawRectangle(b.Left, b.Top, b.Width, b.Height, DarkMode ? Colors2D.From(0x22FFFFFF) : Colors2D.From(0xFFE2E4EA), 1f / ppu);
            }
        }
        _bg.Session = ds;
        _bg.MinLineWidth = 0.7f / ppu;
        _bg.MapColor = Map;
        _bg.ResetColorCache();
        BackgroundPattern.Emit(layout, rect, ppu / _scale, _bg);
        if (layout.Mode == PageMode.Fixed && layout.SheetCount > 1)
        {
            _dash ??= new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash, StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };
            var breakColor = DarkMode ? Colors2D.From(0xFF3A3A40) : Colors2D.From(0xFFC4C4CC);
            float breakW = 1.2f / ppu;
            for (int i = 1; i < layout.SheetCount; i++)
            {
                float y = i * layout.SheetHeight;
                if (y >= rect.Top && y <= rect.Bottom)
                    ds.DrawLine(0, y, layout.SheetWidth, y, breakColor, breakW, _dash);
            }
        }

        _query.Clear();
        page.StrokeIndex.Query(rect, _query);
        if (_query.Count > 1) _query.Sort(ByZ);
        _textQuery.Clear();
        if (page.Texts.Count > 0)
        {
            page.TextIndex.Query(rect.Inflate(TextContainer.TagGutter), _textQuery);
            if (_textQuery.Count > 1) _textQuery.Sort(TextByZ);
        }
        _paintTo = ds;
        _paintRect = rect;
        _paintPpu = ppu;
        _paintTessellate = allowTessellate;
        _paintBlend = CanvasBlend.SourceOver;
        if (AntiAliasing == AntiAliasing.Off) ds.Antialiasing = CanvasAntialiasing.Aliased;
        _order.Paint(layout, _query, _textQuery, page.Images, this);
        ResetPaintBlend();
        _paintTo = null;

        clip?.Dispose();
        if (entry.Dirty) _markedWhilePainting = true;
        return painted;
    }

    /// <summary>A tile went stale while it was painted: the frame has to be followed by another.</summary>
    private bool _markedWhilePainting;

    // ---- IPagePainter: called by _order while a tile is painted ----

    private CanvasDrawingSession? _paintTo;
    private RectF _paintRect;
    private float _paintPpu;
    private bool _paintTessellate;
    private CanvasBlend _paintBlend;

    private void ResetPaintBlend()
    {
        if (_paintBlend == CanvasBlend.SourceOver) return;
        _paintTo!.Blend = CanvasBlend.SourceOver;
        _paintBlend = CanvasBlend.SourceOver;
    }

    void IPagePainter.Stroke(Stroke s)
    {
        if (_hidden.Contains(s.Id)) return;
        if (s.IsTape) { ResetPaintBlend(); DrawTape(_paintTo!, s); }
        else DrawStroke(_paintTo!, s, _paintTessellate, ref _paintBlend);
    }

    void IPagePainter.Text(TextContainer t)
    {
        if (_hidden.Contains(t.Id)) return;
        ResetPaintBlend();
        DrawText(_paintTo!, t);
    }

    void IPagePainter.Image(ImageItem i)
    {
        if (_hidden.Contains(i.Id) || !i.Bounds.Intersects(_paintRect)) return;
        ResetPaintBlend();
        DrawPicture(_paintTo!, i, _paintPpu);
    }

    private void DrawText(CanvasDrawingSession ds, TextContainer t)
    {
        bool editing = t.Id == EditingTextId;
        var tv = GetTextVisual(t);
        if (t.IsNote)
        {
            // While it is typed in, a note has its light paper in every look, like the editor's own card: all text colors stay readable.
            var note = editing && tv.Height != t.MeasuredHeight ? t.WithMeasuredHeight(tv.Height) : t;
            CardArt.NotePaper(ds, note.NoteRect, editing ? t.Paper : NotePaper.ForDisplay(t.Paper, DarkMode, TrueBlack), DarkMode);
        }
        tv.Draw(ds, editing && t.IsNote ? static c => c : t.IsNote ? MapOnNote : Map, _shapes, Tags, drawText: !editing);
        if (!ReferenceEquals(t.RenderCache, tv) && !ReferenceEquals(_page?.FindText(t.Id)?.RenderCache, tv)) tv.Dispose();
    }

    private void DrawPicture(CanvasDrawingSession ds, ImageItem i, float pixelsPerUnit)
    {
        if (Images.Get(i, pixelsPerUnit, out bool failed) is { } b) CardArt.Picture(ds, i, b);
        else CardArt.Placeholder(ds, i, DarkMode, failed, 1f / pixelsPerUnit);
    }

    private void DrawTape(CanvasDrawingSession ds, Stroke s)
    {
        var v = GetVisual(s);
        bool lifted = Lifted.Contains(s.Id);
        uint color = NotePaper.TapeForDisplay(s.Color, DarkMode, TrueBlack);
        for (int i = 0; i < v.Geometries.Length; i++)
        {
            if (lifted)
            {
                ds.FillGeometry(v.Geometries[i], Colors2D.From((color & 0x00FFFFFFu) | 0x38000000u));
                ds.DrawGeometry(v.Geometries[i], Colors2D.From((color & 0x00FFFFFFu) | 0xB0000000u), 0.75f);
            }
            else ds.FillGeometry(v.Geometries[i], Colors2D.From(color));
        }
    }

    private void ApplyPendingAdds(TileKey key, TileEntry entry, int ss = 1)
    {
        if (entry.PendingAdds is null) return;
        float ppu = TileMath.PixelsPerUnit(key.ZoomKey);
        if (ss > 1)
        {
            // Supersampled ink can't be added on top of the finished tile: paint the part under the new strokes again.
            var area = RectF.Empty;
            foreach (var s in entry.PendingAdds) area = area.Union(s.Bounds);
            entry.Dirty = true;
            entry.DirtyRect = area.Inflate(2f / ppu);
            RasterTile(key, entry, allowTessellate: false, ss);
            return;
        }
        using var ds = entry.Target.CreateDrawingSession();
        ds.Transform = Matrix3x2.CreateScale(ppu) * Matrix3x2.CreateTranslation(-key.X * TileMath.TileSize, -key.Y * TileMath.TileSize);
        if (AntiAliasing == AntiAliasing.Off) ds.Antialiasing = CanvasAntialiasing.Aliased;
        var activeBlend = CanvasBlend.SourceOver;
        // Never synchronously tessellate on the ink thread when committing rapid strokes: use already-warmed fills or direct FillGeometry.
        foreach (var s in entry.PendingAdds)
            if (!_hidden.Contains(s.Id)) DrawStroke(ds, s, allowTessellate: false, ref activeBlend);
        if (activeBlend != CanvasBlend.SourceOver) ds.Blend = CanvasBlend.SourceOver;
        entry.PendingAdds = null;
    }

    /// <returns>True if some tiles are still low-resolution and another frame should follow.</returns>
    private bool DrawTiles(CanvasDrawingSession ds, ViewState view, long startTicks)
    {
        var page = _page!;
        int currentKey = TileMath.ZoomKey(view.Zoom * _scale);
        if (_settledKey == int.MinValue || !ZoomGestureActive || Math.Abs(currentKey - _settledKey) > 32) _settledKey = currentKey;
        int key = _settledKey;
        int coarse = key - CoarseKeyDelta;
        float ppu = TileMath.PixelsPerUnit(key);

        var visible = view.VisiblePageRect(_w, _h);
        if (page.Layout.Mode == PageMode.Fixed) visible = visible.Intersect(page.Layout.Bounds.Inflate(8));
        if (visible.IsEmpty) return false;

        TileMath.TileRange(visible, ppu, out int tx0, out int ty0, out int tx1, out int ty1);
        float targetFps = (float)Math.Max(TargetFps > 1 ? TargetFps : PerfCounters.Instance.RefreshHz, 30.0);
        float frameMs = 1000.0f / targetFps;
        float refreshCap = PanGestureActive ? frameMs * 0.30f : frameMs * 0.45f;
        float budget = _forceComplete ? PageSwitchBudgetMs : MathF.Max(1.5f, MathF.Min(_fineBudgetMs, refreshCap));
        float coarseBudget = _forceComplete
            ? PageSwitchBudgetMs
            : (PanGestureActive ? MathF.Max(budget * 1.35f, frameMs * 0.50f) : MathF.Max(budget * 1.55f, frameMs * 0.72f));
        bool allowTessellate = !ZoomGestureActive && !PanGestureActive && !IsErasing;
        bool pending = false;
        int ss = AntiAliasingRules.Scale(AntiAliasing);
        int dirtyRastered = 0, coarseRastered = 0, newRastered = 0;
        ds.Antialiasing = CanvasAntialiasing.Aliased; // tile edges meet exactly: no seams

        for (int ty = ty0; ty <= ty1; ty++)
        for (int tx = tx0; tx <= tx1; tx++)
        {
            var tk = new TileKey(page.Id, key, tx, ty);
            bool have = _tiles.TryGet(tk, out var entry);
            var tileRect = TileMath.TileRect(tx, ty, ppu);
            if (have && entry.Dirty)
            {
                // Always repaint at least one dirty tile immediately so edits feel instant; during rapid multi-tile erase sweeps,
                // defer overflow dirty tiles to the next VSync frame instead of blowing past the frame deadline.
                if (dirtyRastered == 0 || !IsErasing || ElapsedMs(startTicks) < budget * 1.5f)
                {
                    RasterTile(tk, entry, allowTessellate, ss);
                    dirtyRastered++;
                }
                else
                {
                    pending = true;
                }
            }
            else if (!have)
            {
                if (ElapsedMs(startTicks) < budget && (!PanGestureActive || newRastered < MaxNewTilesWhileMoving))
                {
                    entry = _tiles.Add(tk);
                    RasterTile(tk, entry, allowTessellate, ss);
                    newRastered++;
                    have = true;
                }
                else
                {
                    DrawCoarse(ds, view, page, coarse, tileRect, startTicks, coarseBudget, ref coarseRastered, ref pending);
                    pending = true;
                    continue;
                }
            }
            if (entry.PendingAdds is not null) ApplyPendingAdds(tk, entry, ss);
            DrawTileImage(ds, view, entry.Target, tileRect);
        }
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        _tiles.TrimAgeScale = Math.Max(1.0, LowLatencyRules.Multiplier(LowLatencyMode));
        if (!pending && !ZoomGestureActive) _tiles.TrimZoomLevels(page.Id, key, coarse);
        _forceComplete = false;
        pending |= _markedWhilePainting;
        _markedWhilePainting = false;
        return pending;
    }

    /// <summary>Low-resolution stand-in so newly revealed areas are never blank while sharp tiles render.</summary>
    private void DrawCoarse(CanvasDrawingSession ds, ViewState view, Page page, int coarseKey, RectF region,
        long startTicks, float coarseBudget, ref int coarseRastered, ref bool pending)
    {
        float cppu = TileMath.PixelsPerUnit(coarseKey);
        TileMath.TileRange(region, cppu, out int x0, out int y0, out int x1, out int y1);
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            var tileRect = TileMath.TileRect(x, y, cppu);
            var part = tileRect.Intersect(region);
            if (part.IsEmpty) continue;

            var ck = new TileKey(page.Id, coarseKey, x, y);
            if (!_tiles.TryGet(ck, out var e))
            {
                // During fast scrolling, never exceed coarseBudget rasterizing a huge 2048×2048 coarse tile on the ink thread;
                // draw an instant (< 0.05 ms) paper + ruling stand-in and finish crisp tiles over the next 1–2 VBlanks.
                if ((PanGestureActive && coarseRastered >= MaxNewCoarseTilesWhileMoving)
                    || ((PanGestureActive || coarseRastered > 0) && ElapsedMs(startTicks) >= coarseBudget))
                {
                    DrawPaperStandIn(ds, view, page.Layout, part);
                    pending = true;
                    continue;
                }
                e = _tiles.Add(ck);
                RasterTile(ck, e, allowTessellate: false);
                coarseRastered++;
            }
            else if (e.Dirty)
            {
                if (!PanGestureActive && coarseRastered == 0 || ElapsedMs(startTicks) < coarseBudget)
                {
                    RasterTile(ck, e, allowTessellate: false);
                    coarseRastered++;
                }
                else
                {
                    pending = true;
                }
            }
            if (e.PendingAdds is not null) ApplyPendingAdds(ck, e);
            var src = new Rect((part.Left - tileRect.Left) * cppu, (part.Top - tileRect.Top) * cppu, part.Width * cppu, part.Height * cppu);
            ds.DrawImage(e.Target, ScreenRect(view, part), src, 1f, CanvasImageInterpolation.Linear);
        }
    }

    private void DrawPaperStandIn(CanvasDrawingSession ds, ViewState view, PageLayout layout, RectF part)
    {
        var screenClip = ScreenRect(view, part);
        if (screenClip.Width <= 0 || screenClip.Height <= 0) return;
        using var layer = ds.CreateLayer(1f, screenClip);
        var oldTransform = ds.Transform;
        ds.Transform = view.PageToScreen;
        _bg.Session = ds;
        _bg.MinLineWidth = 0.7f / MathF.Max(view.Zoom * _scale, 0.1f);
        _bg.MapColor = Map;
        _bg.ResetColorCache();
        BackgroundPattern.Emit(layout, part, view.Zoom, _bg);
        ds.Transform = oldTransform;
    }

    private void DrawTileImage(CanvasDrawingSession ds, ViewState view, CanvasRenderTarget rt, RectF pageRect) =>
        ds.DrawImage(rt, ScreenRect(view, pageRect), new Rect(0, 0, TileMath.TileSize, TileMath.TileSize),
            1f, ZoomGestureActive || !TilesFitPixels(view) ? CanvasImageInterpolation.Linear : CanvasImageInterpolation.NearestNeighbor);

    /// <summary>At any other zoom copying tiles pixel by pixel would skip or repeat lines of small text.</summary>
    private bool TilesFitPixels(ViewState v)
    {
        float ppu = v.Zoom * _scale;
        return MathF.Abs(TileMath.PixelsPerUnit(TileMath.ZoomKey(ppu)) / ppu - 1f) < 2e-4f;
    }

    /// <summary>Page rect → DIP rect: snapped to device pixels at settled 1:1 zoom, or exact continuous float edges during live zoom so tiles never breathe by ±1 px.</summary>
    private Rect ScreenRect(ViewState v, RectF r)
    {
        if (ZoomGestureActive)
        {
            double zl = r.Left * v.Zoom + v.OffsetX;
            double zt = r.Top * v.Zoom + v.OffsetY;
            double zr = r.Right * v.Zoom + v.OffsetX;
            double zb = r.Bottom * v.Zoom + v.OffsetY;
            return new Rect(zl, zt, Math.Max(0, zr - zl), Math.Max(0, zb - zt));
        }
        double s = _scale;
        double l = Math.Round((r.Left * v.Zoom + v.OffsetX) * s) / s;
        double t = Math.Round((r.Top * v.Zoom + v.OffsetY) * s) / s;
        double rr = Math.Round((r.Right * v.Zoom + v.OffsetX) * s) / s;
        double b = Math.Round((r.Bottom * v.Zoom + v.OffsetY) * s) / s;
        return new Rect(l, t, Math.Max(0, rr - l), Math.Max(0, b - t));
    }

    // ------------------------------------------------------------------ wet ink

    public void BeginWet(WetInk wet)
    {
        Wet = wet;
        wet.Drawn = 0;
        _wetClearWhite = wet.Kind.IsMultiplyInk() && !DarkMode;
        _wetHasBaked = false;
        _wetDirty = RectF.Empty;
        _wetPointBounds = RectF.Empty;
        _wetSink.TakeBounds(); // drop anything left from an earlier stroke
        _wetBuilder.Begin(wet.Kind, wet.Color, wet.Width, wet.Dynamics, wet.Flags);
    }

    public void EndWet()
    {
        Wet = null;
        _wetHasBaked = false;
        _wetDirty = RectF.Empty;
        Predicted.Clear();
    }

    /// <summary>Called when the view changes mid-stroke: the wet layer is in screen space, so redraw it.</summary>
    public void ResetWet()
    {
        if (Wet is { } w) BeginWet(w);
        else
        {
            _wetSession?.Dispose();
            _wetSession = null;
            _wetHasBaked = false;
            _wetDirty = RectF.Empty;
            if (_wet is not null && (Math.Abs(_wet.Size.Width - _w) > 0.5 || Math.Abs(_wet.Size.Height - _h) > 0.5 || _wet.Dpi != 96f * _scale))
            {
                _wetBrush?.Dispose();
                _wetBrush = null;
                _wet.Dispose();
                _wet = null;
            }
        }
    }

    private void EnsureWetTarget()
    {
        if (_wet is not null && Math.Abs(_wet.Size.Width - _w) < 0.5 && Math.Abs(_wet.Size.Height - _h) < 0.5 && _wet.Dpi == 96f * _scale) return;
        _wetBrush?.Dispose();
        _wetBrush = null;
        _wet?.Dispose();
        _wet = new CanvasRenderTarget(_device, _w, _h, 96f * _scale);
    }

    private void DrawWetRun(CanvasGeometry g, StrokeRun run)
    {
        var ds = _wetSession!;
        if (run.Multiply && !DarkMode)
        {
            ds.Blend = CanvasBlend.Min;
            ds.FillGeometry(g, Colors2D.From(run.FillColor));
            ds.Blend = CanvasBlend.SourceOver;
        }
        else FillRun(ds, g, run);
    }

    private void DrawWetLiveRun(CanvasGeometry g, StrokeRun run) => FillRun(_wetLiveSession!, g, run);

    private void DrawWet(CanvasDrawingSession ds, ViewState view)
    {
        if (Wet is not { } wet || WetPoints is null) return;
        var pts = WetPoints();
        if (pts.Length == 0) return;

        _wetBuilder.Advance(wet.Flags, pts);
        // Same as a finished stroke on a dark page (see DrawStroke): the pieces replace each other where they overlap.
        bool asOnePiece = DarkMode && wet.Kind.IsMultiplyInk();
        if (asOnePiece)
            for (int i = Math.Clamp(wet.Drawn, 0, pts.Length); i < pts.Length; i++)
                _wetPointBounds = _wetPointBounds.Union(RectF.FromXYWH(pts[i].X, pts[i].Y, 0.01f, 0.01f));
        wet.Drawn = pts.Length;

        if (_wetBuilder.UnbakedSegments > 0)
        {
            if (!_wetHasBaked)
            {
                EnsureWetTarget();
                using (var clearDs = _wet!.CreateDrawingSession())
                    clearDs.Clear(_wetClearWhite ? Colors2D.From(0xFFFFFFFF) : Colors2D.From(0x00000000));
                _wetHasBaked = true;
            }
            using (_wetSession = _wet!.CreateDrawingSession())
            {
                _wetSession.Transform = view.PageToScreen;
                if (AntiAliasing == AntiAliasing.Off) _wetSession.Antialiasing = CanvasAntialiasing.Aliased;
                if (asOnePiece) _wetSession.Blend = CanvasBlend.Copy;
                _wetBuilder.BakeAll(_wetSink);
            }
            _wetSession = null;
            var b = _wetSink.TakeBounds();
            if (!b.IsEmpty)
            {
                var tl = view.ToScreen(b.Left, b.Top);
                var br = view.ToScreen(b.Right, b.Bottom);
                _wetDirty = _wetDirty.Union(new RectF(tl.X, tl.Y, br.X, br.Y));
            }
        }

        Microsoft.Graphics.Canvas.CanvasActiveLayer? layer = null;
        if (asOnePiece)
        {
            var b = _wetPointBounds;
            for (int i = 0; i < Predicted.Count; i++) b = b.Union(RectF.FromXYWH(Predicted[i].X, Predicted[i].Y, 0.01f, 0.01f));
            b = b.Inflate(NibModel.MaxExtent(wet.Kind, wet.Width) + 2f);
            var tl = view.ToScreen(b.Left, b.Top);
            var br = view.ToScreen(b.Right, b.Bottom);
            layer = ds.CreateLayer(RealLayer, new Rect(tl.X, tl.Y, Math.Max(1, br.X - tl.X), Math.Max(1, br.Y - tl.Y)));
        }

        // Composite only what the stroke has baked onto the wet layer.
        if (_wetHasBaked && _wet is not null && WetRect() is { } wr)
        {
            if (_wetClearWhite)
            {
                // Win2D refuses DrawImage under the Min blend ("not valid when Blend is set to Min"); a fill with the picture as
                // its brush is allowed. At 1:1 and whole pixels the two are the same.
                _wetBrush ??= new Microsoft.Graphics.Canvas.Brushes.CanvasImageBrush(_device, _wet) { Interpolation = CanvasImageInterpolation.NearestNeighbor };
                ds.Blend = CanvasBlend.Min;
                ds.FillRectangle(wr, _wetBrush);
                ds.Blend = CanvasBlend.SourceOver;
            }
            else
            {
                ds.DrawImage(_wet, wr, wr);
            }
        }

        // Live trailing tail + final cap + nib-accurate predicted tail: drawn directly onto the frame.
        var oldTransform = ds.Transform;
        ds.Transform = view.PageToScreen;
        if (asOnePiece) ds.Blend = CanvasBlend.Copy;
        _wetLiveSession = ds;
        if (AntiAliasing == AntiAliasing.Off) ds.Antialiasing = CanvasAntialiasing.Aliased;
        _wetBuilder.EmitLiveTail(CollectionsMarshal.AsSpan(Predicted), _wetLiveSink);
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        _wetLiveSession = null;
        ds.Transform = oldTransform;
        if (layer is not null)
        {
            ds.Blend = CanvasBlend.SourceOver;
            layer.Dispose();
        }
    }

    /// <summary>
    /// <see cref="_wetDirty"/> widened by two pixels for antialiasing and snapped out to whole device pixels inside the layer,
    /// so drawing it copies those pixels 1:1, exactly as drawing the whole layer did; null while the stroke has drawn nothing.
    /// </summary>
    private Rect? WetRect()
    {
        if (_wet is null || _wetDirty.IsEmpty) return null;
        double s = _wet.Dpi / 96.0;
        var size = _wet.SizeInPixels;
        double l = Math.Max(0, Math.Floor(_wetDirty.Left * s) - 2);
        double t = Math.Max(0, Math.Floor(_wetDirty.Top * s) - 2);
        double r = Math.Min(size.Width, Math.Ceiling(_wetDirty.Right * s) + 2);
        double b = Math.Min(size.Height, Math.Ceiling(_wetDirty.Bottom * s) + 2);
        if (r <= l || b <= t) return null;
        return new Rect(l / s, t / s, (r - l) / s, (b - t) / s);
    }

    // ------------------------------------------------------------------ overlays

    /// <summary>An area pointed out for a moment (a search result), page units.</summary>
    public RectF Marked { get; set; } = RectF.Empty;

    private void DrawOverlays(CanvasDrawingSession ds, ViewState view)
    {
        _dash ??= new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash, StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };
        uint accentArgb = DarkMode ? _accentDark : _accentLight;
        var accent = Colors2D.From(accentArgb);
        var handleFill = DarkMode ? Colors2D.From(0xFF1E1F24u) : Colors2D.From(0xFFFFFFFFu);

        // Selection being dragged: drawn live with its transform (hidden in the tiles meanwhile).
        if (_hidden.Count > 0 && Cropping is null) DrawDraggedCards(ds, view);
        if (SelectionStrokes is { Count: > 0 } sel && _hidden.Count > 0)
        {
            var old = ds.Transform;
            ds.Transform = SelectionTransform * view.PageToScreen;
            var activeBlend = CanvasBlend.SourceOver;
            for (int i = 0; i < sel.Count; i++) DrawStroke(ds, sel[i], allowTessellate: false, ref activeBlend);
            if (activeBlend != CanvasBlend.SourceOver) ds.Blend = CanvasBlend.SourceOver;
            ds.Transform = old;
        }

        if (!Marked.IsEmpty)
        {
            var tl = view.ToScreen(Marked.Left, Marked.Top);
            var br = view.ToScreen(Marked.Right, Marked.Bottom);
            var r = new Rect(tl.X - 5, tl.Y - 3, br.X - tl.X + 10, br.Y - tl.Y + 6);
            ds.FillRoundedRectangle(r, 6, 6, Colors2D.From((accentArgb & 0x00FFFFFFu) | 0x30000000u));
            ds.DrawRoundedRectangle(r, 6, 6, accent, 1.5f);
        }

        if (TapePreview is { } tape)
        {
            var old = ds.Transform;
            ds.Transform = view.PageToScreen;
            DrawTape(ds, tape);
            ds.Transform = old;
        }

        if (Cropping is { } crop) DrawCropping(ds, view, crop, accent, handleFill);
        else if (!SelectionBounds.IsEmpty)
        {
            var b = SelectionBounds.Transform(SelectionTransform);
            var tl = view.ToScreen(b.Left, b.Top);
            var br = view.ToScreen(b.Right, b.Bottom);
            var r = new Rect(tl.X - 6, tl.Y - 6, br.X - tl.X + 12, br.Y - tl.Y + 12);
            ds.DrawRectangle(r, accent, 1.25f, _dash);
            Span<Vector2> handles = stackalloc Vector2[4];
            FillSelectionHandles(r, handles);
            for (int i = 0; i < handles.Length; i++)
            {
                ds.FillCircle(handles[i], 6, handleFill);
                ds.DrawCircle(handles[i], 6, accent, 1.5f);
            }
            var top = new Vector2((float)(r.X + r.Width / 2), (float)r.Y);
            var rot = top - new Vector2(0, 22);
            ds.DrawLine(top, rot + new Vector2(0, 5.5f), accent, 1.25f);
            ds.FillCircle(rot, 5.5f, handleFill);
            ds.DrawCircle(rot, 5.5f, accent, 1.5f);
        }

        if (Lasso.Count > 1)
        {
            if (_lassoGeom is null || _lassoGeomCount != Lasso.Count)
            {
                _lassoGeom?.Dispose();
                using var pb = new CanvasPathBuilder(_device);
                pb.BeginFigure(Lasso[0]);
                for (int i = 1; i < Lasso.Count; i++) pb.AddLine(Lasso[i]);
                pb.EndFigure(CanvasFigureLoop.Open);
                _lassoGeom = CanvasGeometry.CreatePath(pb);
                _lassoGeomCount = Lasso.Count;
            }
            var old = ds.Transform;
            ds.Transform = view.PageToScreen;
            ds.DrawGeometry(_lassoGeom, accent, 1.5f / MathF.Max(view.Zoom, 0.1f), _dash);
            ds.Transform = old;
        }
        else if (_lassoGeom is not null)
        {
            _lassoGeom.Dispose();
            _lassoGeom = null;
            _lassoGeomCount = 0;
        }

        if (Ruler is { } ruler) DrawRuler(ds, view, ruler);

        if (InsertSpaceAt is { } at)
        {
            var insertFill = Colors2D.From((accentArgb & 0x00FFFFFFu) | 0x28000000u);
            if (InsertSpaceVertical)
            {
                float y = at * view.Zoom + view.OffsetY;
                float dy = InsertSpaceDelta * view.Zoom;
                if (MathF.Abs(dy) > 0.5f)
                    ds.FillRectangle(0, MathF.Min(y, y + dy), _w, MathF.Abs(dy), insertFill);
                ds.DrawLine(0, y, _w, y, accent, 1.5f, _dash);
            }
            else
            {
                float x = at * view.Zoom + view.OffsetX;
                float dx = InsertSpaceDelta * view.Zoom;
                if (MathF.Abs(dx) > 0.5f)
                    ds.FillRectangle(MathF.Min(x, x + dx), 0, MathF.Abs(dx), _h, insertFill);
                ds.DrawLine(x, 0, x, _h, accent, 1.5f, _dash);
            }
        }

        if (Hover is { } hp)
        {
            var c = view.ToScreen(hp.X, hp.Y);
            if (HoverEraser)
            {
                float er = MathF.Max(EraserRadiusDips, 3f);
                ds.FillCircle(c, er, DarkMode ? Colors2D.From(0x1CFFFFFF) : Colors2D.From(0x14000000));
                ds.DrawCircle(c, er, DarkMode ? Colors2D.From(0xAA000000) : Colors2D.From(0xCCFFFFFF), 2.5f);
                ds.DrawCircle(c, er, DarkMode ? Colors2D.From(0xFFE0E0E0) : Colors2D.From(0xFF404040), 1.15f);
            }
            else DrawPointer(ds, c, view.Zoom);
        }
    }

    /// <summary>Pictures, notes and text of a selection being dragged, as they will land.</summary>
    private void DrawDraggedCards(CanvasDrawingSession ds, ViewState view)
    {
        var old = ds.Transform;
        ds.Transform = view.PageToScreen;
        foreach (var i in SelectionImages ?? Array.Empty<ImageItem>()) DrawPicture(ds, i.Transformed(SelectionTransform), view.Zoom * _scale);
        foreach (var t in SelectionTexts ?? Array.Empty<TextContainer>())
        {
            if (SelectionTransform is { M11: 1f, M12: 0f, M21: 0f, M22: 1f })
            {
                ds.Transform = SelectionTransform * view.PageToScreen;
                DrawText(ds, t);
                ds.Transform = view.PageToScreen;
            }
            else
            {
                var moved = SelectionOps.Transformed(t, SelectionTransform);
                using var tv = new TextVisual(_device, moved);
                if (t.IsNote) CardArt.NotePaper(ds, moved.WithMeasuredHeight(tv.Height).NoteRect, NotePaper.ForDisplay(t.Paper, DarkMode, TrueBlack), DarkMode);
                tv.Draw(ds, t.IsNote ? MapOnNote : Map, _shapes, Tags);
            }
        }
        ds.Transform = old;
    }

    /// <summary>The whole picture dimmed, the part that stays at full strength, and the handles.</summary>
    private void DrawCropping(CanvasDrawingSession ds, ViewState view, ImageItem crop, Color accent, Color handleFill)
    {
        var old = ds.Transform;
        ds.Transform = view.PageToScreen;
        DrawPicture(ds, crop.Cropped(ImageItem.FullCrop), view.Zoom * _scale);
        ds.Transform = crop.RotationMatrix * view.PageToScreen;
        var f = crop.Frame;
        // The dimmed part, in the turned space of the picture: four bars around what stays.
        float w = f.Width / crop.Crop.Width, h = f.Height / crop.Crop.Height;
        float l = f.Left - crop.Crop.Left * w, t = f.Top - crop.Crop.Top * h, r = l + w, b = t + h;
        var dim = DarkMode ? Color.FromArgb(0xB4, 0, 0, 0) : Color.FromArgb(0x96, 0x10, 0x11, 0x16);
        ds.FillRectangle(l, t, w, f.Top - t, dim);
        ds.FillRectangle(l, f.Bottom, w, b - f.Bottom, dim);
        ds.FillRectangle(l, f.Top, f.Left - l, f.Height, dim);
        ds.FillRectangle(f.Right, f.Top, r - f.Right, f.Height, dim);
        float px = 1f / MathF.Max(view.Zoom, 0.01f);
        var third = Color.FromArgb(0x8C, 255, 255, 255);
        for (int k = 1; k < 3; k++)
        {
            ds.DrawLine(f.Left + f.Width * k / 3f, f.Top, f.Left + f.Width * k / 3f, f.Bottom, third, px * 0.75f);
            ds.DrawLine(f.Left, f.Top + f.Height * k / 3f, f.Right, f.Top + f.Height * k / 3f, third, px * 0.75f);
        }
        ds.DrawRectangle(f.Left, f.Top, f.Width, f.Height, accent, 1.5f * px);
        Span<Vector2> handles = stackalloc Vector2[8];
        FillCropHandles(crop, handles);
        ds.Transform = old;
        foreach (var at in handles)
        {
            var p = view.ToScreen(at.X, at.Y);
            ds.FillCircle(p, 6, handleFill);
            ds.DrawCircle(p, 6, accent, 1.5f);
        }
    }

    /// <summary>Corners (top left, top right, bottom right, bottom left), then the middles of the top, right, bottom and left edge; page units.</summary>
    public static void FillCropHandles(ImageItem i, Span<Vector2> dst)
    {
        var f = i.Frame;
        var m = i.RotationMatrix;
        ReadOnlySpan<Vector2> at =
        [
            new(f.Left, f.Top), new(f.Right, f.Top), new(f.Right, f.Bottom), new(f.Left, f.Bottom),
            new(f.CenterX, f.Top), new(f.Right, f.CenterY), new(f.CenterX, f.Bottom), new(f.Left, f.CenterY),
        ];
        for (int k = 0; k < at.Length; k++) dst[k] = Vector2.Transform(at[k], m);
    }

    /// <summary>The hover pointer, styled by the user's pointer settings (style, size, color, opacity).</summary>
    private void DrawPointer(CanvasDrawingSession ds, Vector2 c, float zoom)
    {
        var ps = Pointer;
        if (ps.Style == PointerStyle.None) return;
        var col = Colors2D.From(ps.ColorMode == PointerColorMode.Custom ? ps.CustomColor : Map(HoverColor));
        col.A = (byte)Math.Clamp(col.A * ps.Opacity, 0f, 255f);
        // Subtle contrasting halo so light colors (e.g. yellow highlighter) and dark ink over dark ink remain crisp.
        float lum = (0.299f * col.R + 0.587f * col.G + 0.114f * col.B) / 255f;
        var halo = lum > 0.55f
            ? Color.FromArgb((byte)Math.Clamp(145f * ps.Opacity, 0f, 255f), 0x18, 0x18, 0x18)
            : Color.FromArgb((byte)Math.Clamp(175f * ps.Opacity, 0f, 255f), 0xFF, 0xFF, 0xFF);
        float lw = ps.LineWidth;
        float haloW = lw + 1.5f;
        bool drawHalo = !_simplePointerHalo;
        var f = HoverFootprint;
        bool fixedSize = ps.SizeMode == PointerSizeMode.Fixed;
        float rx, ry;
        if (fixedSize)
        {
            rx = ry = ps.FixedSize * 0.5f;
        }
        else
        {
            float rawRx = MathF.Max(f.Rx * zoom, 0.25f);
            float rawRy = MathF.Max(f.Ry * zoom, 0.25f);
            float maxR = MathF.Max(rawRx, rawRy);
            // Keep thin pens (e.g. 1.8 DIP ballpoint) cleanly visible while preserving flat/chisel nib aspect ratios.
            const float minVisibleR = 2.25f;
            if (maxR < minVisibleR)
            {
                float boost = minVisibleR / maxR;
                rx = rawRx * boost;
                ry = MathF.Max(rawRy * boost, 0.75f);
            }
            else
            {
                rx = rawRx;
                ry = MathF.Max(rawRy, 0.75f);
            }
        }
        float r = MathF.Max(rx, ry);
        switch (ps.Style)
        {
            case PointerStyle.Dot:
            {
                float dr = MathF.Max(r, 2.25f);
                if (drawHalo) ds.DrawCircle(c, dr + 0.5f, halo, 1.25f);
                ds.FillCircle(c, dr, col);
                break;
            }
            case PointerStyle.Ring:
            {
                float rr = MathF.Max(r, 2.25f);
                if (drawHalo) ds.DrawCircle(c, rr, halo, haloW);
                ds.DrawCircle(c, rr, col, lw);
                break;
            }
            case PointerStyle.Crosshair:
            {
                float arm = MathF.Max(r, 5f) + 3.5f, gap = ps.CenterDot ? 3f : 2f;
                if (drawHalo)
                {
                    ds.DrawLine(c.X - arm, c.Y, c.X - gap, c.Y, halo, haloW);
                    ds.DrawLine(c.X + gap, c.Y, c.X + arm, c.Y, halo, haloW);
                    ds.DrawLine(c.X, c.Y - arm, c.X, c.Y - gap, halo, haloW);
                    ds.DrawLine(c.X, c.Y + gap, c.X, c.Y + arm, halo, haloW);
                }
                ds.DrawLine(c.X - arm, c.Y, c.X - gap, c.Y, col, lw);
                ds.DrawLine(c.X + gap, c.Y, c.X + arm, c.Y, col, lw);
                ds.DrawLine(c.X, c.Y - arm, c.X, c.Y - gap, col, lw);
                ds.DrawLine(c.X, c.Y + gap, c.X, c.Y + arm, col, lw);
                break;
            }
            default: // Nib: the footprint at the current tilt, or a circle when a fixed size is chosen
                if (fixedSize)
                {
                    if (drawHalo) ds.DrawCircle(c, rx, halo, haloW);
                    ds.DrawCircle(c, rx, col, lw);
                }
                else
                {
                    var old = ds.Transform;
                    ds.Transform = Matrix3x2.CreateRotation(f.Angle) * Matrix3x2.CreateTranslation(c);
                    if (f.Shape == FootprintShape.Rect)
                    {
                        if (drawHalo) ds.DrawRectangle(-rx, -ry, 2 * rx, 2 * ry, halo, haloW);
                        ds.DrawRectangle(-rx, -ry, 2 * rx, 2 * ry, col, lw);
                    }
                    else
                    {
                        if (drawHalo) ds.DrawEllipse(0, 0, rx, ry, halo, haloW);
                        ds.DrawEllipse(0, 0, rx, ry, col, lw);
                    }
                    ds.Transform = old;
                }
                break;
        }
        if (ps.CenterDot)
        {
            if (ps.Style == PointerStyle.Dot)
            {
                var contrastDot = lum > 0.55f ? Color.FromArgb(col.A, 0x18, 0x18, 0x18) : Color.FromArgb(col.A, 0xFF, 0xFF, 0xFF);
                ds.FillCircle(c, 1.35f, contrastDot);
            }
            else
            {
                ds.FillCircle(c, 2.1f, halo);
                ds.FillCircle(c, 1.35f, col);
            }
        }
    }

    /// <summary>
    /// Whether the hover pointer, as now set, would look different from the last presented frame: it appeared or went,
    /// moved half a device pixel or more, or changed shape, size or color. False means a new frame would come out the same,
    /// e.g. for a pen resting in hover range (it keeps reporting tiny moves) or a pointer style of None.
    /// </summary>
    public bool HoverChanged(in ViewState view)
    {
        bool visible = HoverVisible;
        if (visible != _shownHover.HasValue) return true;
        if (!visible) return false;
        if (!ReferenceEquals(Pointer, _shownPointer) || !view.Equals(_shownView) || HoverEraser != _shownEraser) return true;
        float px = view.Zoom * _scale; // device pixels per page unit
        bool saver = LowLatencyRules.IsBatterySaver(LowLatencyMode);
        if (Moved(Vector2.Distance(Hover!.Value, _shownHover!.Value) * px, saver ? 1.5f : 0.5f)) return true;
        if (HoverEraser) return EraserRadiusDips != _shownEraserRadius;
        if (HoverColor != _shownHoverColor) return true;
        Footprint a = HoverFootprint, b = _shownFootprint;
        if (a.Shape != b.Shape || Moved((a.Rx - b.Rx) * px, 0.25f) || Moved((a.Ry - b.Ry) * px, 0.25f)) return true;
        // A turn shows only on a nib that is not round.
        bool round = a.Shape != FootprintShape.Rect && MathF.Abs(a.Rx - a.Ry) * px < 0.25f;
        return !round && Moved(a.Angle - b.Angle, saver ? 0.06f : 0.02f);
    }

    /// <summary>|d| ≥ limit, with NaN counting as a change.</summary>
    private static bool Moved(float d, float limit) => !(MathF.Abs(d) < limit);

    private void RememberHover()
    {
        _shownHover = HoverVisible ? Hover : null;
        _shownView = View;
        _shownPointer = Pointer;
        _shownFootprint = HoverFootprint;
        _shownEraser = HoverEraser;
        _shownHoverColor = HoverColor;
        _shownEraserRadius = EraserRadiusDips;
    }

    public static void FillSelectionHandles(Rect r, Span<Vector2> dst)
    {
        dst[0] = new Vector2((float)r.X, (float)r.Y);
        dst[1] = new Vector2((float)(r.X + r.Width), (float)r.Y);
        dst[2] = new Vector2((float)(r.X + r.Width), (float)(r.Y + r.Height));
        dst[3] = new Vector2((float)r.X, (float)(r.Y + r.Height));
    }

    // ------------------------------------------------------------------ frame

    /// <summary>Renders and presents one frame. Returns true when another frame is needed (progressive tiles).</summary>
    public bool Render(bool continuousActivity = false, double inputToPresentMs = 0)
    {
        if (_swap is null || _page is null) return false;
        long start = Stopwatch.GetTimestamp();
        var view = View;
        if (!ZoomGestureActive)
        {
            // Snap the translation to whole device pixels at rest / pure pan: 1:1 tiles stay crisp.
            view.OffsetX = MathF.Round(view.OffsetX * _scale) / _scale;
            view.OffsetY = MathF.Round(view.OffsetY * _scale) / _scale;
        }
        _tiles.Frame++;
        bool pending;
        using (var ds = _swap.Canvas.CreateDrawingSession(DeskColor))
        {
            pending = DrawTiles(ds, view, start);
            DrawWet(ds, view);
            DrawOverlays(ds, view);
        }
        double renderMs = ElapsedMs(start);
        long drawn = Stopwatch.GetTimestamp();
        Diagnostics.FrameLog.Drawn = drawn;
        _swap.Present(PresentAtOnce);
        LastPresentMs = ElapsedMs(drawn);
        RememberHover();

        long now = Stopwatch.GetTimestamp();
        var pc = PerfCounters.Instance;
        double targetFps = Math.Max(TargetFps > 1 ? TargetFps : pc.RefreshHz, 30.0);
        double frameMs = 1000.0 / targetFps;
        double displayFrameMs = 1000.0 / Math.Max(pc.RefreshHz, 30.0);
        if (_lastFrameTicks != 0)
        {
            double interval = (now - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
            pc.FrameInterval.Record(interval);
            pc.LastFrameMs = interval;
            // Count a dropped frame only when our own work overran the frame period or we fell behind during continuous motion/input
            // (not when the pen paused briefly and the GPU slept to save battery).
            bool missedDeadline = renderMs > frameMs || inputToPresentMs > 1.5 * displayFrameMs;
            bool continuousMiss = continuousActivity && interval > 1.5 * frameMs && interval < 250;
            if (missedDeadline || continuousMiss) pc.DroppedFrames++;
        }
        else if (renderMs > frameMs)
        {
            pc.DroppedFrames++;
        }
        pc.RenderTime.Record(renderMs);
        NibEventSource.Log.Frame(_lastFrameTicks == 0 ? 0 : (now - _lastFrameTicks) * 1e6 / Stopwatch.Frequency, renderMs * 1000);
        _lastFrameTicks = now;
        return pending;
    }

    /// <summary>For the --ui-check run only: the same frame into a picture (a swap chain cannot be read back). Returns the time it took.</summary>
    internal double RenderTo(CanvasRenderTarget target)
    {
        _w = (float)target.Size.Width; _h = (float)target.Size.Height; _scale = target.Dpi / 96f;
        long start = Stopwatch.GetTimestamp();
        _tiles.Frame++;
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(DeskColor);
            _forceComplete = true;
            DrawTiles(ds, View, start);
            DrawWet(ds, View);
            DrawOverlays(ds, View);
        }
        return ElapsedMs(start);
    }

    /// <summary>Restarts frame-interval accounting after an idle period (idle gaps are not dropped frames).</summary>
    public void MarkIdle() => _lastFrameTicks = 0;

    private static float ElapsedMs(long start) => (float)((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);

    public void Dispose()
    {
        _page?.RemoveObserver(this);
        _tiles.Dispose();
        DropLargeTile();
        Images.Dispose();
        _lassoGeom?.Dispose();
        _wetBrush?.Dispose();
        _wetBrush = null;
        _wet?.Dispose();
        _dash?.Dispose();
    }
}
