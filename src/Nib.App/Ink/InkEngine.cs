using Nib.App.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Nib.App.Platform;
using Nib.App.Windowing;
using Nib.Core.Device;
using Nib.Core.Diagnostics;
using Nib.Core.Editing;
using Nib.Core.Export;
using Nib.Core.Geometry;
using Nib.Core.Input;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Storage;

namespace Nib.App.Ink;

public enum ToolKind { Pen, Highlighter, Eraser, Lasso, Text, InsertSpace, Shapes, Fill, Note, Tape }

/// <summary>Immutable tool configuration. The UI swaps the whole object; the ink thread reads it at pointer-down, so a change applies to the very next stroke.</summary>
public sealed record ToolState(
    ToolKind Kind,
    PenPreset Pen,
    PenPreset Highlighter,
    EraserMode EraserMode,
    float EraserSizeDips,
    BarrelButtonAction Barrel,
    bool TouchDraws,
    float PredictionMs,
    bool AutoPrediction = false,
    PointerSettings? Pointer = null,
    bool TwoFingerUndo = true,
    bool ThreeFingerRedo = true,
    long PalmMs = PalmRejection.GraceMs,
    float PalmSizeDips = PalmRejection.PalmSize,
    bool ShapeSnap = true,
    int ShapeHoldMs = 600,
    bool SnapLineAngles = true,
    TiltSettings? Tilt = null,
    uint FillColor = 0xFFFFE08A,
    float FillGapDips = 4f,
    bool FillShapes = false,
    uint NoteColor = 0xFFFFF1A6,
    uint TapeColor = 0xFFFFE08A,
    float TapeWidth = 28f,
    LineEnds LineEnds = LineEnds.None);

/// <summary>Callbacks from the ink thread. The engine always invokes them on the UI thread.</summary>
public interface IInkEngineHost
{
    void OnUndoStateChanged(bool canUndo, bool canRedo);
    /// <summary>Selection bounds in surface DIPs, or null when nothing is selected.</summary>
    void OnSelectionChanged(Windows.Foundation.Rect? bounds);
    void OnTextEditRequested(TextContainer container, ViewState view, bool isNew, int caretParagraph);
    /// <summary>Asks the UI thread to commit the active text box (e.g., when switching tools or drawing on the canvas).</summary>
    void OnTextCommitRequested();
    /// <summary>The engine ended editing on its own (page switch); the editor should close without committing.</summary>
    void OnTextEditEnded();
    void OnViewChanged(ViewState view);
    void OnLayoutChanged(PageLayout layout);
    void OnContextMenuRequested(Windows.Foundation.Point position, bool hasSelection, bool canPaste);
    void OnPageShown(long pageId, string title, PageLayout layout);
    void OnStatus(string message);
    /// <summary>Updated canvas scrollbar ranges and thumb positions (coalesced on the UI thread).</summary>
    void OnScrollStateChanged(ScrollState scroll);
}

/// <summary>
/// The ink engine owns everything on the dedicated ink thread: pointer input (pen, touch, mouse via an
/// independent input source on the swap chain panel), stroke processing, the live page model, undo,
/// rendering and presentation. The UI thread never touches ink or pixels, so XAML layout, sidebar
/// updates or a slow event handler can never delay a stroke.
/// </summary>
internal sealed partial class InkEngine : ITouchGestureHandler, IDisposable
{
    private readonly DispatcherQueue _ui;
    private readonly DispatcherQueueController _controller;
    private readonly DispatcherQueue _ink;
    private readonly IInkEngineHost _host;
    private readonly CanvasSwapChainPanel _panel;
    private readonly StorageService _storage;
    private ToolState _tool;

    // ---- ink-thread state ----
    private CanvasDevice? _device;
    private PageRenderer? _renderer;
    private InputPointerSource? _input;
    private PointerPredictor? _predictor;
    private PerformanceMode? _perf;
    private FramePacer? _pacer;
    private DispatcherQueueHandler? _pacedFrame;
    private bool _penDownHousekeeping;
    private bool _recoveringDevice;
    private bool _perfEnabled;
    private bool _allowCompositorBoost = true;
    private bool _trimOnMinimize = true;
    private bool _canvasMotionEnabled = true;
    private double _canvasAnimMs = 175.0;
    private int _pageCacheSize = 6;
    private int _maxPreloadStrokes = 30_000;
    private int _workerParallelism = 4;
    private HardwareTuning? _pendingTuning;
    private uint[] _perfCores = Array.Empty<uint>();
    private float _predictionMs;
    private double _lastRefreshHz;
    private bool _viewAnimActive;
    private ViewState _viewAnimFrom, _viewAnimTo;
    private float _viewAnimAnchorX, _viewAnimAnchorY;
    private long _viewAnimStartTicks;
    private double _viewAnimDurationMs;
    /// <summary>The running view animation is a scrollbar/minimap glide whose target follows the pointer instead of being cancelled by it.</summary>
    private bool _viewAnimRetargetable;
    /// <summary>A scrollbar thumb or minimap drag is held: the infinite-canvas scroll extent stays locked so the thumb tracks 1:1.</summary>
    private bool _scrubbing;
    private float _tiltRawX, _tiltRawY, _tiltAppX, _tiltAppY;
    private string? _tiltSource;
    private readonly ViewController _view = new();
    private readonly TouchGestureEngine _gestures;
    private readonly PalmRejection _palm = new();
    private readonly InertiaAnimator _inertia = new();
    private readonly WheelScrollAnimator _wheel = new();
    private Vector2 _lastZoomAnchor;
    private bool _hasZoomAnchor;
    private readonly InkProcessor _processor = new();
    private readonly StrokeEraser _eraser = new();
    private readonly Selection _selection = new();
    private readonly Dictionary<long, Page> _cache = new();
    /// <summary>Undo history of pages evicted from the cache. Commands address strokes and text by id, so they
    /// apply unchanged to the reloaded page. Kept for the most recently evicted pages only, so memory stays bounded.</summary>
    private readonly Dictionary<long, (UndoStack Undo, long Order)> _evictedUndo = new();
    private const int EvictedUndoPages = 32;
    private long _evictions;
    private readonly LinkedList<long> _lru = new();
    private readonly Dictionary<long, ViewState> _viewMemory = new();
    private readonly Dictionary<int, TagDefinition> _tags = new();
    private Page? _page;
    private long _forgottenActivePageId;
    private AutosaveTracker? _tracker;
    private DispatcherQueueTimer? _saveTimer;
    private DispatcherQueueTimer? _settleTimer;
    private DispatcherQueueTimer? _scrollFlushTimer;
    private DispatcherQueueTimer? _holdTimer; // watches for the pen resting at the end of a stroke (shape snapping)
    private DispatcherQueueTimer? _idleTrimTimer; // releases unused GPU surfaces after resting in Battery Saver mode
    private long _requestedPageId;
    private bool _renderQueued;
    private bool _pacedRenderPending;
    /// <summary>
    /// The last Present waited for the display. That wait then is the pacing: it ends once per refresh, a few milliseconds before the
    /// display takes the next picture, so the next frame is drawn right away. Waiting for the compositor clock on top of it started the
    /// frame just after a refresh; the two waits drifted against each other and every ~13th refresh got no new picture (7-8 % measured,
    /// 0 % without the second wait, and frames reach the screen ~12 ms sooner). When Present does not wait, the clock paces as before.
    /// </summary>
    private bool _presentPaced;
    private LowLatencyMode _lowLatencyMode;
    /// <summary>For Nib.PerfRunner's --hz: frame rates as on a display with this refresh rate, to check them without having one.</summary>
    private static readonly double s_testHz = double.TryParse(Environment.GetEnvironmentVariable("NIB_TEST_HZ"), System.Globalization.CultureInfo.InvariantCulture, out var hz) ? hz : 0;
    private double TargetFps => LowLatencyRules.TargetFps(s_testHz > 0 ? s_testHz : _lastRefreshHz, _lowLatencyMode);
    private bool _verticalSync;
    /// <summary>
    /// Frames are shown the moment they are done instead of at the next refresh. Only above the refresh rate: at or below it, waiting
    /// costs no frames, and whole pictures look better.
    /// </summary>
    private bool PresentsAtOnce => IsOversampled && !_verticalSync && _renderer is { CanTear: true };
    private bool IsOversampled => LowLatencyRules.IsOversampled(_lowLatencyMode);
    private bool IsBatterySaver => LowLatencyRules.IsBatterySaver(_lowLatencyMode);
    private bool UsesTimerPacing => LowLatencyRules.UsesTimerPacing(_lowLatencyMode);
    private long _lastPresentTicks;
    /// <summary>The frame being drawn is the pacer's own; and the last one shown was.</summary>
    private bool _inPacedFrame, _lastPresentInSlot;
    private long _pendingInputTicks;
    private long _lastAnimTicks;
    private bool _dark, _trueBlack;
    private bool _hasPendingColors;
    private uint _deskLight, _deskDark, _accentLight, _accentDark, _paperDark = 0xFF1C1C21u;
    private float _w = 1, _h = 1, _scale = 1;
    private readonly object _resizeGate = new();
    private bool _hasPendingResize;
    private float _pendingW, _pendingH, _pendingScale;
    private RectF _infiniteScrollExtent = RectF.Empty;
    private RectF _cachedContentBounds = RectF.Empty;
    private long _cachedContentPageId;
    private int _cachedContentVersion = -1;
    private ScrollState _lastPostedScroll;
    private bool _hasPostedScroll;
    private int _scrollPostPending;
    private long _lastScrollDispatchTicks;
    private long _lastTouchpadScrollTicks; // ink thread: last scroll-state post during a tracker gesture
    private ScrollState _latestScroll;
    private int _selectionPostPending;
    private readonly object _selectionGate = new();
    private Windows.Foundation.Rect? _latestSelectionRect;
    private PointerPoint? _latestPenPoint;
    private bool _penPressureKnown;
    private long _editingId;
    private TextContainer? _editingOriginal;
    private bool _editingIsNew;
    private ViewState _lastPostedView;
    /// <summary>Where the user last wrote or tapped on this page; NaN until they do.</summary>
    private Vector2 _lastPagePoint = new(float.NaN);
    private Vector2 _lastPasteAt = new(float.NaN);
    private int _pasteRepeat;

    private static List<Stroke> s_clipStrokes = new();
    private static List<TextContainer> s_clipTexts = new();
    private static List<ImageItem> s_clipImages = new();

    /// <summary>Width (DIPs) of the most recently presented frame; read by the perf harness.</summary>
    public float LastFrameWidth { get; private set; }
    public string DeviceDescription { get; private set; } = "";
    /// <summary>For the debug overlay only (read from the UI thread; a stale value is harmless).</summary>
    public int StrokeCount => _page?.Strokes.Count ?? 0;
    /// <summary>Debug overlay: prediction horizon, performance mode and live pen tilt telemetry.</summary>
    public string InputDescription
    {
        get
        {
            string pace = _lowLatencyMode != LowLatencyMode.Off ? $" · {LowLatencyRules.Describe(_lowLatencyMode, _lastRefreshHz)}" : "";
            string baseText = $"prediction {_predictionMs:0} ms{pace} · {_perf?.Describe() ?? "starting"} · touchpad gestures via Windows tracker: {TouchpadGestureCount}";
            if (Volatile.Read(ref _tiltSource) is { } src)
            {
                var (lean, az) = TiltMath.ToLeanAndAzimuth(_tiltAppX, _tiltAppY);
                return $"{baseText}\ntilt ({src}): raw=({_tiltRawX:0.0}°, {_tiltRawY:0.0}°) → ({_tiltAppX:0.0}°, {_tiltAppY:0.0}°) lean={lean:0.0}° az={az:0.0}°";
            }
            return baseText;
        }
    }

    /// <summary>Raised on the ink thread after a frame is presented (perf harness).</summary>
    public event Action<double>? FramePresented;

    public InkEngine(CanvasSwapChainPanel panel, DispatcherQueue ui, IInkEngineHost host, StorageService storage, ToolState tool, Services.ImageStore pictures)
    {
        Pictures = pictures;
        _panel = panel;
        _ui = ui;
        _host = host;
        _storage = storage;
        _tool = tool;
        _gestures = new TouchGestureEngine(this);
        _controller = DispatcherQueueController.CreateOnDedicatedThread();
        _ink = _controller.DispatcherQueue;
    }

    /// <summary>Current tool. Written by the UI thread, read at pointer-down on the ink thread.</summary>
    public ToolState Tool
    {
        get => Volatile.Read(ref _tool);
        set
        {
            var old = Volatile.Read(ref _tool);
            Volatile.Write(ref _tool, value);
            long t = Stopwatch.GetTimestamp();
            _ink.TryEnqueue(() =>
            {
                PerfCounters.Instance.ToolApply.Record((Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency);
                if (old.Kind != value.Kind) OnToolKindChanged(value.Kind);
                ApplyPrediction(value);
                ApplyUserTuning(value);
            });
        }
    }

    // =====================================================================================
    // Startup, resize, device
    // =====================================================================================

    /// <summary>Call on the UI thread once the panel has a size.</summary>
    public void Start(float width, float height, float scale, Action? onFirstFrame = null)
    {
        // Precision Touchpad pan/pinch over the page comes from Windows' own touchpad handling (InteractionTracker, started
        // by the window: TouchpadGestureBridge) through TouchpadBegin/Values/End.
        _ink.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            ThreadTuning.BoostCurrentThread("Nib ink");
            _device = GraphicsDevice.Create(out var desc);
            DeviceDescription = desc;
            Services.StartupClock.Mark("GraphicsDevice");
            _device.DeviceLost += OnDeviceLost;
            _renderer = new PageRenderer(_device) { Tags = _tags, WetPoints = () => _processor.PointSpan, AntiAliasing = _antiAliasing, LowLatencyMode = _lowLatencyMode, TargetFps = TargetFps };
            _renderer.PostToInk = a => _ink.TryEnqueue(() => a());
            _renderer.NeedFrame = RequestPacedRender;
            _renderer.Images.Store = Pictures;
            _renderer.SetDarkMode(_dark, _trueBlack);
            if (_hasPendingColors) _renderer.ApplyThemeColors(_deskLight, _deskDark, _accentLight, _accentDark, _paperDark);
            if (_pendingTuning is { } tuning) _renderer.ApplyTuning(tuning);
            CreateSwapChain(width, height, scale);

            // Pen, touch and mouse for the page arrive on this thread, never on the UI thread.
            // No Mouse here: a Precision Touchpad is a mouse-kind pointer, so with Mouse this source would take two-finger pans
            // before Windows can hand them to the InteractionTracker (TouchpadGestureBridge). The window forwards the mouse from
            // XAML instead (MousePressed and the other Mouse* methods).
            _input = _panel.CreateCoreIndependentInputSource(
                InputPointerSourceDeviceKinds.Pen | InputPointerSourceDeviceKinds.Touch);
            _input.PointerPressed += OnPointerPressed;
            _input.PointerMoved += OnPointerMoved;
            _input.PointerReleased += OnPointerReleased;
            _input.PointerExited += OnPointerExited;
            _input.PointerEntered += OnPointerEntered;
            _input.PointerCaptureLost += OnPointerCaptureLost;
            _input.PointerRoutedAway += OnPointerCaptureLost;     // routed to another source: its release never comes here
            _input.PointerRoutedReleased += OnPointerCaptureLost;
            _input.PointerWheelChanged += OnPointerWheelChanged;
            ApplyCursorShape(Tool);
            _lastCursorScreen = new Vector2(width * 0.5f, height * 0.5f);
            _predictor = PointerPredictor.CreateForInputPointerSource(_input);
            _lastRefreshHz = PerfCounters.Instance.RefreshHz;
            ApplyPrediction(Tool);
            ApplyUserTuning(Tool);
            _perf = new PerformanceMode(_ink);
            _perf.Configure(_perfEnabled, _perfCores, _allowCompositorBoost);
            _pacedFrame = () =>
            {
                bool paced = _pacedRenderPending;
                _pacedRenderPending = false;
                if (paced || _inertia.IsActive || _viewAnimActive || _wheel.IsActive || HasTouchpadPending)
                {
                    _inPacedFrame = true;
                    try { RenderNow(); }
                    finally { _inPacedFrame = false; }
                }
                else if (_touchpadActive && BridgeTouchpadStep())
                {
                    _inPacedFrame = true;
                    try { RenderNow(); }
                    finally { _inPacedFrame = false; }
                }
                else if (_touchpadActive) RequestAnimationFrame(); // tracker gesture: keep ticking every refresh, even between steps
            };
            // Low priority guarantees ALL pending Normal-priority InputPointerSource hardware events drain & coalesce first
            // before RenderFrame executes — preventing win32k mouse/touchpad input buffer overflow or lag during fast flicks.
            _pacer = new FramePacer(() => _ink.TryEnqueue(DispatcherQueuePriority.Low, _pacedFrame));

            _saveTimer = _ink.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(300);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => FlushAutosave();

            _settleTimer = _ink.CreateTimer();
            _settleTimer.Interval = TimeSpan.FromMilliseconds(140);
            _settleTimer.IsRepeating = false;
            _settleTimer.Tick += (_, _) => SettleZoom();

            _scrollFlushTimer = _ink.CreateTimer();
            _scrollFlushTimer.Interval = TimeSpan.FromMilliseconds(28);
            _scrollFlushTimer.IsRepeating = false;
            _scrollFlushTimer.Tick += (_, _) => DispatchLatestScrollState();

            _holdTimer = _ink.CreateTimer();
            _holdTimer.Interval = TimeSpan.FromMilliseconds(80);
            _holdTimer.IsRepeating = true;
            _holdTimer.Tick += (_, _) => OnHoldTick();

            _idleTrimTimer = _ink.CreateTimer();
            _idleTrimTimer.Interval = TimeSpan.FromSeconds(3);
            _idleTrimTimer.IsRepeating = false;
            _idleTrimTimer.Tick += (_, _) =>
            {
                if (IsBatterySaver && _mode == Mode.None && !_inertia.IsActive && !_viewAnimActive && !_wheel.IsActive && !_touchpadActive)
                    _renderer?.TrimIdleMemory();
            };

            ThreadTuning.SetPowerSaving(IsBatterySaver);

            Services.StartupClock.Mark("EngineReady");
            if (onFirstFrame is not null) FramePresentedOnce(onFirstFrame);
            RequestRender();
        });
    }

    private void FramePresentedOnce(Action a)
    {
        Action<double>? handler = null;
        handler = _ =>
        {
            if (_page is null) return;
            FramePresented -= handler;
            Platform.UiTimers.Post(_ui, () => a());
        };
        FramePresented += handler;
    }

    private void CreateSwapChain(float w, float h, float scale)
    {
        _w = MathF.Max(w, 1); _h = MathF.Max(h, 1); _scale = scale;
        var swap = PageSwapChain.Create(_device!, _w, _h, 96f * scale);
        _renderer!.AttachSwapChain(swap, _w, _h, scale);
        _view.RasterScale = scale;
        _view.SetViewport(_w, _h);
        // The XAML property must be set on the UI thread; rendering into it from here is fine.
        Platform.UiTimers.Post(_ui, () => _panel.SwapChain = swap.Canvas);
    }

    /// <summary>
    /// The GPU device was lost (graphics driver updated or reset, GPU removed): rebuild everything that belongs to it.
    /// Stroke geometry, text layouts, tiles, the wet layer and the swap chain are all tied to the device that made them.
    /// </summary>
    private void RecreateDevice()
    {
        _recoveringDevice = false;
        if (_renderer is null) return;
        if (_device is not null) _device.DeviceLost -= OnDeviceLost;
        _device = GraphicsDevice.Create(out var desc);
        DeviceDescription = desc;
        _device.DeviceLost += OnDeviceLost;
        foreach (var p in _cache.Values) ReleaseRenderCaches(p);
        _renderer.ResetDevice(_device);
        CreateSwapChain(_w, _h, _scale);
        _renderer.ResetWet(); // a stroke being written is redrawn into a new wet layer
        RequestRender();
    }

    private void OnDeviceLost(CanvasDevice sender, object args) => _ink.TryEnqueue(ScheduleDeviceRecovery);

    /// <summary>
    /// Exception filter for GPU work on the ink thread. With a plain swap chain Win2D leaves noticing a lost device to the app:
    /// the next draw or present throws. True (and recovery is queued) when <paramref name="e"/> is that; any other exception
    /// propagates as before.
    /// </summary>
    private bool DeviceLost(Exception e)
    {
        var device = _device;
        if (device is null) return false;
        bool lost;
        try { lost = device.IsDeviceLost(e.HResult); }
        catch (Exception) { lost = false; }
        if (lost) ScheduleDeviceRecovery();
        return lost;
    }

    private void ScheduleDeviceRecovery()
    {
        if (_recoveringDevice) return;
        _recoveringDevice = true;
        _ink.TryEnqueue(DispatcherQueuePriority.High, RecreateDevice);
    }

    /// <summary>Drops the GPU objects cached on a page's strokes and text boxes; they are rebuilt when next drawn.</summary>
    private static void ReleaseRenderCaches(Page p)
    {
        foreach (var s in p.Strokes) { (s.RenderCache as IDisposable)?.Dispose(); s.RenderCache = null; }
        foreach (var t in p.Texts) { (t.RenderCache as IDisposable)?.Dispose(); t.RenderCache = null; }
    }

    /// <summary>Background thread: builds a loaded page's stroke geometry ahead of time. Best effort: what fails is built when drawn.</summary>
    private static void TryPrepare(CanvasDevice device, Page p, int maxParallelism)
    {
        try { PageRenderer.Prepare(device, p, new StrokeGeometryBuilder(), maxParallelism); }
        catch (Exception) { ReleaseRenderCaches(p); }
    }

    /// <summary>Background thread: tessellates prepared strokes. Best effort, like <see cref="TryPrepare"/>.</summary>
    private static void TryWarm(List<StrokeVisual> visuals)
    {
        try { PageRenderer.Warm(visuals); }
        catch (Exception) { /* a lost device or a released page: what is missing is made when drawn */ }
    }

    /// <summary>
    /// Background thread: gets a page ready to be shown. Only the ink the page opens on is tessellated; the rest is returned, to
    /// be done once the page is on screen.
    /// </summary>
    private static List<StrokeVisual> PrepareVisible(CanvasDevice device, Page p, int workers, float w, float h, float scale, ViewState? remembered)
    {
        TryPrepare(device, p, workers);
        var view = new ViewController { RasterScale = scale };
        view.SetViewport(w, h);
        view.SetPage(p.Layout, remembered);
        var (first, rest) = PageRenderer.Split(p, view.State.VisiblePageRect(w, h).Inflate(8));
        TryWarm(first);
        return rest;
    }

    /// <summary>A page prepared on a device that has since been replaced must not keep that device's geometry.</summary>
    private void DropStaleCaches(Page p, CanvasDevice? preparedOn)
    {
        if (preparedOn is not null && !ReferenceEquals(preparedOn, _device)) ReleaseRenderCaches(p);
    }

    /// <summary>Panel size or DPI changed (window resize, rotation, taskbar move, monitor change).</summary>
    public void Resize(float width, float height, float scale)
    {
        float nw = MathF.Max(width, 1), nh = MathF.Max(height, 1);
        lock (_resizeGate)
        {
            _pendingW = nw; _pendingH = nh; _pendingScale = scale;
            _hasPendingResize = true;
        }
        _ink.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            if (_renderer is null) return;
            if (!ApplyPendingResize()) return;
            RenderNow(); // reflow in the same frame: no stretched or blank content
            PostViewIfEditing();
            NotifyScrollState();
        });
    }

    /// <summary>Applies any resize queued from the UI thread before rendering, so resize reflow completes in 1 frame.</summary>
    private bool ApplyPendingResize()
    {
        float nw, nh, ns;
        lock (_resizeGate)
        {
            if (!_hasPendingResize) return false;
            _hasPendingResize = false;
            nw = _pendingW; nh = _pendingH; ns = _pendingScale;
        }
        if (MathF.Abs(nw - _w) < 0.01f && MathF.Abs(nh - _h) < 0.01f && MathF.Abs(ns - _scale) < 0.0001f)
            return false;
        _w = nw; _h = nh; _scale = ns;
        if (_renderer is { Ruler: { } lying }) _renderer.Ruler = lying.Within(_w, _h);
        _view.RasterScale = ns;
        try
        {
            if (!_renderer!.Resize(_w, _h, _scale)) CreateSwapChain(_w, _h, _scale);
            _view.SetViewport(_w, _h);
        }
        catch (Exception e) when (DeviceLost(e)) { _view.SetViewport(_w, _h); }
        return true;
    }

    public void SetDarkMode(bool dark, bool trueBlack = false) => _ink.TryEnqueue(() =>
    {
        _dark = dark;
        _trueBlack = trueBlack;
        _renderer?.SetDarkMode(dark, trueBlack);
        RequestRender();
    });

    public void SetThemeColors(uint deskLight, uint deskDark, uint accentLight, uint accentDark, uint paperDark = 0xFF1C1C21u) => _ink.TryEnqueue(() =>
    {
        _hasPendingColors = true;
        _deskLight = deskLight;
        _deskDark = deskDark;
        _accentLight = accentLight;
        _accentDark = accentDark;
        _paperDark = paperDark;
        if (_renderer?.ApplyThemeColors(deskLight, deskDark, accentLight, accentDark, paperDark) == true)
            RequestRender();
    });

    public void SetTags(IEnumerable<TagDefinition> tags)
    {
        var copy = tags.ToList();
        _ink.TryEnqueue(() =>
        {
            _tags.Clear();
            foreach (var t in copy) _tags[t.Id] = t;
            RequestRender();
        });
    }

    public void SetRefreshRate(double hz)
    {
        PerfCounters.Instance.RefreshHz = hz;
        PerfCounters.Instance.TargetFps = LowLatencyRules.TargetFps(hz, _lowLatencyMode);
        _ink.TryEnqueue(() =>
        {
            _lastRefreshHz = hz;
            double fps = TargetFps;
            PerfCounters.Instance.TargetFps = fps;
            if (_renderer is not null) _renderer.TargetFps = fps;
            ApplyPrediction(Tool);
        });
    }

    public void SetAntiAliasing(AntiAliasing level) => _ink.TryEnqueue(() =>
    {
        _antiAliasing = level;
        if (_renderer is null || _renderer.AntiAliasing == level) return;
        _renderer.AntiAliasing = level;
        RequestRender();
    });

    private AntiAliasing _antiAliasing;

    /// <param name="verticalSync">Never show half a new picture, which holds the frame rate to the display's in the modes above it.</param>
    public void SetLowLatencyMode(LowLatencyMode mode, bool verticalSync)
    {
        PerfCounters.Instance.LowLatencyMode = mode;
        PerfCounters.Instance.TargetFps = LowLatencyRules.TargetFps(_lastRefreshHz, mode);
        _ink.TryEnqueue(() =>
        {
            _lowLatencyMode = mode;
            _verticalSync = verticalSync;
            double fps = TargetFps;
            PerfCounters.Instance.LowLatencyMode = mode;
            PerfCounters.Instance.TargetFps = fps;
            _presentPaced = false;
            ThreadTuning.SetPowerSaving(LowLatencyRules.IsBatterySaver(mode));
            if (!LowLatencyRules.IsBatterySaver(mode)) _idleTrimTimer?.Stop();
            if (_renderer is not null)
            {
                _renderer.LowLatencyMode = mode;
                _renderer.TargetFps = fps;
            }
            ApplyPrediction(Tool);
        });
    }

    public void SetWheelScrollScale(float scale) =>
        _ink.TryEnqueue(() => _wheel.ScrollScale = Math.Clamp(scale, 0.25f, 4f));

    /// <summary>Hardware tuning from the device probe and Performance Mode: CPU workers, VRAM tile budgets, cache depth and P-core pinning.</summary>
    public void ConfigureDevice(bool performanceMode, uint[] performanceCores, HardwareTuning? tuning = null) => _ink.TryEnqueue(() =>
    {
        _perfEnabled = performanceMode;
        _perfCores = tuning is { PinToPerformanceCores: false } ? Array.Empty<uint>() : performanceCores;
        if (tuning is not null)
        {
            _pendingTuning = tuning;
            _pageCacheSize = Math.Clamp(tuning.PageCacheSize, 1, 8);
            _maxPreloadStrokes = Math.Max(0, tuning.MaxPreloadStrokes);
            _workerParallelism = Math.Clamp(tuning.WorkerParallelism, 1, 8);
            _allowCompositorBoost = tuning.AllowCompositorBoost;
            _trimOnMinimize = tuning.TrimOnMinimize;
            _renderer?.ApplyTuning(tuning);
            EnforcePageCacheSize();
        }
        _perf?.Configure(_perfEnabled, _perfCores, _allowCompositorBoost);
        RequestRender();
    });

    /// <summary>Controls smooth zoom/scroll easing and fling inertia on the ink thread.</summary>
    public void SetCanvasMotion(bool enabled, int durationMs) => _ink.TryEnqueue(() =>
    {
        _canvasMotionEnabled = enabled;
        _canvasAnimMs = Math.Clamp(durationMs, 80, 320);
        if (!enabled)
        {
            _inertia.Stop();
            _wheel.Stop();
            StopViewAnimation(snapToTarget: true);
        }
    });

    /// <summary>Briefly boosts the DWM compositor clock on Dynamic-Refresh-Rate panels during shell drawer/modal transitions.</summary>
    public void NotifyShellMotion() => _ink.TryEnqueue(() => _perf?.MotionActive());

    /// <summary>Releases idle GPU tile pool targets and off-page caches when minimized to cut idle RAM/VRAM.</summary>
    public void TrimIdleMemory() => _ink.TryEnqueue(() =>
    {
        if (!_trimOnMinimize) return;
        _renderer?.TrimIdleMemory();
        foreach (var (id, p) in _cache)
            if (id != _page?.Id) ReleaseRenderCaches(p);
    });

    /// <summary>Pointer look and palm rejection come from user settings; applied on the ink thread.</summary>
    private void ApplyUserTuning(ToolState tool)
    {
        ApplyCursorShape(tool);
        _palm.Grace = Math.Clamp(tool.PalmMs, 0, 3000);
        _palm.Size = Math.Clamp(tool.PalmSizeDips, 10f, 200f);
        if (_renderer is not null)
        {
            var p = (tool.Pointer ?? new PointerSettings()).Sanitized();
            if (p != _renderer.Pointer) { _renderer.Pointer = p; RequestRender(); }
        }
    }

    private void ApplyPrediction(ToolState tool)
    {
        _predictionMs = tool.AutoPrediction ? DeviceTuner.AutoPredictionMs(_lastRefreshHz, _lowLatencyMode) : Math.Clamp(tool.PredictionMs, 0, 30);
        if (_predictor is not null) _predictor.PredictionTime = TimeSpan.FromMilliseconds(Math.Max(1, _predictionMs));
    }

    /// <summary>
    /// At pen-down: re-read the compositor's refresh rate. With Dynamic refresh rate the panel switches
    /// between 60 and 120 Hz, so the prediction horizon (and dropped-frame accounting) follows it.
    /// </summary>
    private void RefreshPredictionFromDisplay()
    {
        double hz = Win32.RefreshRate(IntPtr.Zero);
        if (Math.Abs(hz - _lastRefreshHz) < 0.5) return;
        _lastRefreshHz = hz;
        double fps = TargetFps;
        PerfCounters.Instance.RefreshHz = hz;
        PerfCounters.Instance.TargetFps = fps;
        if (_renderer is not null) _renderer.TargetFps = fps;
        ApplyPrediction(Tool);
    }

    // =====================================================================================
    // Pages
    // =====================================================================================

    public void ShowPage(long pageId) => _ink.TryEnqueue(DispatcherQueuePriority.High, () => ShowPageOnInk(pageId));

    /// <summary>A page read and prepared while the window was still being built, with the ink that is left to tessellate.</summary>
    internal sealed record EarlyPage(Page Page, CanvasDevice Device, List<StrokeVisual> Rest);

    /// <summary>Set before <see cref="Start"/>: the page Nib opens on, on its way since the app started.</summary>
    internal (long PageId, Task<EarlyPage?> Page)? Early { get; set; }

    /// <summary>
    /// Reads the page Nib opens on and prepares its ink on worker threads, so both are done by the time there is a window to
    /// show them in. Null when the page is gone or anything fails: the engine then opens its page the usual way.
    /// </summary>
    internal static async Task<EarlyPage?> OpenEarly(Task<StorageService> storage, long pageId, float width, float height, float scale)
    {
        try
        {
            var making = GraphicsDevice.CreateEarly();
            var page = await (await storage.ConfigureAwait(false)).Read(s => s.LoadPage(pageId)).ConfigureAwait(false);
            if (page is null) return null;
            var device = (await making.ConfigureAwait(false)).Device;
            return new EarlyPage(page, device, PrepareVisible(device, page, 4, width, height, scale, null));
        }
        catch (Exception) { return null; }
    }

    private void ShowPageOnInk(long pageId)
    {
        var sw = Stopwatch.StartNew();
        _requestedPageId = pageId;
        if (_page?.Id == pageId && !PageIsGone) return;
        if (_cache.TryGetValue(pageId, out var cached))
        {
            Activate(cached, sw);
            return;
        }
        var device = _device;
        int workers = _workerParallelism;
        var (w, h, scale) = (_w, _h, _scale);
        ViewState? remembered = _viewMemory.TryGetValue(pageId, out var lastView) ? lastView : null;
        var early = Early is { } e && e.PageId == pageId && _page is null ? e.Page : null;
        Early = null;
        (early ?? Task.FromResult<EarlyPage?>(null)).ContinueWith(async t =>
        {
            List<StrokeVisual>? rest = null;
            Page? p = null;
            var preparedOn = device;
            if (t.IsCompletedSuccessfully && t.Result is { } ready) (p, rest, preparedOn) = (ready.Page, ready.Rest, ready.Device);
            else
            {
                try { p = await _storage.Read(s => s.LoadPage(pageId)).ConfigureAwait(false); }
                catch (Exception) { p = null; }
            }
            if (_page is null) Services.StartupClock.Mark("PageRead");
            if (rest is null && p is not null && device is not null) rest = PrepareVisible(device, p, workers, w, h, scale, remembered);
            if (_page is null) Services.StartupClock.Mark("PagePrepared");
            _ink.TryEnqueue(DispatcherQueuePriority.High, () =>
            {
                if (p is null)
                {
                    _host.Post(_ui, h => h.OnStatus("That page could not be opened."));
                    return;
                }
                // A preload or an earlier request may have loaded the page meanwhile, and it may have been edited since:
                // the copy in the cache is the live one.
                if (_cache.TryGetValue(pageId, out var live) && !ReferenceEquals(live, p))
                {
                    ReleaseRenderCaches(p);
                    p = live;
                    if (_page?.Id == pageId) return;
                }
                else
                {
                    DropStaleCaches(p, preparedOn);
                    AddToCache(p);
                }
                if (_requestedPageId == pageId) Activate(p, sw);
                // The ink that is not on screen yet, once the page is: both at once would hold up its first frame.
                if (rest is { Count: > 0 }) Task.Run(() => TryWarm(rest));
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Loads neighbors in the background so the next page switch is instant.</summary>
    public void Preload(IReadOnlyList<long> pageIds)
    {
        var ids = pageIds.ToArray();
        _ink.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            var device = _device;
            int workers = _workerParallelism;
            int maxStrokes = _maxPreloadStrokes;
            foreach (long id in ids)
            {
                if (_cache.ContainsKey(id)) { Touch(id); continue; }
                long pid = id;
                _storage.Read(s => s.LoadPage(pid)).ContinueWith(t =>
                {
                    var p = t.IsCompletedSuccessfully ? t.Result : null;
                    if (p is null) return;
                    if (device is not null && p.Strokes.Count <= maxStrokes)
                    {
                        TryPrepare(device, p, workers);
                        TryWarm(PageRenderer.Split(p, RectF.Empty).Far);
                    }
                    _ink.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        DropStaleCaches(p, device);
                        if (!_cache.ContainsKey(pid)) AddToCache(p); else ReleaseRenderCaches(p);
                    });
                }, TaskScheduler.Default);
            }
        });
    }

    private void AddToCache(Page p)
    {
        if (_pendingTitles.Remove(p.Id, out var title)) p.SetTitle(title);
        if (_evictedUndo.Remove(p.Id, out var history)) p.Undo = history.Undo;
        _cache[p.Id] = p;
        Touch(p.Id);
        EnforcePageCacheSize();
    }

    private void EnforcePageCacheSize()
    {
        int limit = Math.Max(1, _pageCacheSize);
        int guard = _lru.Count + 1;
        while (_lru.Count > limit && guard-- > 0)
        {
            long victim = _lru.Last!.Value;
            if (victim == _page?.Id) { _lru.RemoveLast(); _lru.AddFirst(victim); continue; }
            _lru.RemoveLast();
            if (_cache.Remove(victim, out var old))
            {
                ReleaseRenderCaches(old); // stroke geometry and text layouts alike: GPU and DirectWrite memory
                if (old.Undo.CanUndo || old.Undo.CanRedo) KeepEvictedUndo(victim, old.Undo);
            }
        }
    }

    /// <summary>Keeps an evicted page's undo history for when it is reopened, for the most recent <see cref="EvictedUndoPages"/> pages.</summary>
    private void KeepEvictedUndo(long pageId, UndoStack undo)
    {
        _evictedUndo[pageId] = (undo, ++_evictions);
        if (_evictedUndo.Count <= EvictedUndoPages) return;
        long oldest = 0, order = long.MaxValue;
        foreach (var (id, e) in _evictedUndo)
            if (e.Order < order) { order = e.Order; oldest = id; }
        _evictedUndo.Remove(oldest);
    }

    private void Touch(long id)
    {
        _lru.Remove(id);
        _lru.AddFirst(id);
    }

    private void Activate(Page page, Stopwatch sw)
    {
        if (_renderer is null) return;
        if (_page is not null)
        {
            bool oldDeleted = _page.Id == _forgottenActivePageId;
            if (oldDeleted) _forgottenActivePageId = 0;
            if (!oldDeleted)
            {
                // First, while the old page still has its autosave attached: a stroke being written is committed and an eraser
                // sweep in progress applied, so both are saved (they used to be dropped or left unsaved by a page switch).
                FinishActiveInput();
                EndTextEditImmediately();
                FlushAutosave();
                _viewMemory[_page.Id] = _view.State;
            }
            if (_tracker is not null)
            {
                _page.RemoveObserver(_tracker);
                _tracker = null;
            }
            _page.Undo.Changed -= OnUndoChanged;
            ClearSelection();
            if (oldDeleted) ReleaseRenderCaches(_page);
        }
        CancelActiveInput();
        _inertia.Stop();
        _wheel.Stop();
        _hasZoomAnchor = false;
        StopViewAnimation();
        _page = page;
        _lastPagePoint = _lastPasteAt = new Vector2(float.NaN); // the last page's points mean nothing here
        Touch(page.Id);
        _tracker = new AutosaveTracker(page.Id);
        _tracker.Changed += _ => ScheduleSave();
        page.AddObserver(_tracker);
        page.Undo.Changed += OnUndoChanged;
        _renderer.SetPage(page);
        _infiniteScrollExtent = RectF.Empty;
        _cachedContentPageId = 0;
        _cachedContentVersion = -1;
        _view.SetPage(page.Layout, _viewMemory.TryGetValue(page.Id, out var v) ? v : null);
        RenderNow();
        NotifyScrollState(force: true);
        double ms = sw.Elapsed.TotalMilliseconds;
        PerfCounters.Instance.PageSwitch.Record(ms);
        NibEventSource.Log.PageSwitch(page.Id, ms);
        string title = page.Title;
        var layout = page.Layout;
        long id = page.Id;
        _host.Post(_ui, h => h.OnPageShown(id, title, layout));
        OnUndoChanged();
        _renderer.Marked = RectF.Empty;
        ApplyReveal();
    }

    public void ForgetPage(long pageId, bool deleted = false) => _ink.TryEnqueue(() => ForgetPageOnInk(pageId, deleted, keepView: false));

    private void ForgetPageOnInk(long pageId, bool deleted, bool keepView)
    {
        if (_page?.Id == pageId)
        {
            if (!deleted) return;
            _forgottenActivePageId = pageId;
            _saveTimer?.Stop();
            _unsavedSince = 0;
            if (_tracker is not null)
            {
                _page.RemoveObserver(_tracker);
                _tracker = null;
            }
            CancelActiveInput();
            EndTextEditImmediately();
            _cache.Remove(pageId);
            _lru.Remove(pageId);
            _evictedUndo.Remove(pageId);
            if (!keepView) _viewMemory.Remove(pageId);
            return;
        }
        if (_cache.Remove(pageId, out var gone)) ReleaseRenderCaches(gone);
        _lru.Remove(pageId);
        _evictedUndo.Remove(pageId);
        if (deleted && !keepView) { _viewMemory.Remove(pageId); _pendingTitles.Remove(pageId); }
    }

    /// <summary>Immutable snapshot of the current page for export (taken on the ink thread).</summary>
    public Task<ExportPage?> SnapshotCurrentPage()
    {
        var tcs = new TaskCompletionSource<ExportPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() =>
        {
            if (_page is null) { tcs.TrySetResult(null); return; }
            FlushAutosave();
            tcs.TrySetResult(new ExportPage(_page.Title, _page.Layout, _page.Strokes.ToArray(), _page.Texts.ToArray()) { Images = _page.Images.ToArray() });
        }))
        {
            tcs.TrySetResult(null);
        }
        return tcs.Task;
    }

    /// <summary>
    /// New title of <paramref name="pageId"/>, which need not be the page on screen: it was typed on the UI thread, and the
    /// switch to the next page can overtake it. The caller stores the title; here only the page in memory is updated, or the
    /// title is kept for a page that is still loading.
    /// </summary>
    public void SetTitle(long pageId, string title) => _ink.TryEnqueue(() =>
    {
        if (_page?.Id == pageId) _page.SetTitle(title);
        else if (_cache.TryGetValue(pageId, out var cached)) cached.SetTitle(title);
        else _pendingTitles[pageId] = title;
    });

    /// <summary>Titles set while their page was not in memory (its load may have read the old one); applied by AddToCache.</summary>
    private readonly Dictionary<long, string> _pendingTitles = new();

    public void SetLayout(PageLayout layout) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        var merged = layout with { SheetCount = Math.Max(layout.SheetCount, _page.Layout.SheetCount) };
        if (merged == _page.Layout) return;
        bool modeChanged = merged.Mode != _page.Layout.Mode;
        _page.Execute(new LayoutCommand(_page.Layout, merged));
        if (modeChanged) _infiniteScrollExtent = RectF.Empty;
        _view.UpdateLayout(_page.Layout);
        RequestRender();
        NotifyScrollState(force: true);
    });

    // =====================================================================================
    // Autosave
    // =====================================================================================

    /// <summary>Writes pending changes. Runs on the ink thread: only collects the change set; disk I/O happens on the storage writer thread.</summary>
    private Task FlushAutosave()
    {
        DrainCommits();
        _saveTimer?.Stop();
        _unsavedSince = 0;
        if (_tracker is null || !_tracker.HasChanges) return Task.CompletedTask;
        return _storage.Save(_tracker.TakeChanges());
    }

    private static readonly TimeSpan MaxSaveDelay = TimeSpan.FromSeconds(3);
    private long _unsavedSince;
    private bool _saveQueued;

    /// <summary>
    /// Autosave 300 ms after the last edit, but at least every <see cref="MaxSaveDelay"/> while edits keep coming (steady
    /// typing or a long drawing session never paused long enough, so nothing reached the disk until it did).
    /// Called from inside page change notifications, so a due save is queued rather than run here.
    /// </summary>
    private void ScheduleSave()
    {
        long now = Stopwatch.GetTimestamp();
        if (_unsavedSince == 0) _unsavedSince = now;
        if (Stopwatch.GetElapsedTime(_unsavedSince, now) >= MaxSaveDelay)
        {
            if (_saveQueued) return;
            _saveQueued = true;
            _ink.TryEnqueue(DispatcherQueuePriority.Low, () => { _saveQueued = false; FlushAutosave(); });
            return;
        }
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    /// <summary>Flushes and waits (window closing). Safe to call from the UI thread.</summary>
    public void FlushAndWait(TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<Task>();
        if (!_ink.TryEnqueue(DispatcherQueuePriority.High, () => tcs.SetResult(FlushAutosave()))) return;
        if (tcs.Task.Wait(timeout)) tcs.Task.Result.Wait(timeout);
        _storage.Flush(timeout);
    }

    // =====================================================================================
    // Commands from the UI
    // =====================================================================================

    private bool ApplyUndoRedo(bool redo)
    {
        if (_page is null) return false;
        DrainCommits();
        ClearSelection();
        var prevLayout = _page.Layout;
        bool changed = redo ? _page.RedoLast() : _page.UndoLast();
        if (!changed) return false;
        if (_page.Layout != prevLayout)
        {
            if (_page.Layout.Mode != prevLayout.Mode) _infiniteScrollExtent = RectF.Empty;
            _view.UpdateLayout(_page.Layout);
            var updated = _page.Layout;
            _host.Post(_ui, h => h.OnLayoutChanged(updated));
        }
        RequestRender();
        NotifyScrollState(force: true);
        return true;
    }

    public void Undo() => _ink.TryEnqueue(() => ApplyUndoRedo(redo: false));

    public void Redo() => _ink.TryEnqueue(() => ApplyUndoRedo(redo: true));

    private void OnUndoChanged()
    {
        if (_page is null) return;
        bool u = _page.Undo.CanUndo, r = _page.Undo.CanRedo;
        _host.Post(_ui, h => h.OnUndoStateChanged(u, r));
    }

    public void ZoomPreset(ZoomPreset preset) => _ink.TryEnqueue(() =>
    {
        var from = _view.State;
        _inertia.Stop();
        _wheel.Stop();
        StopViewAnimation();
        _view.ApplyPreset(preset);
        SnapZoomAround(_w / 2, _h / 2);
        _perf?.MotionActive();
        BeginOrApplyViewTransition(from, _view.State, _canvasAnimMs);
    });

    public void ZoomBy(float factor) => _ink.TryEnqueue(() =>
    {
        var from = _view.State;
        _inertia.Stop();
        _wheel.Stop();
        if (_viewAnimActive)
        {
            // Chain consecutive Ctrl++ / Ctrl+- presses smoothly from the in-flight target.
            _view.State = _viewAnimTo;
            _view.Clamp();
        }
        _view.ZoomAt(factor, _w / 2, _h / 2);
        SnapZoomAround(_w / 2, _h / 2);
        _perf?.MotionActive();
        BeginOrApplyViewTransition(from, _view.State, _canvasAnimMs * 0.85);
    });

    public void ScrollBy(float dx, float dy) => _ink.TryEnqueue(() => ScrollByOnInk(dx, dy));

    /// <summary>
    /// Scrolls by a distance in page units (scrollbar arrow / track clicks). Chains from the in-flight target, so five quick
    /// clicks travel five steps instead of restarting from wherever the glide happened to be.
    /// </summary>
    public void ScrollByPage(float pageDx, float pageDy) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        float z = _view.State.Zoom;
        ScrollByOnInk(-pageDx * z, -pageDy * z);
    });

    private void ScrollByOnInk(float dx, float dy)
    {
        var from = _view.State;
        _inertia.Stop();
        _wheel.Stop();
        if (_viewAnimActive)
        {
            _view.State = _viewAnimTo;
            _view.Clamp();
        }
        _view.Pan(dx, dy);
        _perf?.MotionActive();
        BeginOrApplyViewTransition(from, _view.State, _canvasAnimMs * 0.7);
    }

    private void BeginOrApplyViewTransition(ViewState from, ViewState to, double durationMs, float? anchorX = null, float? anchorY = null)
    {
        if (!_canvasMotionEnabled || from.Equals(to))
        {
            _viewAnimActive = false;
            _view.State = to;
            _view.Clamp();
            RequestRender();
            PostViewIfEditing();
            NotifyScrollState(force: true);
            return;
        }
        _viewAnimRetargetable = false;
        _viewAnimFrom = from;
        _viewAnimTo = to;
        _viewAnimAnchorX = anchorX ?? _w * 0.5f;
        _viewAnimAnchorY = anchorY ?? _h * 0.5f;
        _viewAnimStartTicks = Stopwatch.GetTimestamp();
        _viewAnimDurationMs = Math.Clamp(durationMs, 60.0, 280.0);
        _viewAnimActive = true;
        _view.State = from;
        RequestRender();
    }

    private void StopViewAnimation(bool snapToTarget = false)
    {
        if (!_viewAnimActive) return;
        _viewAnimActive = false;
        _viewAnimRetargetable = false;
        if (snapToTarget)
        {
            _view.State = _viewAnimTo;
            _view.Clamp();
            RequestRender();
            PostViewIfEditing();
            NotifyScrollState(force: true);
        }
    }

    /// <summary>
    /// Moves the horizontal scroll position from the UI scrollbar (page coordinates). <paramref name="glide"/> is for discrete
    /// jumps (track click, arrow button, keyboard on the bar): the page eases there instead of teleporting a screen away.
    /// </summary>
    public void ScrollToPageX(float pageX, bool dragging, bool glide = false) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        ScrollViewTo(-pageX * _view.State.Zoom, null, dragging, glide);
    });

    /// <summary>Moves the vertical scroll position from the UI scrollbar (page coordinates). See <see cref="ScrollToPageX"/>.</summary>
    public void ScrollToPageY(float pageY, bool dragging, bool glide = false) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        ScrollViewTo(null, -pageY * _view.State.Zoom, dragging, glide);
    });

    /// <summary>Moves both scroll positions atomically (the canvas minimap). A press glides; the drag that follows retargets it.</summary>
    public void ScrollToPage(float pageX, float pageY, bool dragging, bool glide = false) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        float zoom = _view.State.Zoom;
        ScrollViewTo(-pageX * zoom, -pageY * zoom, dragging, glide);
    });

    /// <summary>
    /// Shared scroll path for the scrollbars and minimap. Three cases:
    /// <list type="bullet">
    /// <item>a glide is still landing and the pointer moves: the glide's target follows the pointer (no jump, no restart);</item>
    /// <item><paramref name="glide"/>: ease from the live position to the target (interrupting any glide mid-flight);</item>
    /// <item>otherwise (thumb drag): track 1:1 on the next display frame.</item>
    /// </list>
    /// </summary>
    private void ScrollViewTo(float? offsetX, float? offsetY, bool dragging, bool glide)
    {
        _inertia.Stop();
        _wheel.Stop();
        _scrubbing = dragging;
        if (_viewAnimActive && _viewAnimRetargetable && !glide)
        {
            var cur = _view.State;
            _view.State = _viewAnimTo;
            _view.SetOffset(offsetX ?? _viewAnimTo.OffsetX, offsetY ?? _viewAnimTo.OffsetY);
            _viewAnimTo = _view.State;
            _view.State = cur;
            _perf?.MotionActive();
            RequestPacedRender();
            return;
        }
        if (glide && _canvasMotionEnabled)
        {
            var from = _view.State;
            StopViewAnimation();
            _view.SetOffset(offsetX ?? from.OffsetX, offsetY ?? from.OffsetY);
            var to = _view.State;
            _perf?.MotionActive();
            BeginOrApplyViewTransition(from, to, _canvasAnimMs * 0.9);
            _viewAnimRetargetable = _viewAnimActive;
            return;
        }
        StopViewAnimation();
        _view.SetOffset(offsetX ?? _view.State.OffsetX, offsetY ?? _view.State.OffsetY);
        if (dragging) { _perf?.MotionActive(); RequestPacedRender(); } else RequestRender();
        PostViewIfEditing();
        NotifyScrollState(lockExtent: dragging, force: !dragging);
    }

    /// <summary>Holds Spacebar-to-pan mode so mouse/pen drag pans freely in any direction.</summary>
    public void SetPanModifier(bool active) => _ink.TryEnqueue(() =>
    {
        if (_panModifierHeld == active) return;
        _panModifierHeld = active;
        if (active && _renderer is not null && _mode == Mode.None && _renderer.Hover is not null)
        {
            _renderer.Hover = null;
            RequestRender();
        }
        ApplyCursorShape(Tool);
    });

    public void DeleteSelection() => _ink.TryEnqueue(() =>
    {
        if (_page is null || _selection.IsEmpty) return;
        _page.Execute(SelectionOps.Delete(_selection));
        ClearSelection();
        RequestRender();
        NotifyScrollState();
    });

    public void CopySelection(Action<string>? copyText = null) => _ink.TryEnqueue(() =>
    {
        if (_selection.IsEmpty) return;
        s_clipStrokes = _selection.Strokes.ToList();
        s_clipTexts = _selection.Texts.ToList();
        s_clipImages = _selection.Images.ToList();
        string text = string.Join("\n", s_clipTexts.Select(t => t.Text.PlainText));
        if (copyText is not null) Platform.UiTimers.Post(_ui, () => copyText(text));
    });

    public void CutSelection(Action<string>? copyText = null)
    {
        CopySelection(copyText);
        DeleteSelection();
    }

    public void Paste() => _ink.TryEnqueue(() =>
    {
        if (_page is null || !HasClipboard) return;
        var bounds = RectF.Empty;
        foreach (var s in s_clipStrokes) bounds = bounds.Union(s.Bounds);
        foreach (var t in s_clipTexts) bounds = bounds.Union(t.Bounds);
        foreach (var i in s_clipImages) bounds = bounds.Union(i.Bounds);
        // At the last touched point, a step further for every paste on the same spot.
        var at = InsertionPoint();
        _pasteRepeat = at == _lastPasteAt ? _pasteRepeat + 1 : 0;
        _lastPasteAt = at;
        var d = SelectionOps.PasteOffset(bounds, at, _pasteRepeat);
        PasteAndSelect(s_clipStrokes, s_clipTexts, s_clipImages, d.X, d.Y, "Paste");
    });

    /// <summary>Where pasted ink or a new tagged paragraph goes: the last touched point, or near the top left of what is in view.</summary>
    private Vector2 InsertionPoint() => SelectionOps.InsertionPoint(_lastPagePoint, _view.VisiblePageRect, _page!.Layout);

    public bool HasClipboard => s_clipStrokes.Count > 0 || s_clipTexts.Count > 0 || s_clipImages.Count > 0;

    public void RecolorSelection(uint color) => _ink.TryEnqueue(() =>
    {
        if (_page is null || SelectionInfo.Strokes == 0) return;
        ApplyToSelection(SelectionOps.Recolor(_selection, color));
    });

    /// <summary>Ctrl+1..9 when no text is being edited: starts a new tagged paragraph where the user last wrote or tapped.</summary>
    public void TagAtCursor(int tagId) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        var at = InsertionPoint();
        // Below any text already there, not on top of it (tagging twice without tapping elsewhere).
        for (int guard = 0; guard < 200; guard++)
        {
            TextContainer? over = null;
            foreach (var t in _page.Texts)
                if (t.Bounds.Contains(at.X + TextContainer.TagGutter, at.Y + 1f)) { over = t; break; }
            if (over is null) break;
            at.Y = over.Bounds.Bottom + 8f;
        }
        var p = Paragraph.Plain(string.Empty).WithTag(tagId, true);
        var c = new TextContainer(IdGenerator.Next(), _page.NextZ(), at.X + TextContainer.TagGutter, at.Y,
            DefaultTextWidth(at.X), new RichText { Paragraphs = System.Collections.Immutable.ImmutableArray.Create(p) }) { Layer = _page.ActiveLayer };
        BeginTextEdit(c, isNew: true, caretParagraph: 0);
    });

    private float DefaultTextWidth(float x)
    {
        if (_page is null) return TextContainer.DefaultWidth;
        var l = _page.Layout;
        return l.Mode == PageMode.Fixed ? Math.Clamp(l.SheetWidth - x - 48, 120, TextContainer.DefaultWidth) : TextContainer.DefaultWidth;
    }

    // =====================================================================================
    // Text editing (the editor itself is a RichEditBox on the UI thread)
    // =====================================================================================

    private void BeginTextEdit(TextContainer c, bool isNew, int caretParagraph)
    {
        if (_page is null || _renderer is null) return;
        EndTextEditImmediately();
        ClearSelection();
        _editingId = c.Id;
        _editingIsNew = isNew;
        _editingOriginal = isNew ? null : c;
        if (isNew) _page.PutText(c); // visible immediately; recorded for undo only when committed
        _renderer.EditingTextId = c.Id;
        _renderer.EditingDraft = c.Text;
        _renderer.InvalidateText(c);
        RequestRender();
        var view = _view.State;
        _lastPostedView = view;
        _host.Post(_ui, h => h.OnTextEditRequested(c, view, isNew, caretParagraph));
    }

    /// <summary>Live draft while typing: the page shows tags and reserves space; no undo entries.</summary>
    public void UpdateTextDraft(long id, RichText draft) => _ink.TryEnqueue(() =>
    {
        if (_editingId != id || _renderer is null || _page?.FindText(id) is not { } c) return;
        _renderer.EditingDraft = draft;
        _renderer.InvalidateText(c);
        if (RichTextEquals(c.Text, draft) && TagsEqual(c.Text, draft))
        {
            _renderer.InvalidateText(c.WithText(draft));
            RequestRender();
            return;
        }
        // The draft also goes onto the page, without an undo step (the whole edit becomes one step when it is committed), so
        // autosave writes it: a crash, power cut or forced restart while typing loses seconds, not everything in the box.
        _page.PutText(c.WithText(draft, c.MeasuredHeight)); // observers repaint the old and new area and queue the save
        RequestRender();
    });

    /// <summary>
    /// Editing finished: one undo step for the whole edit; empty new boxes disappear. High priority, like page switches and the
    /// flush on exit, so neither can overtake a commit that was queued before it and drop the edit.
    /// With <paramref name="select"/> the box stays selected, so it can be moved or deleted next.
    /// </summary>
    public void CommitTextEdit(long id, RichText final, bool select = false) => _ink.TryEnqueue(DispatcherQueuePriority.High, () =>
    {
        if (_editingId != id || _page is null || _renderer is null) return;
        var current = _page.FindText(id);
        _editingId = 0;
        _renderer.EditingTextId = 0;
        _renderer.EditingDraft = null;
        if (current is null) return;
        _renderer.InvalidateText(current);
        if (final.IsBlank && !current.IsNote) // an empty note stays: it may be there for its color, or to draw on
        {
            if (_editingIsNew) _page.RemoveText(id);
            else _page.Execute(new TextCommand("Delete text", _editingOriginal, null));
        }
        else
        {
            var orig = _editingOriginal;
            bool unchanged = !_editingIsNew && orig is not null && RichTextEquals(orig.Text, final) && TagsEqual(orig.Text, final)
                             && orig.X == current.X && orig.Y == current.Y && orig.Width == current.Width && orig.Paper == current.Paper;
            if (!unchanged)
            {
                var updated = current.With(text: final, measuredHeight: 0); // where it is now: it may have been dragged away meanwhile
                _page.PutText(updated);
                _page.Undo.Push(new TextCommand(_editingIsNew ? "Text" : "Edit text", orig, updated));
            }
            else if (orig is not null && !ReferenceEquals(current, orig)) _page.PutText(orig); // typed, then put back as it was: undo the saved drafts
        }
        _editingOriginal = null;
        if (!_selection.IsEmpty) // a press on the note's edge closed the editor and is already dragging the note
        {
            _selection.Refresh(_page);
            ShareSelection();
        }
        else if (select && _page.FindText(id) is { } done)
        {
            if (done.IsNote) SelectNote(done);
            else { _selection.Texts.Add(done); ShowSelection(); }
        }
        RequestRender();
        NotifyScrollState();
    });

    private static bool TagsEqual(RichText a, RichText b)
    {
        if (a.Paragraphs.Length != b.Paragraphs.Length) return false;
        for (int i = 0; i < a.Paragraphs.Length; i++)
            if (!a.Paragraphs[i].TagIds.SequenceEqual(b.Paragraphs[i].TagIds) || a.Paragraphs[i].Checked != b.Paragraphs[i].Checked) return false;
        return true;
    }

    private static bool RichTextEquals(RichText? a, RichText b)
    {
        if (a is null || a.Paragraphs.Length != b.Paragraphs.Length) return false;
        for (int i = 0; i < a.Paragraphs.Length; i++)
        {
            var pa = a.Paragraphs[i];
            var pb = b.Paragraphs[i];
            if (pa.Kind != pb.Kind || pa.Indent != pb.Indent || pa.Runs.Length != pb.Runs.Length) return false;
            for (int r = 0; r < pa.Runs.Length; r++)
                if (pa.Runs[r].Text != pb.Runs[r].Text || pa.Runs[r].Style != pb.Runs[r].Style) return false;
        }
        return true;
    }

    private void EndTextEditImmediately()
    {
        if (_editingId == 0) return;
        // The UI normally commits through CommitTextEdit. When the engine ends the edit itself (page switch), the latest draft is
        // already on the page: keep it and give it its undo step. A new box that is still empty goes away.
        if (_page?.FindText(_editingId) is { } current)
        {
            if (current.Text.IsBlank && !current.IsNote)
            {
                _page.RemoveText(_editingId);
                if (!_editingIsNew && _editingOriginal is { } origBlank)
                    _page.Undo.Push(new TextCommand("Delete text", origBlank, null));
            }
            else if (_editingIsNew) _page.Undo.Push(new TextCommand("Text", null, current));
            else if (_editingOriginal is { } orig && !ReferenceEquals(orig, current)) _page.Undo.Push(new TextCommand("Edit text", orig, current));
        }
        _editingOriginal = null;
        _editingId = 0;
        if (_renderer is not null)
        {
            _renderer.EditingTextId = 0;
            _renderer.EditingDraft = null;
        }
        _host.Post(_ui, h => h.OnTextEditEnded());
    }

    private void PostViewIfEditing()
    {
        var v = _view.State;
        bool zoomChanged = MathF.Abs(v.Zoom - _lastPostedView.Zoom) >= 0.002f;
        if (_editingId == 0 && _selection.IsEmpty && !zoomChanged) return;
        if (v.Equals(_lastPostedView)) return;
        _lastPostedView = v;
        if (_editingId != 0 || zoomChanged) _host.Post(_ui, h => h.OnViewChanged(v));
        if (!_selection.IsEmpty) PostSelection();
    }

    // =====================================================================================
    // Rendering loop
    // =====================================================================================

    /// <summary>Coalesces render requests: runs once after all pending input has been processed.</summary>
    private void RequestRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        _ink.TryEnqueue(DispatcherQueuePriority.Low, RenderFrame);
    }

    /// <summary>
    /// Display-paced render for continuous writing, hovering, erasing, pan/zoom and async tile completions:
    /// renders immediately when a refresh slot is open (0 ms first-frame latency), or coalesces 133–240 Hz
    /// bursts onto the next compositor VBlank — preventing DXGI flip-queue stalls and cutting GPU battery draw 3–4×.
    /// </summary>
    private void RequestPacedRender()
    {
        if (_renderQueued || _pacedRenderPending) return;
        if (_pacer is not null && _lastPresentTicks != 0 && !_presentPaced)
        {
            double sinceMs = (Stopwatch.GetTimestamp() - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency;
            double frameMs = 1000.0 / TargetFps;
            // On the timer (every mode but the display's own rate) a frame slot is a promise: no frames in between, so the cap holds.
            if (sinceMs < frameMs * (UsesTimerPacing ? 0.95 : 0.72))
            {
                _pacedRenderPending = true;
                RequestAnimationFrame();
                return;
            }
        }
        RequestRender();
    }

    /// <summary>
    /// Continuous view motion (touchpad and wheel scrolling, touch pan and pinch, middle-button drag): at most one frame per
    /// target slot (100% display refresh by default, or 150%/200% in low-latency mode). Drawing a frame per input event let a
    /// fast touchpad stream (up to ~250 events a second) render ~1.4 frames per refresh. Deltas keep accumulating between
    /// frames, so nothing is lost.
    /// </summary>
    private void RequestMotionFrame()
    {
        if (_renderQueued || _pacedRenderPending) return;
        if (_pacer is not null && _lastPresentTicks != 0 && !_presentPaced)
        {
            double sinceMs = (Stopwatch.GetTimestamp() - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency;
            double frameMs = 1000.0 / TargetFps;
            // Draw at once when a frame slot has passed since the last one (lowest latency); a faster stream waits for the
            // next pacer tick, so frames stay evenly spaced at the target rate.
            if (sinceMs < frameMs * 0.9)
            {
                _pacedRenderPending = true;
                RequestAnimationFrame();
                return;
            }
        }
        RequestRender();
    }

    private void RenderNow()
    {
        _renderQueued = false;
        RenderFrame();
    }

    private RectF CurrentContentBounds()
    {
        if (_page is null) return RectF.Empty;
        if (_cachedContentPageId == _page.Id && _cachedContentVersion == _page.Version)
            return _cachedContentBounds;
        _cachedContentPageId = _page.Id;
        _cachedContentVersion = _page.Version;
        _cachedContentBounds = _page.ContentBounds;
        return _cachedContentBounds;
    }

    private readonly object _scrollGate = new();

    private void NotifyScrollState(bool lockExtent = false, bool force = false)
    {
        if (_page is null) return;
        var next = CanvasScrollMath.Compute(_page.Layout, CurrentContentBounds(), _view.State, _w, _h, _view.Margin, ref _infiniteScrollExtent, lockExtent)
            with { PageId = _page.Id };
        if (!force && _hasPostedScroll && ScrollStateNearlyEqual(_lastPostedScroll, next)) return;
        _hasPostedScroll = true;
        _lastPostedScroll = next;
        lock (_scrollGate) _latestScroll = next;

        // Throttle UI-thread ScrollBar/Minimap XAML updates during continuous scrolling (50 ms in Battery Saver, 24 ms otherwise)
        // so XAML layout never contends with UI-thread DirectManipulation touchpad callbacks; flush final resting state cleanly.
        long now = Stopwatch.GetTimestamp();
        double minMs = IsBatterySaver ? 50.0 : 24.0;
        if (!force && _lastScrollDispatchTicks != 0 && (now - _lastScrollDispatchTicks) * 1000.0 / Stopwatch.Frequency < minMs)
        {
            if (_scrollFlushTimer is not null && !_scrollFlushTimer.IsRunning)
                _scrollFlushTimer.Start();
            return;
        }
        _scrollFlushTimer?.Stop();
        DispatchLatestScrollState();
    }

    private void DispatchLatestScrollState()
    {
        _lastScrollDispatchTicks = Stopwatch.GetTimestamp();
        if (Interlocked.Exchange(ref _scrollPostPending, 1) == 0)
        {
            Platform.UiTimers.Post(_ui, () =>
            {
                Volatile.Write(ref _scrollPostPending, 0);
                ScrollState snap;
                lock (_scrollGate) snap = _latestScroll;
                _host.OnScrollStateChanged(snap);
            });
        }
    }

    private static bool ScrollStateNearlyEqual(in ScrollState a, in ScrollState b) =>
        AxisNearlyEqual(a.Horizontal, b.Horizontal)
        && AxisNearlyEqual(a.Vertical, b.Vertical)
        && a.SheetCount == b.SheetCount
        && a.IsInfinite == b.IsInfinite
        && a.PageBounds == b.PageBounds
        && MathF.Abs(a.Zoom - b.Zoom) < 0.001f
        && a.PageId == b.PageId
        && MathF.Abs(a.ContentBounds.Width - b.ContentBounds.Width) < 2f
        && MathF.Abs(a.ContentBounds.Height - b.ContentBounds.Height) < 2f;

    private static bool AxisNearlyEqual(in ScrollAxisState a, in ScrollAxisState b) =>
        a.Visible == b.Visible
        && Math.Abs(a.Minimum - b.Minimum) < 1.0
        && Math.Abs(a.Maximum - b.Maximum) < 1.0
        && Math.Abs(a.ViewportSize - b.ViewportSize) < 1.0
        && Math.Abs(a.Value - b.Value) < 0.5;

    private void RenderFrame()
    {
        _renderQueued = false;
        _pacedRenderPending = false;
        _idleTrimTimer?.Stop();
        if (_renderer is null || _page is null) return;
        long frameStart = Stopwatch.GetTimestamp();
        ApplyPendingResize();
        if (_eraseQueue.Count > 0) FlushErase(); // the eraser sweep gathered since the last frame, applied as one edit
        long now = Stopwatch.GetTimestamp();
        float dt = _lastAnimTicks == 0
            ? 1f / (float)Math.Max(_lastRefreshHz, 30.0)
            : (float)((now - _lastAnimTicks) / (double)Stopwatch.Frequency);
        bool wheelWasActive = _wheel.IsActive;
        if (_viewAnimActive)
        {
            double elapsedMs = (now - _viewAnimStartTicks) * 1000.0 / Stopwatch.Frequency;
            double u = Math.Clamp(elapsedMs / _viewAnimDurationMs, 0.0, 1.0);
            // Same strong ease-out as the shell's Composition animations (UiAnimator "Out"), so canvas and chrome decelerate alike.
            float ease = MotionCurve.Out.Evaluate((float)u);
            _view.State = ViewState.Interpolate(_viewAnimFrom, _viewAnimTo, _viewAnimAnchorX, _viewAnimAnchorY, ease);
            _view.Clamp();
            if (u >= 1.0)
            {
                _viewAnimActive = false;
                _viewAnimRetargetable = false;
                _view.State = _viewAnimTo;
                _view.Clamp();
                ScheduleSettle();
            }
            PostViewIfEditing();
            NotifyScrollState(lockExtent: _scrubbing, force: !_viewAnimActive);
        }
        else if (_wheel.IsActive)
        {
            if (_wheel.Step(dt, out float wdx, out float wdy, out float wzf, out float wax, out float way))
            {
                if (wdx != 0f || wdy != 0f) _view.Pan(wdx, wdy);
                if (MathF.Abs(wzf - 1f) > 1e-6f)
                {
                    _view.ZoomAt(wzf, wax, way);
                    _lastZoomAnchor = new Vector2(wax, way);
                    _hasZoomAnchor = true;
                }
            }
            if (_wheel.IsZooming) ScheduleSettle();
            PostViewIfEditing();
            NotifyScrollState(force: !_wheel.IsActive && !_wheel.IsTouchpadStream);
        }
        else if (_inertia.IsActive)
        {
            if (_inertia.Step(dt, out float dx, out float dy)) _view.Pan(dx, dy);
            if (!_inertia.IsActive) ScheduleSettle();
            PostViewIfEditing();
            NotifyScrollState();
        }
        bool touchpadWasPending = HasTouchpadPending;
        if (StepTouchpadPending())
        {
            PostViewIfEditing();
            // While the tracker runs, the scrollbars and minimap (UI-thread XAML) update only every 100 ms: the UI thread also
            // delivers the tracker's values, so it must stay mostly free. TouchpadEnd posts the final state.
            if (!_touchpadActive) NotifyScrollState(force: true);
            else if (Stopwatch.GetElapsedTime(_lastTouchpadScrollTicks).TotalMilliseconds >= 100)
            {
                _lastTouchpadScrollTicks = Stopwatch.GetTimestamp();
                NotifyScrollState(force: true);
            }
        }
        _lastAnimTicks = now;
        if (_mode == Mode.Ink && _latestPenPoint is { } lp)
        {
            if (!_snapped) UpdatePrediction(lp);
            _latestPenPoint = null;
        }
        _renderer.View = _view.State;
        _renderer.ZoomGestureActive = _gestures.IsManipulating
            || _wheel.IsZooming
            || _touchpadZooming
            || (_viewAnimActive && MathF.Abs(_viewAnimFrom.Zoom - _viewAnimTo.Zoom) > 1e-4f);
        _renderer.PanGestureActive = _gestures.IsManipulating || wheelWasActive || _inertia.IsActive || _mode == Mode.MousePan || _touchpadActive;
        bool continuous = _inertia.IsActive || _viewAnimActive || _wheel.IsActive || touchpadWasPending || _touchpadActive;
        double inputAgeMs = _pendingInputTicks != 0 ? (now - _pendingInputTicks) * 1000.0 / Stopwatch.Frequency : 0;
        bool more;
        bool atOnce = _renderer.PresentAtOnce = PresentsAtOnce;
        try { more = _renderer.Render(continuous, inputAgeMs); }
        catch (Exception e) when (DeviceLost(e)) { return; } // recovery is queued; it draws the next frame
        LastFrameWidth = _renderer.Width;
        // Never in the 75 % mode: following the display there would go over its cap.
        _presentPaced = !atOnce && !IsBatterySaver && _renderer.LastPresentMs > 250.0 / Math.Max(TargetFps, 30.0); // a quarter of a frame slot

        long presented = Stopwatch.GetTimestamp();
        _lastPresentTicks = presented;
        _lastPresentInSlot = _inPacedFrame;
        if (Diagnostics.FrameLog.On)
        {
            var what = (_mode == Mode.Ink ? FrameActivity.Ink : _mode == Mode.Erase ? FrameActivity.Erase : 0)
                | (_gestures.IsManipulating ? FrameActivity.Gesture : 0) | (_inertia.IsActive ? FrameActivity.Fling : 0)
                | (wheelWasActive ? FrameActivity.Wheel : 0) | (_viewAnimActive ? FrameActivity.ViewAnimation : 0)
                | (more ? FrameActivity.Tiles : 0) | (_touchpadActive ? FrameActivity.Touchpad : 0);
            Diagnostics.FrameLog.Frame(_renderer.SwapChain?.Canvas, frameStart, presented, inputAgeMs, what);
        }
        if (_pendingInputTicks != 0)
        {
            double ms = (presented - _pendingInputTicks) * 1000.0 / Stopwatch.Frequency;
            PerfCounters.Instance.InkInputToPresent.Record(ms);
            PerfCounters.Instance.LastInkLatencyMs = ms;
            NibEventSource.Log.InkInputToPresent(ms * 1000);
            _pendingInputTicks = 0;
        }
        if (_penDownHousekeeping)
        {
            // Both call into DWM, so they wait until the stroke's first frame is on its way (see OnPointerPressed).
            _penDownHousekeeping = false;
            _perf?.PenDown();
            RefreshPredictionFromDisplay();
        }
        bool animating = _inertia.IsActive || _viewAnimActive || wheelWasActive || _gestures.IsManipulating || touchpadWasPending;
        if (animating) PerfCounters.Instance.PanFrameInterval.Record(PerfCounters.Instance.LastFrameMs);
        FramePresented?.Invoke((presented - now) * 1000.0 / Stopwatch.Frequency);
        // Pace progressive background tiles and animations strictly to VSync so we never pile up back-to-back presents in one VBlank.
        if (more || _inertia.IsActive || _viewAnimActive || _wheel.IsActive || HasTouchpadPending || _touchpadActive)
        {
            if (more) _pacedRenderPending = true;
            RequestAnimationFrame();
        }
        else if (!animating && _mode == Mode.None)
        {
            _renderer.MarkIdle();
            if (IsBatterySaver) _idleTrimTimer?.Start();
        }
    }

    /// <summary>The next step of an animation (a fling), drawn at the next paced frame slot rather than spinning.</summary>
    private void RequestAnimationFrame()
    {
        if (_pacer is not null && !_presentPaced) _pacer.Request(TargetFps, UsesTimerPacing, _lastPresentInSlot ? 0 : _lastPresentTicks);
        else RequestRender();
    }

    private void MarkInput()
    {
        if (_pendingInputTicks == 0) _pendingInputTicks = Stopwatch.GetTimestamp();
    }

    private void ScheduleSettle()
    {
        _settleTimer?.Stop();
        _settleTimer?.Start();
    }

    /// <summary>After a zoom gesture, snap to a tile zoom level around the focal point so tiles are pixel-exact without jumping.</summary>
    private void SettleZoom()
    {
        if (_gestures.IsManipulating || _inertia.IsActive || _viewAnimActive || _wheel.IsActive || _touchpadActive) return;
        bool wasWheelZoom = _wheel.IsZooming;
        _wheel.EndZoomGesture();
        float ax = _hasZoomAnchor ? _lastZoomAnchor.X : _w * 0.5f;
        float ay = _hasZoomAnchor ? _lastZoomAnchor.Y : _h * 0.5f;
        _hasZoomAnchor = false;
        SnapZoomAround(ax, ay);
        PostViewIfEditing();
        NotifyScrollState(force: wasWheelZoom);
        RequestRender();
    }

    private void SnapZoomAround(float cx, float cy)
    {
        float snapped = Nib.Core.Rendering.TileMath.SnapZoom(_view.State.Zoom, _scale);
        if (MathF.Abs(snapped - _view.State.Zoom) > 1e-5f) _view.ZoomAt(snapped / _view.State.Zoom, cx, cy);
    }

    public void Dispose()
    {
        try { FlushAndWait(TimeSpan.FromSeconds(3)); } catch { }
        _ink.TryEnqueue(() =>
        {
            _saveTimer?.Stop();
            _settleTimer?.Stop();
            _scrollFlushTimer?.Stop();
            _holdTimer?.Stop();
            foreach (var p in _cache.Values) ReleaseRenderCaches(p);
            _cache.Clear();
            _perf?.Configure(false, Array.Empty<uint>()); // drop the refresh-rate request
            DisposeCursors();
            _pacer?.Dispose();
            _predictor?.Dispose();
            _renderer?.Dispose();
        });
        // The queue stays up: the page's input source lives on it, and the window lets go of that source a little later, while it
        // is being torn down. With the queue already gone, Windows ended the app with an error (about one close in six).
        // The thread ends with the process.
    }
}

internal static class HostExtensions
{
    /// <summary>Invokes a host callback on the UI thread, unless the window is closing.</summary>
    public static void Post(this IInkEngineHost host, DispatcherQueue ui, Action<IInkEngineHost> action) =>
        Platform.UiTimers.Post(ui, () => action(host));
}
