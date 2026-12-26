using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nib.App.Diagnostics;
using Nib.App.Ink;
using Nib.App.Platform;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.App.Text;
using Nib.App.Windowing;
using Nib.Core.Device;
using Nib.Core.Diagnostics;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Layout;
using Nib.Core.Model;
using Nib.Storage;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Nib.App;

public sealed partial class MainWindow : Window, IInkEngineHost
{
    private readonly LaunchOptions _options;
    private readonly SettingsStore _settings;
    private readonly WindowManager _windows;
    private readonly DispatcherQueue _ui;
    private readonly Toolbar _toolbar = new();
    private readonly UiStallWatchdog _watchdog;
    private readonly DebugOverlay _debug;
    private readonly Task<StorageService> _storageTask;
    private StorageService? _storage;
    private InkEngine? _engine;
    private TouchpadGestureBridge? _touchpadBridge;
    private TextEditorOverlay? _editor;
    private TextFormatBar? _formatBar;
    private ExportService? _export;
    private PerfHarness? _harness;
    private readonly List<(string Action, KeyboardAccelerator Accelerator)> _accelerators = new();
    private readonly Dictionary<int, TagDefinition> _tags = new();
    private DispatcherQueueTimer? _toastTimer, _titleTimer, _hScrollTimer, _vScrollTimer, _zoomHideTimer;
    private bool _panelLoaded, _engineStarted, _darkPages;
    private DeviceSnapshot _device = DeviceSnapshot.Unknown;
    private HardwareTuning _tuning = DeviceTuner.ComputeTuning(DeviceSnapshot.Unknown, new AppSettings());

    private PageLayout _currentLayout = new();
    private Point _toolbarDragStart;
    private float _toolbarDragDx, _toolbarDragDy;
    private readonly TranslateTransform _selectionBarTranslate = new();
    private readonly UISettings _uiSettings = new();
    private (long PageId, Task<InkEngine.EarlyPage?> Page)? _earlyPage;
    private bool _searchHovered, _hoveringZoom, _zoomMenuOpen;
    private bool _hScrollArmed, _vScrollArmed, _zoomArmed;
    private long _hScrollActiveTicks, _vScrollActiveTicks, _zoomActiveTicks;
    private int _lastZoomLabelLen;
    private long _zoomSuppressUntilTicks;
    private double _captionInsetDips = 142;
    private (uint Primary, uint Secondary)? _wallpaperColors;

    private AppSettings Settings => _settings.Current;

    internal MainWindow(LaunchOptions options)
    {
        _options = options;
        _ui = DispatcherQueue;
        StartupClock.Mark("WindowObject");
        _storageTask = Task.Run(() => new StorageService(AppPaths.Database));
        _settings = new SettingsStore(AppPaths.Settings);
        // Already under way while the window is built: the graphics device, and the page Nib opens on.
        _ = GraphicsDevice.CreateEarly();
        if (Settings.LastPageId is { } lastPage)
            _earlyPage = (lastPage, InkEngine.OpenEarly(_storageTask, lastPage, 1600, 1000, 1.5f));
        InitializeComponent();
        DesignTokens.ApplyChromelessTextBoxResources(TitleBox);
        DesignTokens.ApplyChromelessButtonResources(QuickSwitchButton);
        UiAnimator.SetOpacity(TitleEditCue, 0f);
        UiAnimator.SetOpacity(SearchPillAccentLine, 0f);
        UiAnimator.SetOpacity(HorizontalCanvasScroll, 0f);
        UiAnimator.SetOpacity(VerticalCanvasScroll, 0f);
        UiAnimator.AttachPressFeedback(NavigatorToggle, 0.94f);
        UiAnimator.AttachPressFeedback(BreadcrumbButton, 0.96f);
        UiAnimator.AttachPressFeedback(QuickSwitchButton, 0.98f);
        UiAnimator.AttachPressFeedback(ZoomButton, 0.95f);
        UiAnimator.AttachPressFeedback(ViewMenuButton, 0.94f);
        UiAnimator.AttachPressFeedback(SettingsButton, 0.94f);
        SelectionBar.RenderTransform = _selectionBarTranslate;
        DesignTokens.SetTabularNumbers(ZoomText);
        UiAnimator.OnMotionStarted = () => _engine?.NotifyShellMotion();
        StartupClock.Mark("XamlLoaded");

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        _windows = new WindowManager(this, Settings.Placement);
        Platform.CursorHider.RecoverAfterCrash(AppPaths.DataFolder);
        _windows.AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        _windows.RestorePlacement();

        _watchdog = new UiStallWatchdog(_ui);
        _debug = new DebugOverlay(DebugBadge, DebugText, _ui, _watchdog, () =>
            $"device {_engine?.DeviceDescription}\n{_engine?.InputDescription}\nstrokes on page {_engine?.StrokeCount}\nsafe area {_windows.SafeArea}");

        UiAnimator.Configure(Settings.Animations, Settings.PerformanceProfile, _uiSettings.AnimationsEnabled);
        _tuning = DeviceTuner.ComputeTuning(_device, Settings);
        _navWantOpen = Settings.NavigatorOpen;
        NavigatorControl.LoadCollapseState(Settings.CollapsedNotebooks, Settings.CollapsedSections);

        MinimapControl.Enabled = Settings.ShowMinimap;
        MinimapControl.NavigateRequested += (px, py, dragging, glide) => _engine?.ScrollToPage(px, py, dragging, glide);

        PaletteControl.PageChosen += pageId => Run(NavigateToPageAsync(pageId));
        PaletteControl.CommandChosen += ExecutePaletteCommand;
        PaletteControl.TextChosen += hit => Run(OpenTextHitAsync(hit));
        PaletteControl.TextSearcher = async (query, limit, wanted) => _storage is null
            ? Array.Empty<TextHit>()
            : await _storage.Read(s => wanted() ? s.SearchText(query, limit) : new List<TextHit>());

        _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;
        // Windows' "Animation effects" (reduced motion) and "Transparency effects" switches: the Glass light and lift, and the
        // backdrop's see-through, follow them live.
        try
        {
            _uiSettings.AnimationsEnabledChanged += OnSystemEffectsChanged;
            _uiSettings.AdvancedEffectsEnabledChanged += OnSystemEffectsChanged;
        }
        catch (Exception) { }

        StartupClock.Mark("WindowPlaced");
        ApplyBackdrop(); // and the theme
        StartupClock.Mark("Themed");
        BuildToolbar();
        StartupClock.Mark("ToolbarBuilt");
        ApplyShellPerformanceTuning();
        ApplyDock(Settings.ToolbarDock);
        WireNavigator();
        BuildOverflowMenu();
        RegisterAccelerators();
        StartupClock.Mark("ShellBuilt");

        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        Root.SizeChanged += (_, _) => { ApplyResponsiveLayout(); UpdateCaptionInset(); };
        NavDrawerHost.SizeChanged += (_, e) => NavEdgeShade.Height = e.NewSize.Height;
        TitleBar.SizeChanged += (_, _) => QueuePassthroughUpdate();
        DocumentHeader.SizeChanged += (_, _) => QueuePassthroughUpdate();
        QuickSwitchButton.SizeChanged += (_, _) => QueuePassthroughUpdate();
        TitleUtilityBar.SizeChanged += (_, _) => QueuePassthroughUpdate();

        InkPanel.Loaded += (_, _) => { _panelLoaded = true; StartupClock.Mark("PanelLoaded"); TryStartEngine(); };
        InkPanel.SizeChanged += (_, _) => ResizeEngine();
        InkPanel.CompositionScaleChanged += (_, _) => ResizeEngine();
        _windows.SafeAreaChanged += insets => Root.Padding = new Thickness(insets.Left, insets.Top, insets.Right, insets.Bottom);
        _windows.MonitorChanged += OnDisplayChanged;
        _windows.DisplayModeChanged += OnDisplayChanged;
        _windows.PostureChanged += () => { _device = _device with { SlateMode = DeviceProbe.IsSlateMode() }; ApplyDeviceTuning(); };
        _windows.WallpaperChanged += () => Run(RefreshWallpaperColorsAsync());
        _windows.PowerStateChanged += () =>
        {
            var (onBattery, saver) = DeviceProbe.ReadPowerState();
            _device = _device with { OnBattery = onBattery, BatterySaver = saver };
            ApplyDeviceTuning();
        };
        _windows.AppWindow.Changed += (_, e) =>
        {
            if (e.DidPresenterChange && _windows.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                EachEngine(x => x.TrimIdleMemory());
        };
        _windows.AppWindow.Closing += OnClosing;
        _windows.SessionEnding += OnSessionEnding;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) EachEngine(x => x.SetPanModifier(false)); };
        Activated += OnActivatedPauseToast;
        Root.PreviewKeyDown += OnRootPreviewKeyDown;
        Root.PreviewKeyUp += OnRootPreviewKeyUp;
        Activated += OnFirstActivated;

        _toastTimer = UiTimers.Create(_ui, 1600, () => UiAnimator.HideOverlay(Toast, slideY: 8f, originX: 0.5f, originY: 1f, scaleFromOrigin: true));
        _titleTimer = UiTimers.Create(_ui, 400, CommitTitle);

        _hScrollTimer = CreateHideTimer(1200, () =>
        {
            _hScrollArmed = false;
            if (_hoveringHScroll || _draggingHScroll) return;
            double idleMs = _hScrollActiveTicks != 0 ? Stopwatch.GetElapsedTime(_hScrollActiveTicks).TotalMilliseconds : 1200;
            if (idleMs < 1140)
            {
                _hScrollTimer!.Interval = TimeSpan.FromMilliseconds(Math.Max(60, 1200 - idleMs));
                _hScrollArmed = true;
                _hScrollTimer.Start();
                return;
            }
            _hScrollTimer!.Interval = TimeSpan.FromMilliseconds(1200);
            UiAnimator.FadeOpacity(HorizontalCanvasScroll, 0f);
        });
        _vScrollTimer = CreateHideTimer(1200, () =>
        {
            _vScrollArmed = false;
            if (_hoveringVScroll || _draggingVScroll) return;
            double idleMs = _vScrollActiveTicks != 0 ? Stopwatch.GetElapsedTime(_vScrollActiveTicks).TotalMilliseconds : 1200;
            if (idleMs < 1140)
            {
                _vScrollTimer!.Interval = TimeSpan.FromMilliseconds(Math.Max(60, 1200 - idleMs));
                _vScrollArmed = true;
                _vScrollTimer.Start();
                return;
            }
            _vScrollTimer!.Interval = TimeSpan.FromMilliseconds(1200);
            UiAnimator.FadeOpacity(VerticalCanvasScroll, 0f);
        });
        _zoomHideTimer = CreateHideTimer(2600, () =>
        {
            _zoomArmed = false;
            if (_hoveringZoom || _zoomMenuOpen) return;
            double idleMs = _zoomActiveTicks != 0 ? Stopwatch.GetElapsedTime(_zoomActiveTicks).TotalMilliseconds : 2600;
            if (idleMs < 2520)
            {
                _zoomHideTimer!.Interval = TimeSpan.FromMilliseconds(Math.Max(80, 2600 - idleMs));
                _zoomArmed = true;
                _zoomHideTimer.Start();
                return;
            }
            _zoomHideTimer!.Interval = TimeSpan.FromMilliseconds(2600);
            UiAnimator.HideOverlay(ZoomButton, slideY: -4f, originX: 0.5f, originY: 0f, scaleFromOrigin: true, onCollapsed: () =>
            {
                _hoveringZoom = false;
                QueuePassthroughUpdate();
            });
        });

        _zoomSuppressUntilTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        Run(InitializeStorageAsync());
        Run(ProbeDeviceAsync());
        Run(RefreshWallpaperColorsAsync());
    }

    /// <summary>Queues work on the UI thread; dropped when the window is closing by the time it runs.</summary>
    private void OnUi(Action action) => _ui.Post(action);

    private DispatcherQueueTimer CreateHideTimer(int ms, Action onTick) => UiTimers.Create(_ui, ms, onTick);

    private static uint ToArgb(Windows.UI.Color c) =>
        ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

    private uint TryGetSystemColor(UIColorType type, uint fallback)
    {
        try { return ToArgb(_uiSettings.GetColorValue(type)); }
        catch (Exception) { return fallback; }
    }

    private void OnSystemColorValuesChanged(UISettings sender, object args) =>
        OnUi(() =>
        {
            UiAnimator.Configure(Settings.Animations, Settings.PerformanceProfile, _uiSettings.AnimationsEnabled);
            ApplyDynamicTopBarColors();
            Run(RefreshWallpaperColorsAsync());
        });

    private void OnSystemEffectsChanged(UISettings sender, object args) =>
        OnUi(() =>
        {
            UiAnimator.Configure(Settings.Animations, Settings.PerformanceProfile, _uiSettings.AnimationsEnabled);
            ApplyDynamicTopBarColors();
        });

    private bool SkipWallpaper => _tuning.SkipWallpaperSampling && Settings.AccentSource != AccentSource.Wallpaper;

    private async Task RefreshWallpaperColorsAsync()
    {
        if (SkipWallpaper)
        {
            _wallpaperColors = null;
            ApplyDynamicTopBarColors();
            return;
        }
        uint sysAccent = TryGetSystemColor(UIColorType.Accent, 0xFF2B6CB0);
        uint fallbackPrimary = TryGetSystemColor(UIColorType.AccentLight1, sysAccent);
        uint fallbackSecondary = TryGetSystemColor(
            Root.ActualTheme == ElementTheme.Dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1,
            fallbackPrimary);
        var sampled = await WallpaperColorSampler.SampleAsync(fallbackPrimary, fallbackSecondary);
        if (SkipWallpaper)
        {
            _wallpaperColors = null;
            ApplyDynamicTopBarColors();
            return;
        }
        _wallpaperColors = sampled;
        ApplyDynamicTopBarColors();
    }

    // =====================================================================================
    // Device tuning
    // =====================================================================================

    private async Task ProbeDeviceAsync()
    {
        IntPtr hwnd = _windows.Hwnd;
        try { _device = await Task.Run(() => DeviceProbe.Probe(hwnd)); }
        catch (Exception e) { CrashLog.Write(e); return; }
        if (_settings.IsFirstRun)
        {
            DeviceTuner.ApplyFirstRunDefaults(Settings, _device);
            _settings.SaveSoon();
            ApplyTheme();
        }
        ApplyDeviceTuning();
    }

    private void ApplyShellPerformanceTuning()
    {
        _toolbar.SolidChrome = _tuning.SolidOverlays;
        MinimapControl.SolidChrome = _tuning.SolidOverlays;
        MinimapControl.ThrottleMs = _tuning.MinimapThrottleMs;
        PaletteControl.SolidChrome = _tuning.SolidOverlays;
        ApplyDynamicTopBarColors();
    }

    private void ApplyDeviceTuning()
    {
        var prevForceSolid = _tuning.ForceSolidBackdrop;
        var prevSkipWallpaper = SkipWallpaper;
        _tuning = DeviceTuner.ComputeTuning(_device, Settings);
        UiAnimator.Configure(Settings.Animations, Settings.PerformanceProfile, _uiSettings.AnimationsEnabled);
        ApplyShellPerformanceTuning();
        if (prevForceSolid != _tuning.ForceSolidBackdrop) ApplyBackdrop();
        if (SkipWallpaper && !prevSkipWallpaper)
        {
            _wallpaperColors = null;
            ApplyDynamicTopBarColors();
        }
        else if (!SkipWallpaper && (prevSkipWallpaper || _wallpaperColors is null))
        {
            Run(RefreshWallpaperColorsAsync());
        }
        bool allowCanvasMotion = Settings.Animations.AllowCanvas(Settings.PerformanceProfile);
        EachEngine(x => x.ConfigureDevice(Settings.PerformanceModeWhileWriting, CpuTopology.PerformanceCores(_device.Cores), _tuning));
        EachEngine(x => x.SetLowLatencyMode(Settings.LowLatencyMode, Settings.VerticalSync));
        EachEngine(x => x.SetAntiAliasing(Settings.AntiAliasing));
        EachEngine(x => x.SetCanvasMotion(allowCanvasMotion, Settings.Animations.DurationMs));
        _touchpadBridge?.SetInertiaEnabled(allowCanvasMotion);
        _side?.Touchpad.SetInertia(allowCanvasMotion);
        EachEngine(x => x.SetWheelScrollScale(Win32.WheelScrollScale()));
        double size = Settings.ToolbarButtonSize > 0 ? Settings.ToolbarButtonSize : DeviceTuner.ToolbarButtonSize(_device.SlateMode);
        if (_toolbar.ButtonSize != size)
        {
            _toolbar.ButtonSize = size;
            ApplyDock(Settings.ToolbarDock);
        }
        PushTool();
    }

    private void OnDisplayChanged()
    {
        double hz = Win32.RefreshRate(_windows.Hwnd);
        _device = _device with { RefreshHz = hz };
        EachEngine(x => x.SetRefreshRate(hz));
    }

    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnFirstActivated;
        _windows.Start();
        WindowFeedback.DisablePenVisuals(_windows.Hwnd);
        UpdateCaptionInset();
        ApplyResponsiveLayout();
        QueuePassthroughUpdate();
        if (_options.DebugOverlay || Settings.DebugOverlay) _debug.Toggle(true);
    }

    private async Task InitializeStorageAsync()
    {
        try { _storage = await _storageTask; }
        catch (Exception e)
        {
            CrashLog.Write(e);
            ShowToast("Could not open your notebooks. See crash.log in the data folder.");
            return;
        }
        StartupClock.Mark("StorageOpen");
        _storage.SaveFailed += e =>
        {
            CrashLog.Write(e);
            OnUi(() => ShowToast($"Can't save right now ({e.Message}). Nib keeps your changes and keeps trying.", 6000));
        };
        _storage.SaveRecovered += () => OnUi(() => ShowToast("All changes saved"));
        _storage.ChangesDiscarded += CrashLog.Write;
        if (DataLocation.StartupMessage is { } note) { ShowToast(note); }
        var tagDefs = await _storage.Read(s => s.ListTagDefinitions());
        foreach (var t in tagDefs) _tags[t.Id] = t;
        _export = new ExportService(_storage, _windows.Hwnd, () => _tags, () => Settings, _pictures = new ImageStore(_storage));
        TryStartEngine();
        await LoadInitialPageAsync();
        StartHousekeeping();
    }

    // =====================================================================================
    // Engine lifecycle
    // =====================================================================================

    private void TryStartEngine()
    {
        if (_engineStarted || !_panelLoaded || _storage is null) return;
        _engineStarted = true;
        bool allowCanvasMotion = Settings.Animations.AllowCanvas(Settings.PerformanceProfile);
        _engine = new InkEngine(InkPanel, _ui, this, _storage, CurrentToolState(), _pictures!) { Early = _earlyPage };
        _earlyPage = null;
        _editor = new TextEditorOverlay(Overlay, _engine, _ui) { DarkPages = _darkPages };
        _editor.EditingEnded += () => SetPageShortcutsEnabled(true);
        _formatBar = new TextFormatBar(FormatBar, PageHost, EdgeToolbarHost, _editor);
        _formatBar.Pages = async () => await _storage!.Read(s => s.ListAllPagesWithContext());
        _editor.PageTitle = PageTitleAsync;
        _formatBar.ApplyTheme(Root.ActualTheme == ElementTheme.Dark, _tuning.SolidOverlays);
        _engine.SetTags(_tags.Values);
        _engine.SetDarkMode(_darkPages, Settings.OledBlackPages);
        _engine.SetThemeColors(DesignTokens.DeskArgb(false), DesignTokens.DeskArgb(true), DesignTokens.AccentArgb(false), DesignTokens.AccentArgb(true), _paperDark = DesignTokens.PaperDarkArgb());
        WireLibrary();
        _engine.SetRefreshRate(Win32.RefreshRate(_windows.Hwnd));
        _engine.SetLowLatencyMode(Settings.LowLatencyMode, Settings.VerticalSync);
        _engine.SetAntiAliasing(Settings.AntiAliasing);
        _engine.SetWheelScrollScale(Win32.WheelScrollScale());
        _engine.ConfigureDevice(Settings.PerformanceModeWhileWriting, CpuTopology.PerformanceCores(_device.Cores), _tuning);
        _engine.SetCanvasMotion(allowCanvasMotion, Settings.Animations.DurationMs);
        if (_options.PerfMode) SetUpPerfHarness();
        if (_options.UiCheckOut is { } uiCheckOut) RunUiCheck(uiCheckOut);
        _engine.CursorKindChanged = kind => OnUi(() => SurfaceHost.ApplyCursor(kind));
        _engine.ColorPicked = color => OnUi(() => OnColorPicked(color));
        _engine.LinkOpened = link => OnUi(() => OpenLink(link));
        WireDrops();
        _engine.RulerClosed = () => { _toolbar.RulerOn = false; };
        if (_toolbar.RulerOn) _engine.ShowRuler(true);
        WireSurfaceMouse();
        _engine.Start((float)InkPanel.ActualWidth, (float)InkPanel.ActualHeight, InkPanel.CompositionScaleX, OnFirstFrame);
        StartupClock.Mark("EngineStarted");
        if (_pageId != 0) _engine.ShowPage(_pageId);
    }

    private void OnFirstFrame()
    {
        double ms = StartupClock.SinceProcessStartMs;
        StartupClock.Mark("FirstWritableFrame");
        _firstFrameShown = true;
        // Precision Touchpad pan/pinch over the page is run by Windows itself (InteractionTracker), like Edge and XAML scrolling.
        if (_engine is not null && _touchpadBridge is null)
        {
            var engine = _engine;
            // The tracker listens on its own composition sprite over the page. Windows' touchpad hit test only finds a visual
            // with content: on SurfaceHost's or InkPanel's own visual it never received a gesture.
            var hitVisual = CreateTouchpadHitVisual();
            _touchpadBridge = hitVisual is not null
                ? new TouchpadGestureBridge(hitVisual, engine, CursorInPanel, Settings.Animations.AllowCanvas(Settings.PerformanceProfile))
                : new TouchpadGestureBridge(SurfaceHost, engine, CursorInPanel, Settings.Animations.AllowCanvas(Settings.PerformanceProfile));
            engine.CancelTouchpadInertiaRequested = () => _ui.Post(() => _touchpadBridge?.CancelInertia(), DispatcherQueuePriority.High);
            engine.PenTouchIdle = () => OnUi(ArmTouchpadHitTesting);
            engine.PenTouchBusy = () => OnUi(() => _hitTestRearm?.Stop());
        }
        if (_harness is not null)
        {
            _harness.StartupMs = ms;
            _harness.Ready();
        }
        // Pre-measure collapsed navigator drawer on idle so the very first drawer slide-in never stalls frame 0.
        if (NavDrawerHost.Visibility == Visibility.Collapsed)
        {
            _ui.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (NavDrawerHost.Visibility == Visibility.Collapsed)
                {
                    try { NavigatorControl.Measure(new Size(NavigatorLayoutRules.DefaultWidth, Math.Max(400, Root.ActualHeight))); }
                    catch (Exception) { }
                }
            });
        }
    }

    // ---- The page's mouse input, in XAML ----
    // The page's input source takes only pen and touch: with Mouse on it, it also takes the Precision Touchpad and Windows can't
    // hand two-finger pans to the tracker. So mouse events over the page are handled here and posted to the ink thread. The pen
    // and touch never come through here.

    private bool _mouseCaptured;

    private void WireSurfaceMouse()
    {
        SurfaceHost.PointerPressed += OnSurfacePointerPressed;
        SurfaceHost.PointerMoved += OnSurfacePointerMoved;
        SurfaceHost.PointerReleased += OnSurfacePointerReleased;
        SurfaceHost.PointerEntered += OnSurfacePointerEntered;
        SurfaceHost.PointerExited += OnSurfacePointerExited;
        SurfaceHost.PointerCaptureLost += OnSurfacePointerCaptureLost;
        SurfaceHost.PointerCanceled += OnSurfacePointerCanceled;
        SurfaceHost.PointerWheelChanged += OnSurfacePointerWheelChanged;
        var ended = new PointerEventHandler(OnRootPointerEnded);
        Root.AddHandler(UIElement.PointerReleasedEvent, ended, handledEventsToo: true);
        Root.AddHandler(UIElement.PointerCanceledEvent, ended, handledEventsToo: true);
    }

    /// <summary>A forwarded finger or pen lifted somewhere else in the window (over the page its own handlers came first).</summary>
    private void OnRootPointerEnded(object sender, PointerRoutedEventArgs e)
    {
        _side?.Touchpad.Ended(e);
        if (!_xamlTouches.Remove(e.Pointer.PointerId) || _engine is null) return;
        _engine.MouseReleased(CurrentPoint(e), Array.Empty<InputPoint>());
        if (_xamlTouches.Count == 0) ArmTouchpadHitTesting();
    }

    private static bool IsMouse(PointerRoutedEventArgs e) => e.Pointer.PointerDeviceType == PointerDeviceType.Mouse;

    // The touchpad's hit-test sprite sits above the page, so while it is hit-testable Windows' hit test lands on it for every
    // pointer: the touchpad goes to the tracker (wanted), but pen and touch then go to XAML here instead of to the page's
    // ink-thread input source. So it is hit-testable only while the mouse/touchpad is in use. Pen hover or a touch turns it off
    // (pen hover usually comes well before the nib touches). A touch, or a pen put down within a few frames of coming into
    // range, has already been given to XAML by then: that one contact is forwarded from here. The next mouse or touchpad cursor
    // move turns it back on. XAML hit-testing ignores composition visuals, so the mouse always reaches SurfaceHost.
    private readonly HashSet<uint> _xamlTouches = new(); // touches and pens in contact that XAML has

    private void SetTouchpadHitTesting(bool on)
    {
        if (!on) _hitTestRearm?.Stop();
        if (_touchpadHitVisual is { } v && v.IsHitTestVisible != on) v.IsHitTestVisible = on;
    }

    // Pen out of range or the last finger up: give the touchpad its hit test back shortly after, so a two-finger scroll
    // without a cursor move first still goes to the tracker (not to the laggy wheel path). A pen or touch that arrives after
    // that reaches XAML and is handed back to the page source (HandOffPenOrTouch); a contact is forwarded, so nothing is lost.
    private DispatcherQueueTimer? _hitTestRearm;

    private void ArmTouchpadHitTesting()
    {
        if (_touchpadHitVisual is null || _xamlTouches.Count > 0) return;
        _hitTestRearm ??= UiTimers.Create(_ui, 350, () => { if (_xamlTouches.Count == 0) SetTouchpadHitTesting(true); });
        _hitTestRearm.Stop();
        _hitTestRearm.Start();
    }

    /// <summary>A pen or touch reached XAML: the sprite took its hit test. Hand pen and touch back to the page source.</summary>
    private bool HandOffPenOrTouch(PointerRoutedEventArgs e)
    {
        var type = e.Pointer.PointerDeviceType;
        if (type is not (PointerDeviceType.Pen or PointerDeviceType.Touch)) return false;
        SetTouchpadHitTesting(false);
        return true;
    }

    // XAML points can't be read on the ink thread, so every one is copied here, on the UI thread (InputPoint.Copy).
    private InputPoint[] IntermediatePoints(PointerRoutedEventArgs e)
    {
        var list = e.GetIntermediatePoints(InkPanel);
        var points = new InputPoint[list.Count];
        for (int i = 0; i < points.Length; i++) points[i] = InputPoint.Copy(list[i]);
        return points;
    }

    private InputPoint CurrentPoint(PointerRoutedEventArgs e) => InputPoint.Copy(e.GetCurrentPoint(InkPanel));

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (HandOffPenOrTouch(e))
        {
            // This contact stays with XAML until it lifts (implicit capture): forward it so the first finger or stroke isn't lost.
            if (_engine is not null)
            {
                e.Handled = true;
                _xamlTouches.Add(e.Pointer.PointerId);
                _engine.MousePressed(CurrentPoint(e));
            }
            return;
        }
        if (!IsMouse(e) || _engine is null) return;
        e.Handled = true;
        _mouseCaptured = SurfaceHost.CapturePointer(e.Pointer);
        _engine.MousePressed(CurrentPoint(e));
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (HandOffPenOrTouch(e))
        {
            if (_xamlTouches.Contains(e.Pointer.PointerId) && _engine is not null)
            {
                e.Handled = true;
                _engine.MouseMoved(CurrentPoint(e), IntermediatePoints(e)); // every sample: a pen or a drawing finger needs them
            }
            return;
        }
        if (!IsMouse(e) || _engine is null) return;
        e.Handled = true;
        SetTouchpadHitTesting(true); // the mouse or touchpad is in use: two-finger scrolls go to the tracker again
        var pt = CurrentPoint(e);
        // Only a drag needs every sample (drawing); hover and the cursor only need the latest position.
        bool dragging = pt.IsLeftButtonPressed || pt.IsMiddleButtonPressed || pt.IsRightButtonPressed;
        _engine.MouseMoved(pt, dragging ? IntermediatePoints(e) : Array.Empty<InputPoint>());
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (HandOffPenOrTouch(e))
        {
            if (_xamlTouches.Remove(e.Pointer.PointerId) && _engine is not null)
            {
                e.Handled = true;
                _engine.MouseReleased(CurrentPoint(e), IntermediatePoints(e));
                if (_xamlTouches.Count == 0) ArmTouchpadHitTesting();
            }
            return;
        }
        if (!IsMouse(e) || _engine is null) return;
        e.Handled = true;
        var pt = CurrentPoint(e);
        var points = IntermediatePoints(e);
        if (_mouseCaptured)
        {
            _mouseCaptured = false; // a release, not a lost capture
            SurfaceHost.ReleasePointerCapture(e.Pointer);
        }
        _engine.MouseReleased(pt, points);
    }

    private void OnSurfacePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (HandOffPenOrTouch(e)) return;
        if (!IsMouse(e) || _engine is null) return;
        _engine.MouseEntered(CurrentPoint(e));
    }

    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e)
    {
        // A pen too: lifted away after a forwarded stroke, its hover mark would stay on the page.
        if (_engine is null || !(IsMouse(e) || e.Pointer.PointerDeviceType == PointerDeviceType.Pen)) return;
        _engine.MouseExited(CurrentPoint(e));
    }

    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        // XAML drops its implicit capture of a forwarded finger while it is still down and still reporting (seen on every pinch
        // in a maximized window, a few frames in) and refuses a new one, but goes on sending its moves. The finger is only done
        // when it lifts or is canceled; OnRootPointerEnded sees that too when it happens over the toolbar or a panel.
        if (_xamlTouches.Contains(e.Pointer.PointerId) && e.Pointer.IsInContact) return;
        OnSurfacePointerCanceled(sender, e);
    }

    private void OnSurfacePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen)
        {
            if (_xamlTouches.Remove(e.Pointer.PointerId)) _engine?.MouseCaptureLost(e.Pointer.PointerId);
            return;
        }
        if (!IsMouse(e) || _engine is null || !_mouseCaptured) return;
        _mouseCaptured = false;
        _engine.MouseCaptureLost(e.Pointer.PointerId);
    }

    private void OnSurfacePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!IsMouse(e) || _engine is null) return;
        e.Handled = true;
        SetTouchpadHitTesting(true); // a wheel here: the next two-finger scroll goes to the tracker
        _engine.MouseWheel(CurrentPoint(e), e.KeyModifiers);
    }

    // The touchpad tracker's hit-test sprite: a child visual of SurfaceHost sized to it. Its brush is almost transparent (alpha 1)
    // so Windows' hit test sees content; XAML hit-testing ignores composition child visuals, so it doesn't block the mouse.
    private Microsoft.UI.Composition.SpriteVisual? _touchpadHitVisual;

    private Microsoft.UI.Composition.SpriteVisual? CreateTouchpadHitVisual()
    {
        try
        {
            var compositor = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SurfaceHost).Compositor;
            var sprite = compositor.CreateSpriteVisual();
            sprite.Brush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(1, 0, 0, 0));
            sprite.Size = new System.Numerics.Vector2((float)SurfaceHost.ActualWidth, (float)SurfaceHost.ActualHeight);
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetElementChildVisual(SurfaceHost, sprite);
            SurfaceHost.SizeChanged += OnSurfaceHostSizeChangedForHitVisual;
            _touchpadHitVisual = sprite;
            return sprite;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return null;
        }
    }

    private void OnSurfaceHostSizeChangedForHitVisual(object sender, SizeChangedEventArgs e)
    {
        if (_touchpadHitVisual is { } v) v.Size = new System.Numerics.Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
    }

    /// <summary>UI thread: the mouse cursor in page-panel DIPs (the touchpad pinch focal point), or null.</summary>
    private System.Numerics.Vector2? CursorInPanel() => CursorIn(InkPanel);

    private System.Numerics.Vector2? CursorIn(UIElement panel)
    {
        try
        {
            if (!Win32.GetCursorPos(out var screen) || !TryScreenToRoot(screen.X, screen.Y, out var p)) return null;
            var local = Root.TransformToVisual(panel).TransformPoint(p);
            return new System.Numerics.Vector2((float)local.X, (float)local.Y);
        }
        catch (Exception) { return null; }
    }

    private bool TryScreenToRoot(int screenX, int screenY, out Point p)
    {
        p = default;
        var origin = new Win32.POINT();
        if (Root.XamlRoot is not { } xamlRoot || !Win32.ClientToScreen(_windows.Hwnd, ref origin)) return false;
        double scale = xamlRoot.RasterizationScale;
        if (scale <= 0) return false;
        p = new Point((screenX - origin.X) / scale, (screenY - origin.Y) / scale);
        return true;
    }

    private float _lastPanelW, _lastPanelH, _lastPanelScale;

    private void ResizeEngine()
    {
        if (_engine is null) return;
        float w = (float)InkPanel.ActualWidth, h = (float)InkPanel.ActualHeight, s = InkPanel.CompositionScaleX;
        if (w <= 0 || h <= 0) return;
        if (MathF.Abs(w - _lastPanelW) < 0.01f && MathF.Abs(h - _lastPanelH) < 0.01f && MathF.Abs(s - _lastPanelScale) < 0.0001f) return;
        _lastPanelW = w; _lastPanelH = h; _lastPanelScale = s;
        _harness?.OnResizeStarted();
        _engine.Resize(w, h, s);
    }

    private void SetUpPerfHarness()
    {
        string folder = _options.PerfOut ?? System.IO.Path.Combine(AppPaths.DataFolder, "perf");
        _harness = new PerfHarness(folder, _options.PerfScenario ?? "default", _ui, () =>
        {
            var t = InkPanel.TransformToVisual(null).TransformPoint(new Point(0, 0));
            double s = InkPanel.XamlRoot.RasterizationScale;
            Win32.POINT p = new() { X = 0, Y = 0 };
            Win32.ClientToScreen(_windows.Hwnd, ref p);
            return (_windows.Hwnd, p.X + (int)(t.X * s), p.Y + (int)(t.Y * s), (int)(InkPanel.ActualWidth * s), (int)(InkPanel.ActualHeight * s));
        }, () => { _ui.TryEnqueue(SaveAndClose); });
        _harness.Measurements.PredictionMs = Settings.PredictionMs;
        _harness.PredictionFor = hz => DeviceTuner.EffectivePredictionMs(Settings, hz);
        _harness.ApplyTool = ApplyPerfTool;
        _watchdog.Start();
        _engine!.FramePresented += _ =>
        {
            float rendered = _engine.LastFrameWidth;
            OnUi(() => _harness?.OnFramePresentedAfterResize(Math.Abs(InkPanel.ActualWidth - rendered) < 1));
        };
    }

    private void ApplyPerfTool(string name)
    {
        if (name == "two pages") { ToggleSide(); return; }
        if (name.StartsWith("pen:", StringComparison.Ordinal) && Enum.TryParse<PenKind>(name.AsSpan(4), out var kind))
        {
            int i = Math.Clamp(Settings.ActivePen, 0, Settings.Pens.Count - 1);
            Settings.Pens[i] = Settings.Pens[i].WithKind(kind);
            _toolbar.SetActive(ToolKind.Pen, i);
            _toolbar.UpdateActivePenVisual(Settings.Pens[i], i);
            PushTool();
        }
        else if (name == "highlighter") SelectTool(ToolKind.Highlighter);
        else if (name == "fill") SelectTool(ToolKind.Fill);
        else if (name == "shapes") SelectTool(ToolKind.Shapes);
        else if (name.StartsWith("eraser:", StringComparison.Ordinal))
        {
            Settings.EraserMode = name.EndsWith("pixel", StringComparison.Ordinal) ? EraserMode.Pixel : EraserMode.Stroke;
            SelectTool(ToolKind.Eraser);
        }
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args) => ShutDown();

    /// <summary>Closes the window from code. Windows raises Closing only when the user closes it, so the saving is done here.</summary>
    private void SaveAndClose()
    {
        ShutDown();
        Close();
    }

    private bool _shutDown;

    private void ShutDown()
    {
        if (_shutDown) return;
        _shutDown = true;
        if (_titleFocused || _titleTimer?.IsRunning == true) CommitTitle();
        _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged;
        try
        {
            _uiSettings.AnimationsEnabledChanged -= OnSystemEffectsChanged;
            _uiSettings.AdvancedEffectsEnabledChanged -= OnSystemEffectsChanged;
        }
        catch (Exception) { }
        CommitText();
        _windows.SavePlacement();
        _settings.SaveNow();
        UiTimers.Closed = true;
        _touchpadBridge?.Dispose();
        _touchpadBridge = null;
        if (_touchpadHitVisual is { } hit)
        {
            SurfaceHost.SizeChanged -= OnSurfaceHostSizeChangedForHitVisual;
            try { Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetElementChildVisual(SurfaceHost, null); hit.Dispose(); } catch (Exception) { }
            _touchpadHitVisual = null;
        }
        _engine?.Dispose();
        _side?.Touchpad.Dispose();
        _side?.Engine.Dispose();
        SurfaceHost.Dispose(); // its cached mouse cursors
        if (_storage is { UnsavedCount: > 0 } st)
            CrashLog.Write(new System.IO.IOException($"Nib closed with {st.UnsavedCount} page change(s) that could not be saved."));
        _handwriting?.Dispose();
        _storage?.Dispose();
        _watchdog.Dispose();
        _windows.Dispose();
        _ = Task.Run(async () => { await Task.Delay(2500); Environment.Exit(0); });
    }

    // =====================================================================================
    // Tools & Popovers
    // =====================================================================================

    private ToolState CurrentToolState()
    {
        var kind = _toolbar.ActiveKind;
        return new ToolState(kind, Settings.ActivePenPreset, Settings.Highlighter, Settings.EraserMode, Settings.EraserSize,
            Settings.BarrelButton, Settings.TouchDraws, Settings.PredictionMs, Settings.AutoPrediction,
            Settings.Pointer, Settings.TwoFingerTapUndo, Settings.ThreeFingerTapRedo, Settings.PalmRejectionMs, Settings.PalmSizeDips,
            Settings.ShapeSnap, Settings.ShapeSnapHoldMs, Settings.SnapLineAngles, Settings.Tilt,
            FillColor: Settings.FillColor, FillGapDips: Settings.FillGapDips, FillShapes: Settings.FillShapes,
            NoteColor: Settings.NoteColor, TapeColor: Settings.TapeColor, TapeWidth: Settings.TapeWidth, LineEnds: Settings.LineEnds);
    }

    private void PushTool()
    {
        var tool = CurrentToolState();
        EachEngine(x => x.Tool = tool);
    }

    private bool _toolbarControlsBuilt;
    private Orientation _lastBuiltToolbarOrientation = (Orientation)255;
    private bool _lastBuiltFocusToolbar;

    private void BuildToolbarControls()
    {
        Settings.ToolbarItems = ToolbarLayout.Normalize(Settings.ToolbarItems);
        bool focusMode = _windows?.IsFullScreen == true;
        _toolbar.Items = focusMode ? ToolbarLayout.ForFocus(Settings.ToolbarItems) : Settings.ToolbarItems;
        _toolbar.Floating = true;
        _toolbar.NavLabel = string.IsNullOrWhiteSpace(_pageTitle) ? "Untitled page" : _pageTitle;
        _toolbar.ButtonSize = PreferredButtonSize();
        _toolbar.Build(Settings.Pens, Settings.Highlighter, _toolbar.ActiveKind, Settings.ActivePen);
        _toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        bool horizontal = _toolbar.Orientation == Orientation.Horizontal;
        _toolbarWidth = _widthAtPreferred = horizontal ? _toolbar.DesiredSize.Width : 0;
        _toolbarHeight = _heightAtPreferred = !horizontal ? _toolbar.DesiredSize.Height : 0;
        _toolbarControlsBuilt = true;
        _lastBuiltToolbarOrientation = _toolbar.Orientation;
        _lastBuiltFocusToolbar = focusMode;
    }

    private double _toolbarWidth, _widthAtPreferred, _toolbarHeight, _heightAtPreferred;

    private double ToolbarSpace()
    {
        double w = PageHost.ActualWidth > 0 ? PageHost.ActualWidth : (Root.ActualWidth > 0 ? Root.ActualWidth : 1200);
        return Math.Max(220, w - 32);
    }

    private double ToolbarVerticalSpace()
    {
        double h = PageHost.ActualHeight > 0 ? PageHost.ActualHeight : (Root.ActualHeight > 0 ? Root.ActualHeight - 56 : 700);
        return Math.Max(200, h - 32);
    }

    private double PreferredButtonSize() =>
        Settings.ToolbarButtonSize > 0 ? Settings.ToolbarButtonSize : DeviceTuner.ToolbarButtonSize(_device.SlateMode);

    private void FitToolbarWidth(double available)
    {
        if (_toolbar.Orientation != Orientation.Horizontal || available <= 0) return;
        foreach (double size in new[] { 36.0, 32.0, 28.0 })
        {
            if (_toolbarWidth <= available) return;
            if (size >= _toolbar.ButtonSize) continue;
            _toolbar.ButtonSize = size;
            _toolbar.Build(Settings.Pens, Settings.Highlighter, _toolbar.ActiveKind, Settings.ActivePen);
            _toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _toolbarWidth = _toolbar.DesiredSize.Width;
        }
    }

    private void FitToolbarHeight(double available)
    {
        if (_toolbar.Orientation != Orientation.Vertical || available <= 0) return;
        foreach (double size in new[] { 36.0, 32.0, 28.0 })
        {
            if (_toolbarHeight <= available) return;
            if (size >= _toolbar.ButtonSize) continue;
            _toolbar.ButtonSize = size;
            _toolbar.Build(Settings.Pens, Settings.Highlighter, _toolbar.ActiveKind, Settings.ActivePen);
            _toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _toolbarHeight = _toolbar.DesiredSize.Height;
        }
    }

    private void BuildToolbar()
    {
        if (Settings.ToolbarVersion < ToolbarLayout.CurrentVersion)
        {
            Settings.ToolbarItems = ToolbarLayout.Migrate(Settings.ToolbarItems, Settings.ToolbarVersion);
            Settings.ToolbarVersion = ToolbarLayout.CurrentVersion;
            _settings.SaveSoon();
        }
        Settings.ToolbarItems = ToolbarLayout.Normalize(Settings.ToolbarItems);
        _toolbar.Items = Settings.ToolbarItems;
        if (Settings.ToolbarButtonSize > 0) _toolbar.ButtonSize = Settings.ToolbarButtonSize;
        _toolbar.FillColor = Settings.FillColor;
        _toolbar.NoteColor = Settings.NoteColor;
        _toolbar.TapeColor = Settings.TapeColor;
        Settings.RecentColors = Nib.Core.Rendering.RecentColors.Normalize(Settings.RecentColors);
        AdvancedColorPicker.Recent = Settings.RecentColors;
        AdvancedColorPicker.RecentChanged += () => _settings.SaveSoon();
        _toolbar.Build(Settings.Pens, Settings.Highlighter, ToolKind.Pen, Math.Clamp(Settings.ActivePen, 0, Math.Max(0, Settings.Pens.Count - 1)));
        _toolbar.ToolSelected += (kind, index) =>
        {
            if (kind == ToolKind.Pen) Settings.ActivePen = index;
            PushTool();
            _settings.SaveSoon();
        };
        _toolbar.ToolSettingsRequested += ShowToolSettings;
        _toolbar.CommandInvoked += OnToolbarCommand;
        _toolbar.UndoClicked += () => Acting?.Undo();
        _toolbar.RedoClicked += () => Acting?.Redo();
        _toolbar.AddPenClicked += () =>
        {
            if (Settings.Pens.Count >= 8) { ShowToast("Up to 8 favorite pens"); return; }
            Settings.Pens.Add(Settings.ActivePenPreset with { });
            Settings.ActivePen = Settings.Pens.Count - 1;
            RebuildToolbar();
        };
        _toolbar.DockDragStarted += OnToolbarDragStarted;
        _toolbar.DockDragMoved += OnToolbarDragMoved;
        _toolbar.DockDragEnded += OnToolbarDragEnded;
    }

    private DockSide _lastPreviewDock = (DockSide)255;

    private void OnToolbarDragStarted(PointerRoutedEventArgs e)
    {
        _lastPreviewDock = (DockSide)255;
        _toolbarDragStart = e.GetCurrentPoint(PageHost).Position;
        _toolbarDragDx = 0f;
        _toolbarDragDy = 0f;
        _toolbarFlick.Reset();
        UiAnimator.SetTranslation(EdgeToolbarHost, 0f, 0f);
    }

    private readonly FlickTracker _toolbarFlick = new();

    /// <summary>The edge a drag ends at: the one nearest to where its momentum would carry it.</summary>
    private DockSide EdgeAhead(Point pt)
    {
        var (vx, vy) = _toolbarFlick.Velocity(Environment.TickCount64);
        return ToolbarDockMath.NearestEdge(pt.X + FlickTracker.Project(vx), pt.Y + FlickTracker.Project(vy), PageHost.ActualWidth, PageHost.ActualHeight);
    }

    private Point ToolbarCenter() =>
        EdgeToolbarHost.TransformToVisual(PageHost).TransformPoint(new Point(EdgeToolbarHost.ActualWidth / 2, EdgeToolbarHost.ActualHeight / 2));

    private void OnToolbarDragMoved(PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(PageHost).Position;
        _toolbarDragDx = (float)(pt.X - _toolbarDragStart.X);
        _toolbarDragDy = (float)(pt.Y - _toolbarDragStart.Y);
        UiAnimator.SetTranslation(EdgeToolbarHost, _toolbarDragDx, _toolbarDragDy);
        _toolbarFlick.Add(pt.X, pt.Y, Environment.TickCount64);

        var candidate = EdgeAhead(pt);
        bool wasHidden = DockSnapPreview.Visibility != Visibility.Visible || UiAnimator.IsHiding(DockSnapPreview);
        bool edgeChanged = candidate != _lastPreviewDock;
        _lastPreviewDock = candidate;
        if (!wasHidden && !edgeChanged) return;

        (float sx, float sy) snapOffset = (0f, 0f);
        switch (candidate)
        {
            case DockSide.Top:
                DockSnapPreview.Width = 220; DockSnapPreview.Height = 46;
                DockSnapPreview.HorizontalAlignment = HorizontalAlignment.Center; DockSnapPreview.VerticalAlignment = VerticalAlignment.Top;
                snapOffset = (0f, -8f);
                break;
            case DockSide.Bottom:
                DockSnapPreview.Width = 220; DockSnapPreview.Height = 46;
                DockSnapPreview.HorizontalAlignment = HorizontalAlignment.Center; DockSnapPreview.VerticalAlignment = VerticalAlignment.Bottom;
                snapOffset = (0f, 8f);
                break;
            case DockSide.Left:
                DockSnapPreview.Width = 46; DockSnapPreview.Height = 220;
                DockSnapPreview.HorizontalAlignment = HorizontalAlignment.Left; DockSnapPreview.VerticalAlignment = VerticalAlignment.Center;
                snapOffset = (-8f, 0f);
                break;
            case DockSide.Right:
                DockSnapPreview.Width = 46; DockSnapPreview.Height = 220;
                DockSnapPreview.HorizontalAlignment = HorizontalAlignment.Right; DockSnapPreview.VerticalAlignment = VerticalAlignment.Center;
                snapOffset = (8f, 0f);
                break;
        }
        if (wasHidden) UiAnimator.ShowOverlay(DockSnapPreview, slideY: snapOffset.sy, slideX: snapOffset.sx);
        else UiAnimator.SpringBack(DockSnapPreview, snapOffset.sx, snapOffset.sy);
    }

    private void OnToolbarDragEnded(PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(PageHost).Position;
        float dx = _toolbarDragDx, dy = _toolbarDragDy;
        _toolbarDragDx = 0f;
        _toolbarDragDy = 0f;
        _lastPreviewDock = (DockSide)255;
        UiAnimator.HideOverlay(DockSnapPreview, slideY: 0f);

        var target = EdgeAhead(pt);
        var (vx, vy) = _toolbarFlick.Velocity(Environment.TickCount64);
        var velocity = new System.Numerics.Vector2((float)vx, (float)vy);
        float damping = velocity.Length() > 300 ? 0.82f : 1f; // it only overshoots when it was thrown
        if (target != Settings.ToolbarDock)
        {
            var from = ToolbarCenter();
            UiAnimator.SetTranslation(EdgeToolbarHost, 0f, 0f);
            ApplyDock(target, animate: true);
            _lastEffectiveDock = target;
            _settings.SaveSoon();
            EdgeToolbarHost.UpdateLayout();
            var to = ToolbarCenter();
            dx += (float)(from.X - to.X);
            dy += (float)(from.Y - to.Y);
        }
        UiAnimator.SpringBack(EdgeToolbarHost, dx, dy, velocity, periodMs: 52, damping);
    }

    private void RebuildToolbar()
    {
        _toolbarControlsBuilt = false;
        ApplyDock(Settings.ToolbarDock); // builds it and makes it fit
        PushTool();
        _settings.SaveSoon();
    }

    private void ShowToolSettings(ToolKind kind, int index, FrameworkElement anchor)
    {
        Flyout flyout;
        switch (kind)
        {
            case ToolKind.Pen:
                if (Settings.ToolbarItems.Contains("pen"))
                {
                    Settings.ActivePen = Math.Clamp(index, 0, Math.Max(0, Settings.Pens.Count - 1));
                    flyout = ToolFlyouts.ForPenPopover(
                        Settings.Pens,
                        Settings.ActivePen,
                        changed: (idx, p) =>
                        {
                            if ((uint)idx >= (uint)Settings.Pens.Count) return;
                            Settings.Pens[idx] = p;
                            Settings.ActivePen = idx;
                            _toolbar.UpdateActivePenVisual(p, idx);
                            _toolbar.SyncPens(Settings.Pens);
                            PushTool();
                            _settings.SaveSoon();
                        },
                        presetSelected: idx =>
                        {
                            Settings.ActivePen = Math.Clamp(idx, 0, Math.Max(0, Settings.Pens.Count - 1));
                            _toolbar.SetActive(ToolKind.Pen, Settings.ActivePen);
                            _toolbar.UpdateActivePenVisual(Settings.ActivePenPreset, Settings.ActivePen);
                            PushTool();
                            _settings.SaveSoon();
                        },
                        addPreset: () =>
                        {
                            if (Settings.Pens.Count < 8)
                            {
                                Settings.Pens.Add(Settings.ActivePenPreset with { });
                                Settings.ActivePen = Settings.Pens.Count - 1;
                                _toolbar.UpdateActivePenVisual(Settings.ActivePenPreset, Settings.ActivePen);
                                _toolbar.SyncPens(Settings.Pens);
                                PushTool();
                                _settings.SaveSoon();
                            }
                            return Settings.ActivePen;
                        },
                        removePreset: idx =>
                        {
                            if (Settings.Pens.Count <= 1 || (uint)idx >= (uint)Settings.Pens.Count) return;
                            Settings.Pens.RemoveAt(idx);
                            Settings.ActivePen = Math.Clamp(Settings.ActivePen, 0, Settings.Pens.Count - 1);
                            _toolbar.UpdateActivePenVisual(Settings.ActivePenPreset, Settings.ActivePen);
                            _toolbar.SyncPens(Settings.Pens);
                            PushTool();
                            _settings.SaveSoon();
                        },
                        darkPages: _darkPages,
                        oledBlack: Settings.OledBlackPages,
                        pickFromPage: () => ArmEyedropper(color =>
                        {
                            int i = Math.Clamp(Settings.ActivePen, 0, Math.Max(0, Settings.Pens.Count - 1));
                            if (Settings.Pens.Count == 0) return;
                            Settings.Pens[i] = Settings.Pens[i] with { Color = color };
                            _toolbar.UpdateActivePenVisual(Settings.Pens[i], i);
                            PushTool();
                            _settings.SaveSoon();
                        }, "Tap any ink or fill to give the pen its color"));
                    if (Settings.ToolbarItems.Contains("pens")) flyout.Closed += (_, _) => RebuildToolbar(); // fits the width again
                }
                else
                {
                    int penIdx = Math.Clamp(index, 0, Math.Max(0, Settings.Pens.Count - 1));
                    flyout = ToolFlyouts.ForPen(Settings.Pens[penIdx], highlighter: false, p =>
                    {
                        if ((uint)penIdx >= (uint)Settings.Pens.Count) return;
                        Settings.Pens[penIdx] = p;
                        _toolbar.SyncPens(Settings.Pens);
                        PushTool();
                        _settings.SaveSoon();
                    }, Settings.Pens.Count > 1 ? () =>
                    {
                        if ((uint)penIdx >= (uint)Settings.Pens.Count || Settings.Pens.Count <= 1) return;
                        Settings.Pens.RemoveAt(penIdx);
                        Settings.ActivePen = Math.Clamp(Settings.ActivePen, 0, Settings.Pens.Count - 1);
                        RebuildToolbar();
                    } : null, darkPages: _darkPages, oledBlack: Settings.OledBlackPages,
                    pickFromPage: () => ArmEyedropper(color =>
                    {
                        if ((uint)penIdx >= (uint)Settings.Pens.Count) return;
                        Settings.Pens[penIdx] = Settings.Pens[penIdx] with { Color = color };
                        RebuildToolbar();
                    }, "Tap any ink or fill to give the pen its color"));
                    flyout.Closed += (_, _) => RebuildToolbar();
                }
                break;
            case ToolKind.Highlighter:
                flyout = ToolFlyouts.ForPen(Settings.Highlighter, highlighter: true, p =>
                {
                    Settings.Highlighter = p;
                    _toolbar.ShowHighlighter(p);
                    PushTool();
                    _settings.SaveSoon();
                }, null, darkPages: _darkPages, oledBlack: Settings.OledBlackPages,
                pickFromPage: () => ArmEyedropper(color =>
                {
                    Settings.Highlighter = Settings.Highlighter with { Color = color };
                    RebuildToolbar();
                }, "Tap any ink or fill to give the highlighter its color"));
                flyout.Closed += (_, _) => RebuildToolbar();
                break;
            case ToolKind.Eraser:
                flyout = ToolFlyouts.ForEraser(Settings.EraserMode, Settings.EraserSize, (mode, size) =>
                {
                    Settings.EraserMode = mode;
                    Settings.EraserSize = size;
                    PushTool();
                    _settings.SaveSoon();
                });
                break;
            case ToolKind.Shapes:
                flyout = ToolFlyouts.ForShapes(Settings.SnapLineAngles, Settings.ShapeSnap, Settings.ShapeSnapHoldMs,
                    (angles, holdInPen, holdMs) =>
                    {
                        Settings.SnapLineAngles = angles;
                        Settings.ShapeSnap = holdInPen;
                        Settings.ShapeSnapHoldMs = holdMs;
                        PushTool();
                        _settings.SaveSoon();
                    },
                    Settings.FillShapes,
                    fill =>
                    {
                        Settings.FillShapes = fill;
                        PushTool();
                        _settings.SaveSoon();
                    },
                    Settings.LineEnds,
                    ends =>
                    {
                        Settings.LineEnds = ends;
                        PushTool();
                        _settings.SaveSoon();
                    });
                break;
            case ToolKind.Fill:
                flyout = ToolFlyouts.ForFill(Settings.FillColor, Settings.FillGapDips,
                    color => ApplyFillColor(color),
                    gap =>
                    {
                        Settings.FillGapDips = gap;
                        PushTool();
                        _settings.SaveSoon();
                    },
                    () =>
                    {
                        ArmEyedropper(ApplyFillColor, "Tap any ink or fill to use its color for filling");
                    });
                break;
            case ToolKind.Note:
                flyout = ToolFlyouts.ForNote(Settings.NoteColor, c =>
                {
                    Settings.NoteColor = _toolbar.NoteColor = c;
                    PushTool();
                    _settings.SaveSoon();
                });
                break;
            case ToolKind.Tape:
                flyout = ToolFlyouts.ForTape(Settings.TapeColor, Settings.TapeWidth, c =>
                {
                    Settings.TapeColor = _toolbar.TapeColor = c;
                    PushTool();
                    _settings.SaveSoon();
                }, w =>
                {
                    Settings.TapeWidth = w;
                    PushTool();
                    _settings.SaveSoon();
                }, lift => Acting?.LiftAllTape(lift));
                break;
            default:
                return;
        }
        _toolFlyout = flyout;
        flyout.ShowAt(anchor);
    }

    private Flyout? _toolFlyout;
    private uint _paperDark = 0xFF1C1C21;
    private Action<uint>? _eyedropperTarget;

    /// <summary>The next tap on the page picks a color (from the ink or fill under it) and hands it to <paramref name="target"/>.</summary>
    private void ArmEyedropper(Action<uint> target, string hint)
    {
        _toolFlyout?.Hide();
        _eyedropperTarget = target;
        EachEngine(e => e.ArmEyedropper(true));
        ShowToast(hint);
    }

    private void OnColorPicked(uint color)
    {
        var target = _eyedropperTarget ?? ApplyFillColor;
        _eyedropperTarget = null;
        EachEngine(e => e.ArmEyedropper(false)); // with two pages open the other one was waiting too
        target(color | 0xFF000000u);
        AdvancedColorPicker.Remember(color);
        ShowToast("Color picked " + Nib.Core.Rendering.ColorUtil.ToHex(color));
    }

    // =====================================================================================
    // Floating Toolbar Dock & Zero-Jitter Drawer Shell
    // =====================================================================================

    private void ApplyDock(DockSide dock, bool animate = false)
    {
        Settings.ToolbarDock = dock;
        var desiredOrientation = dock is DockSide.Top or DockSide.Bottom ? Orientation.Horizontal : Orientation.Vertical;
        bool focusMode = _windows?.IsFullScreen == true;
        _toolbar.Orientation = desiredOrientation;
        var items = ToolbarLayout.Normalize(Settings.ToolbarItems);
        if (!_toolbarControlsBuilt || !_toolbar.Items.SequenceEqual(focusMode ? ToolbarLayout.ForFocus(items) : items) || _lastBuiltToolbarOrientation != desiredOrientation || _lastBuiltFocusToolbar != focusMode || Math.Abs(_toolbar.ButtonSize - PreferredButtonSize()) > 0.5)
            BuildToolbarControls();
        if (!ReferenceEquals(EdgeToolbarHost.Content, _toolbar)) EdgeToolbarHost.Content = _toolbar;
        if (_toolbar.Orientation == Orientation.Horizontal) FitToolbarWidth(ToolbarSpace());
        else FitToolbarHeight(ToolbarVerticalSpace());

        switch (dock)
        {
            case DockSide.Top:
                EdgeToolbarHost.HorizontalAlignment = HorizontalAlignment.Center;
                EdgeToolbarHost.VerticalAlignment = VerticalAlignment.Top;
                PlaceToolbarBelowHeader();
                break;
            case DockSide.Bottom:
                EdgeToolbarHost.HorizontalAlignment = HorizontalAlignment.Center;
                EdgeToolbarHost.VerticalAlignment = VerticalAlignment.Bottom;
                EdgeToolbarHost.Margin = new Thickness(12, 12, 12, 18);
                break;
            case DockSide.Left:
                EdgeToolbarHost.HorizontalAlignment = HorizontalAlignment.Left;
                EdgeToolbarHost.VerticalAlignment = VerticalAlignment.Center;
                EdgeToolbarHost.Margin = new Thickness(12, 12, 12, 12);
                break;
            case DockSide.Right:
                EdgeToolbarHost.HorizontalAlignment = HorizontalAlignment.Right;
                EdgeToolbarHost.VerticalAlignment = VerticalAlignment.Center;
                EdgeToolbarHost.Margin = new Thickness(12, 12, 18, 12);
                break;
        }

        var prevMinimapAlign = MinimapControl.HorizontalAlignment;
        var prevMinimapMargin = MinimapControl.Margin;
        if (dock == DockSide.Right)
        {
            MinimapControl.HorizontalAlignment = HorizontalAlignment.Left;
            MinimapControl.VerticalAlignment = VerticalAlignment.Bottom;
            MinimapControl.Margin = new Thickness(18, 16, 16, 20);
        }
        else if (dock == DockSide.Bottom)
        {
            MinimapControl.HorizontalAlignment = HorizontalAlignment.Right;
            MinimapControl.VerticalAlignment = VerticalAlignment.Bottom;
            MinimapControl.Margin = new Thickness(16, 16, 18, 68);
        }
        else
        {
            MinimapControl.HorizontalAlignment = HorizontalAlignment.Right;
            MinimapControl.VerticalAlignment = VerticalAlignment.Bottom;
            MinimapControl.Margin = new Thickness(16, 16, 18, 20);
        }
        bool minimapMoved = prevMinimapAlign != MinimapControl.HorizontalAlignment || prevMinimapMargin != MinimapControl.Margin;
        if (animate && minimapMoved && MinimapControl.Visibility == Visibility.Visible && !UiAnimator.IsHiding(MinimapControl))
            UiAnimator.RevealPane(MinimapControl, offsetX: 0f, offsetY: 5f, isOverlay: true);

        if (animate)
        {
            (float sx, float sy) = dock switch
            {
                DockSide.Top => (0f, 16f),
                DockSide.Bottom => (0f, -16f),
                DockSide.Left => (16f, 0f),
                _ => (-16f, 0f),
            };
            UiAnimator.SpringBack(EdgeToolbarHost, sx, sy);
        }
    }

    /// <summary>Places the floating navigator's edge shadow on its page-side edge, falling away from the pane.</summary>
    private void UpdateNavEdgeShade(bool dark, bool paneOnRight, double paneWidth)
    {
        NavEdgeShade.Fill = DesignTokens.PaneEdgeShadow(dark, paneOnRight);
        Canvas.SetLeft(NavEdgeShade, paneOnRight ? -NavEdgeShade.Width : paneWidth);
        NavEdgeShade.Height = NavDrawerHost.ActualHeight;
        NavEdgeShadeHost.Visibility = Visibility.Visible;
    }

    private DockSide _lastEffectiveDock = (DockSide)255;
    private bool _focus, _navWantOpen, _focusNavOpen, _drawerWasOpenOverlay, _drawerWasOpenInline;
    private string _pageTitle = "";
    private readonly SolidColorBrush _clearBrush = new(Microsoft.UI.Colors.Transparent);

    private void ApplyResponsiveLayout(bool instantNav = false)
    {
        double w = Root.ActualWidth;
        if (w <= 0) return;
        bool wasFocus = _focus;
        _focus = _windows.IsFullScreen;
        bool focusChanged = wasFocus != _focus;
        if (focusChanged) _focusNavOpen = false;

        var decision = NavigatorLayoutRules.Decide(w, _navWantOpen, Settings.NavigatorPinned, _focus);
        bool swap = Settings.SidebarOnRight;
        NavigatorControl.SetBorderSide(onRight: swap);
        if (LayersOpen) PlaceLayers();

        bool canPin = !_focus && w >= NavigatorLayoutRules.MinWidthForPinned;
        NavigatorControl.SetPinned(decision.Inline, canPin);

        bool open = _focus ? _focusNavOpen : decision.IsOpen;
        if (Math.Abs(NavDrawerHost.Width - decision.Width) > 0.5) NavDrawerHost.Width = decision.Width;

        bool dark = Root.ActualTheme == ElementTheme.Dark;
        bool solidShell = EffectiveBackdrop() == BackdropKind.None;
        if (decision.Inline)
        {
            _drawerWasOpenOverlay = false;
            UiAnimator.Cancel(NavScrim);
            NavScrim.Visibility = Visibility.Collapsed;
            UiAnimator.Cancel(NavDrawerHost);
            PinnedLeftCol.Width = open && !swap ? new GridLength(decision.Width) : new GridLength(0);
            PinnedRightCol.Width = open && swap ? new GridLength(decision.Width) : new GridLength(0);
            Grid.SetColumn(NavDrawerHost, swap ? 2 : 0);
            Grid.SetColumnSpan(NavDrawerHost, 1);
            NavDrawerHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            NavDrawerHost.Background = DesignTokens.NavigatorPane(dark);
            NavEdgeShadeHost.Visibility = Visibility.Collapsed; // pinned: the pane sits beside the page, nothing to lift off
            NavDrawerHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open && !_drawerWasOpenInline)
                UiAnimator.RevealPane(NavDrawerHost, offsetX: swap ? 12f : -12f, offsetY: 0f);
            _drawerWasOpenInline = open;
        }
        else
        {
            _drawerWasOpenInline = false;
            // Overlay mode: pinned columns MUST stay 0 so canvas size NEVER changes and zero jitter occurs
            if (PinnedLeftCol.Width.Value != 0) PinnedLeftCol.Width = new GridLength(0);
            if (PinnedRightCol.Width.Value != 0) PinnedRightCol.Width = new GridLength(0);
            Grid.SetColumn(NavDrawerHost, 0);
            Grid.SetColumnSpan(NavDrawerHost, 3);
            NavDrawerHost.HorizontalAlignment = swap ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            NavDrawerHost.Background = DesignTokens.NavigatorPane(dark);
            UpdateNavEdgeShade(dark, swap, decision.Width);

            float slide = swap ? 24f : -24f;
            if (open)
            {
                if (!_drawerWasOpenOverlay || NavDrawerHost.Visibility != Visibility.Visible || UiAnimator.IsHiding(NavDrawerHost))
                {
                    _drawerWasOpenOverlay = true;
                    UiAnimator.FadeIn(NavScrim, isPane: true, instant: instantNav);
                    UiAnimator.ShowDrawer(NavDrawerHost, slide, instant: instantNav);
                }
            }
            else
            {
                if (_drawerWasOpenOverlay && NavDrawerHost.Visibility == Visibility.Visible)
                {
                    _drawerWasOpenOverlay = false;
                    UiAnimator.FadeOut(NavScrim, isPane: true, instant: instantNav);
                    UiAnimator.HideDrawer(NavDrawerHost, slide, instant: instantNav);
                }
                else if (!UiAnimator.IsHiding(NavDrawerHost))
                {
                    _drawerWasOpenOverlay = false;
                    UiAnimator.Cancel(NavScrim);
                    NavScrim.Visibility = Visibility.Collapsed;
                    UiAnimator.Cancel(NavDrawerHost);
                    NavDrawerHost.Visibility = Visibility.Collapsed;
                }
            }
        }
        NavigatorToggle.IsChecked = open;

        // Top bar visibility & flush edge-to-edge canvas (prevents DXGI SwapChainPanel corner bleed)
        var chromeVis = _focus ? Visibility.Collapsed : Visibility.Visible;
        if (TitleBarBorder.Visibility != chromeVis)
        {
            TitleBarBorder.Visibility = chromeVis;
            if (!_focus && focusChanged) UiAnimator.RevealPane(TitleBarBorder, offsetX: 0f, offsetY: -6f);
        }
        double titleH = _focus ? 0 : 48;
        if (TitleRow.Height.Value != titleH) TitleRow.Height = new GridLength(titleH);

        var tabsVis = !_focus && Settings.ShowSectionTabs ? Visibility.Visible : Visibility.Collapsed;
        if (tabsVis == Visibility.Visible)
        {
            if (TabsControl.Visibility != Visibility.Visible || UiAnimator.IsHiding(TabsControl))
            {
                TabsControl.Visibility = Visibility.Visible;
                UiAnimator.RevealPane(TabsControl, offsetX: 0f, offsetY: -6f);
            }
            TabsControl.Compact = w < 700;
        }
        else if (_focus)
        {
            UiAnimator.Cancel(TabsControl);
            TabsControl.Visibility = Visibility.Collapsed;
        }
        else if (TabsControl.Visibility == Visibility.Visible && !UiAnimator.IsHiding(TabsControl))
        {
            UiAnimator.HideOverlay(TabsControl, slideY: -6f);
        }

        // Responsive top bar stepping: guarantees app controls never collide with window caption buttons
        var topMode = TopBarLayoutRules.Decide(w);
        SummaryColumn.MaxWidth = topMode.MaxSummaryWidth;
        DocumentHeader.MaxWidth = topMode.MaxSummaryWidth;
        BreadcrumbButton.MaxWidth = topMode.MaxSummaryWidth;
        TitleEditFrame.MaxWidth = topMode.MaxSummaryWidth;
        TitleBox.MaxWidth = topMode.MaxSummaryWidth;
        BreadcrumbText.MaxWidth = Math.Max(40, topMode.MaxSummaryWidth - 16);

        QuickSwitchHintBadge.Visibility = topMode.ShowSearchHint ? Visibility.Visible : Visibility.Collapsed;
        QuickSwitchLabel.Visibility = topMode.ShowSearchText ? Visibility.Visible : Visibility.Collapsed;
        TitleDivider.Visibility = topMode.ShowDivider ? Visibility.Visible : Visibility.Collapsed;
        ZoomText.Visibility = topMode.CompactZoom ? Visibility.Collapsed : Visibility.Visible;
        if (topMode.CompactSearch)
        {
            SearchColumn.Width = GridLength.Auto;
            QuickSwitchButton.HorizontalAlignment = HorizontalAlignment.Center;
            QuickSwitchButton.Width = 32;
            QuickSwitchButton.MaxWidth = 32;
            SearchPillSurface.Padding = new Thickness(0);
            SearchPillInnerGrid.ColumnSpacing = 0;
            SearchPillInnerGrid.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            SearchColumn.Width = new GridLength(2, GridUnitType.Star);
            QuickSwitchButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            QuickSwitchButton.Width = double.NaN;
            QuickSwitchButton.MaxWidth = topMode.MaxSearchWidth;
            SearchPillSurface.Padding = new Thickness(10, 0, 7, 0);
            SearchPillInnerGrid.ColumnSpacing = 7;
            SearchPillInnerGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        QueuePassthroughUpdate();

        if (Settings.ToolbarDock != _lastEffectiveDock || focusChanged)
        {
            _lastEffectiveDock = Settings.ToolbarDock;
            ApplyDock(Settings.ToolbarDock, animate: focusChanged);
        }
        else if (_toolbar.Orientation == Orientation.Horizontal)
        {
            double space = ToolbarSpace();
            bool shrink = _toolbarWidth > space && _toolbar.ButtonSize > 28;
            bool grow = _toolbar.ButtonSize < PreferredButtonSize() && _widthAtPreferred <= space;
            if (shrink || grow) ApplyDock(Settings.ToolbarDock);
        }
        else
        {
            double vspace = ToolbarVerticalSpace();
            bool shrink = _toolbarHeight > vspace && _toolbar.ButtonSize > 28;
            bool grow = _toolbar.ButtonSize < PreferredButtonSize() && _heightAtPreferred <= vspace;
            if (shrink || grow) ApplyDock(Settings.ToolbarDock);
        }
    }

    private bool _passthroughQueued;

    private void QueuePassthroughUpdate()
    {
        if (_passthroughQueued) return;
        _passthroughQueued = true;
        OnUi(() =>
        {
            _passthroughQueued = false;
            UpdateTitleBarPassthrough();
        });
    }

    private void UpdateTitleBarPassthrough()
    {
        try
        {
            var src = InputNonClientPointerSource.GetForWindowId(_windows.AppWindow.Id);
            if (_focus || TitleBarBorder.Visibility != Visibility.Visible || Root.XamlRoot is null)
            {
                src.SetRegionRects(NonClientRegionKind.Passthrough, Array.Empty<RectInt32>());
                return;
            }
            double scale = Root.XamlRoot.RasterizationScale;
            int maxRight = (int)Math.Floor(Math.Max(0, TitleBar.ActualWidth - _captionInsetDips) * scale);
            var rects = new List<RectInt32>(4);
            void Add(FrameworkElement el)
            {
                if (el.Visibility != Visibility.Visible || el.ActualWidth <= 0 || el.ActualHeight <= 0) return;
                var pt = el.TransformToVisual(null).TransformPoint(new Point(0, 0));
                int x = (int)Math.Floor(pt.X * scale);
                int y = (int)Math.Floor(pt.Y * scale);
                int r = Math.Min(maxRight, (int)Math.Ceiling((pt.X + el.ActualWidth) * scale));
                int w = r - x;
                int h = (int)Math.Ceiling(el.ActualHeight * scale);
                if (w > 0 && h > 0) rects.Add(new RectInt32(x, y, w, h));
            }
            Add(NavigatorToggle);
            Add(DocumentHeader);
            Add(QuickSwitchButton);
            Add(TitleUtilityBar);
            src.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
        }
        catch (Exception) { /* fallback if non-client source unavailable */ }
    }

    private void ToggleNavigator(bool fromButton = false, bool fromKeyboard = false)
    {
        if (_focus)
        {
            _focusNavOpen = !_focusNavOpen;
            if (_focusNavOpen && NavigatorControl.ActiveView != NavigatorView.Notebooks)
                Run(RefreshQuickListsAsync());
            ApplyResponsiveLayout(instantNav: fromKeyboard);
            return;
        }

        _navWantOpen = !_navWantOpen;
        Settings.NavigatorOpen = _navWantOpen;
        _settings.SaveSoon();
        if (_navWantOpen && NavigatorControl.ActiveView != NavigatorView.Notebooks)
            Run(RefreshQuickListsAsync());
        ApplyResponsiveLayout(instantNav: fromKeyboard);
    }

    private void CloseOverlayNavigator(bool saveState = false, bool fromKeyboard = false)
    {
        if (_focus)
        {
            if (!_focusNavOpen) return;
            _focusNavOpen = false;
            ApplyResponsiveLayout(instantNav: fromKeyboard);
            return;
        }

        bool isOverlay = PinnedLeftCol.Width.Value <= 0 && PinnedRightCol.Width.Value <= 0;
        if (!isOverlay || !_navWantOpen) return;
        _navWantOpen = false;
        if (saveState)
        {
            Settings.NavigatorOpen = false;
            _settings.SaveSoon();
        }
        ApplyResponsiveLayout(instantNav: fromKeyboard);
    }

    private void NavScrim_Tapped(object sender, TappedRoutedEventArgs e) => CloseOverlayNavigator(saveState: true);
    private void NavigatorToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleNavigator(fromButton: true);

    private void BreadcrumbButton_Click(object sender, RoutedEventArgs e) =>
        ToggleNavigator();

    private void QuickSwitchButton_Click(object sender, RoutedEventArgs e) =>
        OpenCommandPalette(PaletteTab.All, fromKeyboard: false);

    private void SettingsButton_Click(object sender, RoutedEventArgs e) =>
        Run(SettingsDialogAsync());

    private void QuickSwitchButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
        _searchHovered = true;
        UpdateSearchPillSurfaceColors();
        UiAnimator.FadeOpacity(SearchPillAccentLine, 0.55f, isMicro: true);
    }

    private void QuickSwitchButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _searchHovered = false;
        UpdateSearchPillSurfaceColors();
        UiAnimator.FadeOpacity(SearchPillAccentLine, 0f, isMicro: true);
    }

    private string ZoomToolTip() =>
        $"Zoom ({_lastZoomPct}%) · {MenuKit.Shortcut("ZoomIn")} / {MenuKit.Shortcut("ZoomOut")} / {MenuKit.Shortcut("Zoom100")}";

    private void ZoomButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _hoveringZoom = true;
        _zoomArmed = false;
        _zoomHideTimer?.Stop();
        ToolTipService.SetToolTip(ZoomButton, ZoomToolTip());
        if (UiAnimator.IsHiding(ZoomButton)) UiAnimator.ShowOverlay(ZoomButton, slideY: -4f, originX: 0.5f, originY: 0f, scaleFromOrigin: true);
    }

    private void ZoomButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoveringZoom = false;
        if (!_zoomMenuOpen && ZoomButton.Visibility == Visibility.Visible && !UiAnimator.IsHiding(ZoomButton))
        {
            _zoomActiveTicks = Stopwatch.GetTimestamp();
            if (!_zoomArmed && _zoomHideTimer is not null)
            {
                _zoomHideTimer.Interval = TimeSpan.FromMilliseconds(2600);
                _zoomArmed = true;
                _zoomHideTimer.Start();
            }
        }
    }

    private void ZoomButton_Click(object sender, RoutedEventArgs e)
    {
        _zoomMenuOpen = true;
        _zoomArmed = false;
        _zoomHideTimer?.Stop();
        var f = new MenuFlyout();
        FillZoom(f);
        f.Closed += (_, _) =>
        {
            _zoomMenuOpen = false;
            if (!_hoveringZoom && ZoomButton.Visibility == Visibility.Visible)
            {
                _zoomActiveTicks = Stopwatch.GetTimestamp();
                if (!_zoomArmed && _zoomHideTimer is not null)
                {
                    _zoomHideTimer.Interval = TimeSpan.FromMilliseconds(2600);
                    _zoomArmed = true;
                    _zoomHideTimer.Start();
                }
            }
        };
        f.ShowAt(ZoomButton);
    }

    private void ViewMenuButton_Click(object sender, RoutedEventArgs e)
    {
        // Grouped like a Windows View menu: what the page looks like, how you look at it, what's on screen, where the
        // chrome sits, then export. It holds check items, so (per MenuKit) no icons: one clean check gutter.
        var m = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };

        var curKind = _currentLayout.Background.Kind;
        var paper = MenuKit.Sub(m, "Page background");
        void BgRadio(string label, BackgroundSpec spec, BackgroundKind kind) =>
            MenuKit.Radio(paper, label, "QuickPageBg", curKind == kind, () => ApplyQuickBackground(spec));
        BgRadio("Blank", BackgroundSpec.Blank, BackgroundKind.Blank);
        BgRadio("Ruled", BackgroundSpec.CollegeRuled, BackgroundKind.Lined);
        BgRadio("Grid", BackgroundSpec.Squares5mm, BackgroundKind.Grid);
        BgRadio("Dot grid", BackgroundSpec.DotGrid5mm, BackgroundKind.Dots);
        BgRadio("Graph paper", BackgroundSpec.Graph1mm, BackgroundKind.Graph);
        BgRadio("Cornell notes", BackgroundSpec.Cornell, BackgroundKind.Cornell);
        MenuKit.Separator(paper);
        MenuKit.Item(paper, "Page setup…", null, () => Run(PageSetupAsync()));

        FillZoom(MenuKit.Sub(m, $"Zoom · {_lastZoomPct}%"));
        MenuKit.Separator(m);

        MenuKit.Toggle(m, "Focus mode", _focus, _ => ToggleFocusMode(), "FullPage");
        MenuKit.Toggle(m, "Page minimap", Settings.ShowMinimap, on =>
        {
            Settings.ShowMinimap = on;
            MinimapControl.SetEnabled(on, preview: true);
            _settings.SaveSoon();
        });
        MenuKit.Toggle(m, "Layers", LayersOpen, _ => ToggleLayers());
        MenuKit.Toggle(m, "Section tabs", Settings.ShowSectionTabs, on =>
        {
            Settings.ShowSectionTabs = on;
            _settings.SaveSoon();
            ApplyResponsiveLayout();
        });
        MenuKit.Separator(m);

        var dock = MenuKit.Sub(m, "Toolbar position");
        foreach (var side in new[] { DockSide.Top, DockSide.Bottom, DockSide.Left, DockSide.Right })
        {
            var s = side;
            MenuKit.Radio(dock, s.ToString(), "ToolbarDock", Settings.ToolbarDock == s,
                () => { ApplyDock(s, animate: true); _lastEffectiveDock = s; _settings.SaveSoon(); });
        }
        MenuKit.Separator(dock);
        MenuKit.Item(dock, "Customize toolbar…", null, () => Run(SettingsDialogAsync("Workspace")));
        MenuKit.Toggle(m, "Navigator on the right", Settings.SidebarOnRight, on =>
        {
            Settings.SidebarOnRight = on;
            _settings.SaveSoon();
            ApplyResponsiveLayout();
        });
        MenuKit.Separator(m);

        FillExport(MenuKit.Sub(m, "Export"));

        m.ShowAt(ViewMenuButton);
    }

    private void ApplyQuickBackground(BackgroundSpec bg)
    {
        var layout = SideActive ? _side!.Layout : _currentLayout;
        var next = layout with { Background = bg with { PaperColor = layout.Background.PaperColor } };
        if (SideActive) _side!.Layout = next; else _currentLayout = next;
        Acting?.SetLayout(next);
    }

    private void UpdateNavText()
    {
        string nb = _notebook?.Name ?? "Notebook";
        BreadcrumbText.Text = _section is null ? nb : $"{nb} › {_section.Name}";
        ApplyDynamicTopBarColors();
        QueuePassthroughUpdate();
    }

    private void UpdateCaptionInset()
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        double rightInset = _windows.AppWindow.TitleBar.RightInset / scale;
        _captionInsetDips = rightInset > 10 ? Math.Ceiling(rightInset) + 4 : 142;
        TitleBarContent.Margin = new Thickness(8, 0, _captionInsetDips, 0);
        QueuePassthroughUpdate();
    }

    /// <summary>
    /// The system backdrop actually used. Aurora paints its own deep backdrop and always sits on Mica Alt (only its faint
    /// tint shows through), so the Window material setting applies to Fluent only and is hidden while Aurora shows.
    /// </summary>
    private BackdropKind EffectiveBackdrop() =>
        _tuning.ForceSolidBackdrop ? BackdropKind.None : GlassStyle ? BackdropKind.MicaAlt : Settings.Backdrop;

    private void ApplyBackdrop()
    {
        try
        {
            SystemBackdrop = EffectiveBackdrop() switch
            {
                BackdropKind.Mica => new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base },
                BackdropKind.MicaAlt => new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
                BackdropKind.Acrylic => new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop(),
                _ => null,
            };
        }
        catch (Exception) { SystemBackdrop = null; }
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = Settings.Theme switch
        {
            ThemeMode.Light => ElementTheme.Light,
            ThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var caption = _windows.AppWindow.TitleBar;
        var fg = dark ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A);
        var clear = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        caption.ButtonBackgroundColor = clear;
        caption.ButtonInactiveBackgroundColor = clear;
        caption.ButtonForegroundColor = fg;
        caption.ButtonHoverForegroundColor = fg;
        caption.ButtonPressedForegroundColor = fg;
        caption.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A);
        caption.ButtonHoverBackgroundColor = dark ? Windows.UI.Color.FromArgb(0x19, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x0F, 0, 0, 0);
        caption.ButtonPressedBackgroundColor = dark ? Windows.UI.Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x09, 0, 0, 0);
        _darkPages = dark && Settings.InvertPagesInDarkTheme;
        var pageTheme = _darkPages ? ElementTheme.Dark : ElementTheme.Light;
        HorizontalCanvasScroll.RequestedTheme = pageTheme;
        VerticalCanvasScroll.RequestedTheme = pageTheme;
        ApplyDynamicTopBarColors();
        EachEngine(x => x.SetDarkMode(_darkPages, Settings.OledBlackPages));
        if (_editor is not null) _editor.DarkPages = _darkPages;
        if (_side is not null) _side.Editor.DarkPages = _darkPages;
        RefreshThumbnailLook();
    }

    private uint _lastBreadcrumbColor;
    private (uint Primary, uint Secondary, bool Dark, bool Glass)? _lastSearchStops;

    /// <summary>The chrome style showing: Glass by default under the Immersive profile (Settings > Performance > Visual style).</summary>
    private bool GlassStyle => VisualStyleRules.Resolve(Settings.Style, Settings.PerformanceProfile) == VisualStyle.Glass;

    /// <summary>What the colors were last made from, until the first frame is shown.</summary>
    private object? _startupLook;
    private bool _firstFrameShown;

    private void ApplyDynamicTopBarColors()
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        if (!_firstFrameShown)
        {
            // The parts of the start (theme, device check, wallpaper, storage) each ask for the colors, usually the same ones again:
            // about 11 ms each time, before the page is there.
            var look = (dark, _darkPages, EffectiveBackdrop(), GlassStyle, UiAnimator.MicroEnabled, _tuning.SolidOverlays, (_wallpaperColors, _section?.Color, _toolbar, _engine,
                TryGetSystemColor(UIColorType.Accent, 0xFF2B6CB0), Settings.AccentSource, Settings.AccentColor));
            if (look.Equals(_startupLook)) return;
            _startupLook = look;
        }
        bool solidShell = EffectiveBackdrop() == BackdropKind.None;
        bool glass = GlassStyle;
        uint sysAccent = TryGetSystemColor(UIColorType.Accent, 0xFF2B6CB0);
        // Settings > Look & layout > Accent color, for every style: the Windows accent (leaning toward the wallpaper, the original
        // look), the wallpaper's own colors, or a custom color taken as picked. Wallpaper falls back to Windows until sampled.
        uint? customAccent = Settings.AccentSource == AccentSource.Custom ? Settings.AccentColor : null;
        var wall = Settings.AccentSource == AccentSource.Wallpaper ? _wallpaperColors : null;
        var fluentTheme = customAccent is { } picked
            ? DynamicThemeMath.ComputeUserAccentTheme(picked, null)
            : wall is { } w
                ? DynamicThemeMath.ComputeUserAccentTheme(w.Primary, w.Primary, w.Secondary)
                : DynamicThemeMath.ComputeUserAccentTheme(sysAccent, _wallpaperColors?.Primary, _wallpaperColors?.Secondary);
        // Aurora follows the same color, with every lightness re-solved for contrast on its darker glass.
        var glassColors = customAccent is { } pickedForGlass
            ? GlassPalette.ForColor(pickedForGlass)
            : GlassPalette.For(fluentTheme.PrimaryLight, fluentTheme.SecondaryLight);
        // Not following Windows: the see-through top bar gets a wash of the chosen color so it blends like the default does.
        DesignTokens.SetCustomAccent(customAccent is not null || wall is not null);
        var userTheme = glass ? glassColors.Theme : fluentTheme;
        DesignTokens.SetStyle(glass, glassColors);
        UiAnimator.HoverLift = glass;
        foreach (var panel in new Control[] { NavigatorControl, PaletteControl, TabsControl })
        {
            if (glass && !dark) panel.Foreground = DesignTokens.GlassInk();
            else panel.ClearValue(Control.ForegroundProperty);
        }
        GlassEffects.Configure(glass, UiAnimator.MicroEnabled);
        DesignTokens.SetMaterial(EffectiveBackdrop(), _tuning.SolidOverlays);
        DesignTokens.ApplyUserTheme(userTheme);
        DesignTokens.ApplyApplicationResources(dark);
        DesignTokens.ApplyDynamicAccentResources(Root, dark);
        DesignTokens.ApplySubtleToggleResources(NavigatorToggle, dark);
        DesignTokens.ApplyGhostButtonResources(BreadcrumbButton, dark);
        DesignTokens.ApplyChromelessButtonResources(QuickSwitchButton);
        DesignTokens.ApplyGhostButtonResources(ZoomButton, dark);
        DesignTokens.ApplyGhostButtonResources(ViewMenuButton, dark);
        DesignTokens.ApplyGhostButtonResources(SettingsButton, dark);

        uint secColor = _section?.Color ?? SectionColors.Palette[0];
        if (secColor != _lastBreadcrumbColor || BreadcrumbDot.Fill is null)
        {
            _lastBreadcrumbColor = secColor;
            BreadcrumbDot.Fill = new SolidColorBrush(Colors2D.From(secColor));
        }

        uint accentArgb = DesignTokens.AccentArgb(dark);
        uint secondaryArgb = DesignTokens.SecondaryAccentArgb(dark);
        var stops = (accentArgb, secondaryArgb, dark, glass);
        if (_lastSearchStops != stops || SearchPillAccentLine.BorderBrush is null)
        {
            _lastSearchStops = stops;
            LinearGradientBrush MakeAccentBrush()
            {
                var b = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
                b.GradientStops.Add(new GradientStop { Color = DesignTokens.AccentColor(dark), Offset = 0.0 });
                b.GradientStops.Add(new GradientStop { Color = DesignTokens.SecondaryAccentColor(dark), Offset = 0.55 });
                b.GradientStops.Add(new GradientStop { Color = DesignTokens.AccentColor(dark), Offset = 1.0 });
                return b;
            }
            SearchPillAccentLine.BorderBrush = MakeAccentBrush();
            SearchPillGlow.BorderBrush = MakeAccentBrush();
        }
        if (SearchPillGlow.Visibility != Visibility.Collapsed) SearchPillGlow.Visibility = Visibility.Collapsed;

        ApplyGlassBackdrop(glass, dark, solidShell);
        if (!glass)
            Root.Background = solidShell
                ? new SolidColorBrush(Colors2D.From(DesignTokens.DeskArgb(dark)))
                : _clearBrush;
        TitleBarBorder.Background = DesignTokens.ShellChrome(dark);
        // Glass floats the chrome on the backdrop with no divider line; Fluent keeps its hairline.
        TitleBarBorder.BorderBrush = glass ? _clearBrush : DesignTokens.SubtleBorder(dark);
        double pillRadius = DesignTokens.PanelRadius(8, 16);
        SearchPillSurface.CornerRadius = SearchPillAccentLine.CornerRadius = QuickSwitchButton.CornerRadius = new CornerRadius(pillRadius);
        NavDrawerHost.Background = DesignTokens.NavigatorPane(dark); // same surface pinned or floating
        if (NavEdgeShadeHost.Visibility == Visibility.Visible) NavEdgeShade.Fill = DesignTokens.PaneEdgeShadow(dark, Settings.SidebarOnRight);
        TabsControl.RefreshTheme(solid: solidShell);

        var hintSample = DesignTokens.CreateKeycap("Ctrl K", dark);
        QuickSwitchHintBadge.Background = hintSample.Background;
        QuickSwitchHintBadge.BorderBrush = hintSample.BorderBrush;

        DockSnapPreview.Background = DesignTokens.AccentSubtleFill(dark);
        DockSnapPreview.BorderBrush = DesignTokens.AccentBrush(dark);
        SelectionBar.Background = DesignTokens.ElevatedSurface(dark, _tuning.SolidOverlays);
        SelectionBar.BorderBrush = DesignTokens.CardBorder(dark);
        SelectionBar.CornerRadius = new CornerRadius(DesignTokens.PanelRadius(10, 18));
        GlassEffects.AttachPanel(SelectionBar, (float)SelectionBar.CornerRadius.TopLeft, sheenRadius: 160f);
        _formatBar?.ApplyTheme(dark, _tuning.SolidOverlays);
        GlassEffects.AttachPanel(NavDrawerHost, 0f);
        if (_selectionBarBuilt)
        {
            var swatchRing = DesignTokens.SwatchRing(dark);
            for (int i = 0; i < SelectionBarItems.Children.Count; i++)
            {
                if (SelectionBarItems.Children[i] is Button sb)
                {
                    DesignTokens.ApplyGhostButtonResources(sb, dark);
                    if (sb.Content is Microsoft.UI.Xaml.Shapes.Ellipse dot) dot.Stroke = swatchRing;
                }
            }
        }
        // Glass toasts are frosted pills; Fluent keeps them opaque.
        Toast.Background = glass ? DesignTokens.FloatingPopover(dark, _tuning.SolidOverlays) : DesignTokens.PopoverSurface(dark, solid: true);
        Toast.BorderBrush = DesignTokens.CardBorder(dark);
        Toast.CornerRadius = new CornerRadius(DesignTokens.PanelRadius(8, 18));
        ToastText.Foreground = DesignTokens.PrimaryText(dark);
        DesignTokens.ApplyGhostButtonResources(ToastAction, dark);
        ToastAction.Foreground = DesignTokens.AccentText(dark);
        if (_titleFocused)
        {
            TitleEditFrame.BorderBrush = DesignTokens.AccentBrush(dark);
            TitleEditFrame.Background = DesignTokens.InputWellFocused(dark); // a theme switch mid-edit must not keep the old well
        }

        _toolbar?.RefreshTheme();
        NavigatorControl.RefreshTheme();
        PaletteControl.RefreshTheme();
        MinimapControl.UpdateTheme(_darkPages);
        _paperDark = userTheme.PaperDark;
        EachEngine(x => x.SetThemeColors(userTheme.DeskLight, userTheme.DeskDark, userTheme.PrimaryLight, userTheme.PrimaryDark, _paperDark));
        ApplySideTheme(dark);
        if (LayersOpen) { PlaceLayers(); RefreshLayers(now: true); }
        RefreshThumbnailLook();

        UpdateSearchPillSurfaceColors();
    }

    private bool _glassBackdropHooked;

    /// <summary>
    /// The Glass backdrop: Root takes the deep 135 degree gradient (slightly see-through over Mica / Acrylic so the Windows
    /// material still tints it, opaque under Solid or with transparency effects off) and the orb layer shows two soft color
    /// orbs. The page canvas keeps its own desk and paper, so reading is unaffected.
    /// </summary>
    private void ApplyGlassBackdrop(bool glass, bool dark, bool solidShell)
    {
        if (!glass)
        {
            if (GlassBackdropLayer.Visibility != Visibility.Collapsed) GlassBackdropLayer.Visibility = Visibility.Collapsed;
            return;
        }
        bool transparency = true;
        try { transparency = _uiSettings.AdvancedEffectsEnabled; } catch (Exception) { }
        Root.Background = DesignTokens.GlassBackdrop(dark, solidShell || !transparency ? (byte)0xFF : (byte)0xE8);
        var g = DesignTokens.GlassColors;
        GlassOrbPurple.Fill = DesignTokens.GlassOrb(dark ? g.OrbSecondaryDark : g.OrbSecondaryLight);
        GlassOrbBlue.Fill = DesignTokens.GlassOrb(dark ? g.OrbAccentDark : g.OrbAccentLight);
        GlassBackdropLayer.Visibility = Visibility.Visible;
        if (!_glassBackdropHooked)
        {
            _glassBackdropHooked = true;
            GlassBackdropLayer.SizeChanged += (_, _) => LayoutGlassOrbs();
        }
        LayoutGlassOrbs();
    }

    /// <summary>
    /// Places the orbs like the spec's radial-gradient(circle at x y, color, transparent 35%): a circle whose radius is 35 %
    /// of the distance to the farthest corner. Purple sits behind the navigator side, blue behind the top bar's right half,
    /// where the chrome actually shows them (the page covers the middle of the window).
    /// </summary>
    private void LayoutGlassOrbs()
    {
        double w = GlassBackdropLayer.ActualWidth, h = GlassBackdropLayer.ActualHeight;
        if (!(w > 0) || !(h > 0)) return;
        void Place(Microsoft.UI.Xaml.Shapes.Rectangle r, double fx, double fy)
        {
            if (r.Fill is not RadialGradientBrush b) return;
            double cx = w * fx, cy = h * fy;
            double far = Math.Sqrt(Math.Pow(Math.Max(cx, w - cx), 2) + Math.Pow(Math.Max(cy, h - cy), 2));
            b.Center = new Point(cx, cy);
            b.GradientOrigin = b.Center;
            b.RadiusX = b.RadiusY = far * 0.35;
        }
        Place(GlassOrbPurple, 0.22, 0.28);
        Place(GlassOrbBlue, 0.78, 0.12);
    }

    private void UpdateSearchPillSurfaceColors()
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var bg = DesignTokens.InputWell(dark, _searchHovered);
        var bd = _searchHovered ? DesignTokens.CardBorder(dark) : DesignTokens.SubtleBorder(dark);

        if (!ReferenceEquals(SearchPillSurface.Background, bg)) SearchPillSurface.Background = bg;
        if (!ReferenceEquals(SearchPillSurface.BorderBrush, bd)) SearchPillSurface.BorderBrush = bd;
    }

    // =====================================================================================
    // Keyboard & Quick-Switch Command Palette
    // =====================================================================================

    private readonly Dictionary<(VirtualKeyModifiers, VirtualKey), string> _toolKeys = new();

    private void RegisterAccelerators()
    {
        MenuKit.ShortcutLookup = a => KeyMap.GestureFor(a, Settings.KeyMap); // menus show the live bindings
        _toolKeys.Clear();
        foreach (var (action, mods, key) in KeyMap.Resolve(Settings.KeyMap))
        {
            if (KeyMap.IsToolKey(action)) { _toolKeys[(mods, key)] = action; continue; } // plain letters: see OnRootPreviewKeyDown
            var acc = new KeyboardAccelerator { Key = key, Modifiers = mods };
            string a = action;
            bool pageOnly = KeyMap.PageOnly.Contains(action);
            acc.Invoked += (_, args) =>
            {
                // Copy, paste, undo, Delete… belong to a text box while one has the keyboard (page title, navigator filter).
                if (pageOnly && FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or RichEditBox) return;
                args.Handled = true;
                RunAction(a);
            };
            Root.KeyboardAccelerators.Add(acc);
            _accelerators.Add((action, acc));
        }
        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, args) =>
        {
            if (_eyedropperTarget is not null) { _eyedropperTarget = null; EachEngine(e => e.ArmEyedropper(false)); } // "pick a color" called off
            if (ActingEditor is { IsEditing: true }) return;
            if (PaletteControl.IsOpen) { PaletteControl.Close(); args.Handled = true; return; }
            bool overlayOpen = PinnedLeftCol.Width.Value <= 0 && PinnedRightCol.Width.Value <= 0 && NavDrawerHost.Visibility == Visibility.Visible && !UiAnimator.IsHiding(NavDrawerHost);
            if (overlayOpen || _focusNavOpen) { CloseOverlayNavigator(saveState: true, fromKeyboard: true); args.Handled = true; return; }
            if (_focus) { ToggleFocusMode(); args.Handled = true; }
        };
        Root.KeyboardAccelerators.Add(esc);
        _accelerators.Add(("Escape", esc));
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        UpdateShortcutHints();
    }

    /// <summary>Every place outside the menus that names a shortcut shows the one that works now.</summary>
    private void UpdateShortcutHints()
    {
        ToolTipService.SetToolTip(NavigatorToggle, MenuKit.WithShortcut("Show or hide navigator", "ToggleSidebar"));
        ToolTipService.SetToolTip(QuickSwitchButton, MenuKit.WithShortcut("Search notes, tags, recent, starred & commands", "QuickSwitch"));
        ToolTipService.SetToolTip(ZoomButton, ZoomToolTip());
        QuickSwitchHintText.Text = (MenuKit.Shortcut("QuickSwitch") ?? "").Replace('+', ' ');
        NavigatorControl.RefreshShortcuts();
        if (_selectionBarBuilt)
        {
            _selectionBarBuilt = false; // built again, with new tooltips, at the next selection
            SelectionBarItems.Children.Clear();
        }
    }

    private void SetPageShortcutsEnabled(bool enabled)
    {
        foreach (var (action, acc) in _accelerators)
            if (KeyMap.PageOnly.Contains(action)) acc.IsEnabled = enabled;
    }

    private void RunAction(string action)
    {
        var e = Acting;
        switch (action)
        {
            case "NewPage": Run(NewPageAsync(0)); break;
            case "NewSubpage": Run(NewPageAsync(1)); break;
            case "NewSection": Run(NewSectionAsync()); break;
            case "Undo": e?.Undo(); break;
            case "Redo": e?.Redo(); break;
            case "NextPage": OpenAdjacentPage(+1); break;
            case "PreviousPage": OpenAdjacentPage(-1); break;
            case "DemotePage": if (CurrentPageInfo() is { } d) Run(PageCommandAsync(d, "demote")); break;
            case "PromotePage": if (CurrentPageInfo() is { } p) Run(PageCommandAsync(p, "promote")); break;
            case "ZoomIn": e?.ZoomBy(1.25f); break;
            case "ZoomOut": e?.ZoomBy(0.8f); break;
            case "Zoom100": e?.ZoomPreset(ZoomPreset.Actual); break;
            case "FullPage": ToggleFocusMode(); break;
            case "Copy": e?.CopySelection(CopyTextToClipboard); break;
            case "Cut": e?.CutSelection(CopyTextToClipboard); break;
            case "Paste": Run(PasteAsync()); break;
            case "Delete": e?.DeleteSelection(); break;
            case "SelectAll": SelectTool(ToolKind.Lasso); e?.SelectAll(); break;
            case "Duplicate": e?.DuplicateSelection(); break;
            case "BringToFront": e?.RestackSelection(front: true); break;
            case "SendToBack": e?.RestackSelection(front: false); break;
            case "Layers": ToggleLayers(); break;
            case "NewLayer": Run(AddLayerAsync()); break;
            case "InsertPicture": Run(InsertPictureAsync()); break;
            case "NewFromTemplate": Run(NewPageFromTemplateAsync()); break;
            case "DeletePage": if (CurrentPageInfo() is { } gone) Run(PageCommandAsync(gone, "delete")); break;
            case "Settings": Run(SettingsDialogAsync()); break;
            case "ToolPen": SelectTool(ToolKind.Pen); break;
            case "ToolHighlighter": SelectTool(ToolKind.Highlighter); break;
            case "ToolEraser": SelectTool(ToolKind.Eraser); break;
            case "ToolLasso": SelectTool(ToolKind.Lasso); break;
            case "ToolText": SelectTool(ToolKind.Text); break;
            case "ToolShapes": SelectTool(ToolKind.Shapes); break;
            case "ToolFill": SelectTool(ToolKind.Fill); break;
            case "ToolNote": SelectTool(ToolKind.Note); break;
            case "ToolTape": SelectTool(ToolKind.Tape); break;
            case "ToolRuler": ToggleRuler(); break;
            case "ToolInsertSpace": SelectTool(ToolKind.InsertSpace); break;
            case "ExportPdf": Run(ExportPageAsync()); break;
            case "QuickSwitch": OpenCommandPalette(PaletteTab.All, fromKeyboard: true); break;
            case "ToggleSidebar": ToggleNavigator(fromKeyboard: true); break;
            case "DebugOverlay":
                _debug.Toggle();
                Settings.DebugOverlay = _debug.IsVisible;
                break;
            default:
                if (action.StartsWith("Tag", StringComparison.Ordinal) && int.TryParse(action.AsSpan(3), out int n)) ApplyTagShortcut(n);
                break;
        }
    }

    private void OpenCommandPalette(PaletteTab tab, bool fromKeyboard = false) => Run(OpenCommandPaletteAsync(tab, fromKeyboard));

    private async Task OpenCommandPaletteAsync(PaletteTab tab, bool fromKeyboard = false)
    {
        if (_storage is null) return;
        var (pages, tags) = await _storage.Read(s => (s.ListAllPagesWithContext(), s.TagSummary()));
        var cmds = new PaletteCommand[]
        {
            new("new-page", "New page", "Create a page in the current section", "\uE710", MenuKit.Shortcut("NewPage")),
            new("new-template", "New page from a template", "To-do list, week plan, music and your own", "\uE7C3"),
            new("new-section", "New section", "Create a section in the current notebook", "\uE8F1", MenuKit.Shortcut("NewSection")),
            new("new-notebook", "New notebook", "Create a new notebook", "\uE82D"),
            new("toggle-nav", "Toggle navigator", "Show or hide the notebook tree", "\uE700", MenuKit.Shortcut("ToggleSidebar")),
            new("bg-blank", "Background: Blank paper", "Switch page background to blank", "\uE8A9"),
            new("bg-ruled", "Background: Ruled lines", "Switch page background to college ruled", "\uE8A9"),
            new("bg-grid", "Background: Squares grid", "Switch page background to 5 mm grid", "\uE8A9"),
            new("bg-dots", "Background: Dot grid", "Switch page background to 5 mm dot grid", "\uE8A9"),
            new("focus", _focus ? "Exit focus mode" : "Focus mode", "Distraction-free canvas with mini-toolbar", "\uE740", MenuKit.Shortcut("FullPage")),
            new("toggle-minimap", Settings.ShowMinimap ? "Hide page minimap" : "Show page minimap", "Corner overview for zoomed/large pages", "\uE707"),
            new("toggle-tabs", Settings.ShowSectionTabs ? "Hide section tabs bar" : "Show section tabs bar", "Optional horizontal section strip", "\uE7C3"),
            new("dock-top", "Move toolbar to Top", "Horizontal floating dock at top", "\uE74A"),
            new("dock-bottom", "Move toolbar to Bottom", "Horizontal floating dock at bottom", "\uE74B"),
            new("dock-left", "Move toolbar to Left (right-handed)", "Vertical floating dock on left", "\uE76B"),
            new("dock-right", "Move toolbar to Right (left-handed)", "Vertical floating dock on right", "\uE76C"),
            new("export-page", "Export current page", "Export to PDF / PNG / SVG", "\uEA90", MenuKit.Shortcut("ExportPdf")),
            new("side-by-side", SideOpen ? "Close the page at the side" : "Two pages side by side", "Read or copy from one page while writing on another", "\uE89F"),
            new("layers", "Layers", "Hide, lock and order the layers of this page", "\uE81E"),
            new("page-setup", "Page setup…", "Configure paper size, mode & colors", "\uE7C3"),
            new("recycle-bin", "Recycle bin", "Restore deleted pages, sections and notebooks", "\uE74D"),
            new("settings", "Open Settings", "Preferences, pen presets & shortcuts", "\uE713"),
        };
        PaletteControl.Open(tab, pages, tags, _tags, cmds, fromKeyboard);
    }

    private void ExecutePaletteCommand(string id)
    {
        switch (id)
        {
            case "new-page": Run(NewPageAsync(0)); break;
            case "side-by-side": ToggleSide(); break;
            case "layers": ToggleLayers(); break;
            case "new-template": Run(NewPageFromTemplateAsync()); break;
            case "new-section": Run(NewSectionAsync()); break;
            case "new-notebook": Run(NewNotebookAsync()); break;
            case "toggle-nav": ToggleNavigator(); break;
            case "bg-blank": ApplyQuickBackground(BackgroundSpec.Blank); break;
            case "bg-ruled": ApplyQuickBackground(BackgroundSpec.CollegeRuled); break;
            case "bg-grid": ApplyQuickBackground(BackgroundSpec.Squares5mm); break;
            case "bg-dots": ApplyQuickBackground(BackgroundSpec.DotGrid5mm); break;
            case "focus": ToggleFocusMode(); break;
            case "toggle-minimap":
                Settings.ShowMinimap = !Settings.ShowMinimap;
                MinimapControl.SetEnabled(Settings.ShowMinimap, preview: true);
                _settings.SaveSoon();
                break;
            case "toggle-tabs":
                Settings.ShowSectionTabs = !Settings.ShowSectionTabs;
                _settings.SaveSoon();
                ApplyResponsiveLayout();
                break;
            case "dock-top": ApplyDock(DockSide.Top, animate: true); _lastEffectiveDock = DockSide.Top; _settings.SaveSoon(); break;
            case "dock-bottom": ApplyDock(DockSide.Bottom, animate: true); _lastEffectiveDock = DockSide.Bottom; _settings.SaveSoon(); break;
            case "dock-left": ApplyDock(DockSide.Left, animate: true); _lastEffectiveDock = DockSide.Left; _settings.SaveSoon(); break;
            case "dock-right": ApplyDock(DockSide.Right, animate: true); _lastEffectiveDock = DockSide.Right; _settings.SaveSoon(); break;
            case "export-page": Run(ExportPageAsync()); break;
            case "page-setup": Run(PageSetupAsync()); break;
            case "recycle-bin": Run(RecycleBinAsync()); break;
            case "settings": Run(SettingsDialogAsync()); break;
        }
    }

    private void ApplyTagShortcut(int shortcut)
    {
        var def = _tags.Values.FirstOrDefault(t => t.Shortcut == shortcut);
        if (def is null) return;
        if (ActingEditor is { IsEditing: true }) ActingEditor.ToggleTag(def.Id);
        else Acting?.TagAtCursor(def.Id);
    }

    private static void CopyTextToClipboard(string text)
    {
        var data = new DataPackage();
        // The marker tells a later paste that the newest thing copied is Nib's own ink, notes or pictures.
        data.SetData(SelectionFormat, "1");
        if (text.Length > 0) data.SetText(text);
        Clipboard.SetContent(data);
    }

    private void ToggleFocusMode()
    {
        _windows.ToggleFullScreen();
        ApplyResponsiveLayout();
    }

    // =====================================================================================
    // IInkEngineHost
    // =====================================================================================

    public void OnUndoStateChanged(bool canUndo, bool canRedo)
    {
        _mainUndo = (canUndo, canRedo);
        if (SideActive) return;
        _toolbar.SetUndoState(canUndo, canRedo);
        RefreshLayers();
    }

    private double _lastSelLeft = double.NaN, _lastSelTop = double.NaN;
    private bool _selectionBelow;

    public void OnSelectionChanged(Rect? bounds)
    {
        if (!SideActive) ShowSelectionBar(bounds);
    }

    /// <summary>Would a bar placed there lie under the floating toolbar?</summary>
    private bool UnderToolbar(double x, double y, double w, double h)
    {
        if (EdgeToolbarHost.Visibility != Visibility.Visible || EdgeToolbarHost.ActualWidth <= 0) return false;
        var p = EdgeToolbarHost.TransformToVisual(PageHost).TransformPoint(new Point(0, 0));
        return x < p.X + EdgeToolbarHost.ActualWidth && x + w > p.X && y < p.Y + EdgeToolbarHost.ActualHeight + 4 && y + h + 4 > p.Y;
    }

    /// <summary>The bar of the selection on the page being worked on; <paramref name="bounds"/> are in the page area.</summary>
    private void ShowSelectionBar(Rect? bounds)
    {
        if (bounds is not { } r)
        {
            UiAnimator.HideOverlay(SelectionBar, slideY: _selectionBelow ? -5f : 5f, originX: 0.5f, originY: _selectionBelow ? 0f : 1f, scaleFromOrigin: true);
            return;
        }
        bool wasHidden = SelectionBar.Visibility != Visibility.Visible || UiAnimator.IsHiding(SelectionBar);
        bool rebuilt = BuildSelectionBar();
        if (SelectionBar.Visibility != Visibility.Visible)
        {
            UiAnimator.SetOpacity(SelectionBar, 0f);
            SelectionBar.Visibility = Visibility.Visible;
        }
        if (rebuilt || (SelectionBar.ActualWidth <= 0 && SelectionBar.DesiredSize.Width <= 0))
            SelectionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double barW = !rebuilt && SelectionBar.ActualWidth > 0 ? SelectionBar.ActualWidth : (SelectionBar.DesiredSize.Width > 0 ? SelectionBar.DesiredSize.Width : 280);
        double barH = SelectionBar.ActualHeight > 0 ? SelectionBar.ActualHeight : (SelectionBar.DesiredSize.Height > 0 ? SelectionBar.DesiredSize.Height : 40);
        bool belowSelection = false;
        double left = Math.Clamp(r.X + r.Width / 2 - barW / 2, 8, Math.Max(8, PageHost.ActualWidth - barW - 8));
        double top = r.Y - barH - 40;
        if (top < 8 || UnderToolbar(left, top, barW, barH)) { top = r.Y + r.Height + 16; belowSelection = true; }
        // A selection that reaches behind the toolbar: next to the toolbar, on the side with the room.
        if (belowSelection && UnderToolbar(left, top, barW, barH))
        {
            var bar = EdgeToolbarHost.TransformToVisual(PageHost).TransformPoint(new Point(0, 0));
            double after = bar.Y + EdgeToolbarHost.ActualHeight + 8;
            top = after + barH + 8 <= PageHost.ActualHeight ? after : bar.Y - barH - 8;
        }
        _selectionBelow = belowSelection;
        double clampedTop = Math.Clamp(top, 8, Math.Max(8, PageHost.ActualHeight - barH - 8));
        if (double.IsNaN(_lastSelLeft) || Math.Abs(left - _lastSelLeft) >= 0.25 || Math.Abs(clampedTop - _lastSelTop) >= 0.25)
        {
            _lastSelLeft = left;
            _lastSelTop = clampedTop;
            _selectionBarTranslate.X = left;
            _selectionBarTranslate.Y = clampedTop;
        }
        if (wasHidden) UiAnimator.ShowOverlay(SelectionBar, slideY: belowSelection ? -6f : 6f, originX: 0.5f, originY: belowSelection ? 0f : 1f, scaleFromOrigin: true);
    }

    private bool _selectionBarBuilt;

    private (bool Ink, bool Notes, bool Picture, bool Crop, uint Paper, bool Edit, uint Tape, bool Lifted) _selectionBarFor;

    /// <summary>Builds the bar when the kind of selection changed. True when it did, so its size has to be measured again.</summary>
    private bool BuildSelectionBar()
    {
        var info = Acting?.SelectionInfo ?? SelectionInfo.None;
        var wanted = (info.Strokes > 0, info.Notes > 0, info.SinglePicture != 0, info.Cropping, info.NoteColor, info.EditableText != 0, info.TapeColor, info.TapeLifted);
        if (_selectionBarBuilt && wanted == _selectionBarFor) return false;
        _selectionBarBuilt = true;
        _selectionBarFor = wanted;
        SelectionBarItems.Children.Clear();
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        if (info.Cropping)
        {
            AddBarButton("\uE711", "Cancel crop (Esc)", () => Acting?.EndCrop(keep: false));
            AddBarButton("\uE73E", "Crop (Enter)", () => Acting?.EndCrop(keep: true));
            return true;
        }
        if (info.Strokes > 0)
        {
            AddInkColors(dark);
            AddBarDivider();
        }
        if (info.Notes > 0) SelectionBarItems.Children.Add(BuildNoteColorButton(info.NoteColor, dark));
        if (info.EditableText != 0) AddBarButton("\uE70F", "Edit text (Enter, or tap it again)", () => Acting?.EditSelectedText());
        if (info.Tapes > 0)
        {
            SelectionBarItems.Children.Add(BuildTapeColorButton(info.TapeColor, dark));
            AddBarButton("\uE890", info.TapeLifted ? "Cover again" : "Peek under the tape", () => Acting?.PeekTape());
        }
        if (info.SinglePicture != 0) AddBarButton("\uE7A8", "Crop", () => Acting?.BeginCrop());
        if (info.Notes > 0 || info.SinglePicture != 0 || info.Tapes > 0 || info.EditableText != 0) AddBarDivider();
        AddBarButton("\uE8C8", MenuKit.WithShortcut("Copy", "Copy"), () => Acting?.CopySelection(CopyTextToClipboard));
        AddBarButton("\uE8C6", MenuKit.WithShortcut("Cut", "Cut"), () => Acting?.CutSelection(CopyTextToClipboard));
        var more = AddBarButton("\uE712", "More", () => { });
        more.Click += (_, _) =>
        {
            var menu = new MenuFlyout();
            FillArrangeMenu(menu);
            menu.ShowAt(more);
        };
        AddBarDivider();
        AddBarButton("\uE74D", MenuKit.WithShortcut("Delete", "Delete"), () => Acting?.DeleteSelection(), tintArgb: 0xFFE04848);
        return true;
    }

    private void AddInkColors(bool dark)
    {
        var ring = DesignTokens.SwatchRing(dark);
        foreach (uint c in ToolFlyouts.PenColors.Take(6))
        {
            var b = new Button
            {
                Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14),
                Background = _clearBrush, BorderThickness = new Thickness(0),
                Content = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 18, Height = 18,
                    Fill = new SolidColorBrush(Colors2D.From(c)),
                    Stroke = ring, StrokeThickness = 1,
                },
            };
            DesignTokens.ApplyGhostButtonResources(b, dark);
            string hexName = "Recolor " + Nib.Core.Rendering.ColorUtil.ToHex(c);
            ToolTipService.SetToolTip(b, hexName);
            AutomationProperties_SetName(b, hexName);
            uint color = c;
            UiAnimator.AttachPressFeedback(b, 0.92f);
            b.Click += (_, _) => Acting?.RecolorSelection(color);
            SelectionBarItems.Children.Add(b);
        }
        SelectionBarItems.Children.Add(BuildSelectionColorButton(dark));
    }

    /// <summary>Selection bar "More colors": recent colors, eyedropper and full picker. The choice applies once, as one undo step.</summary>
    private Button BuildSelectionColorButton(bool dark)
    {
        var b = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14),
            Background = _clearBrush, BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = ((char)0xE790).ToString(), FontSize = 14 },
        };
        DesignTokens.ApplyGhostButtonResources(b, dark);
        ToolTipService.SetToolTip(b, "More colors");
        AutomationProperties_SetName(b, "More colors");
        UiAnimator.AttachPressFeedback(b, 0.92f);
        b.Click += (_, _) =>
        {
            uint? chosen = null;
            var flyout = new Flyout();
            var root = new StackPanel { Spacing = 10, Width = 300 };
            DesignTokens.ApplyDynamicAccentResources(root);
            root.Children.Add(AdvancedColorPicker.Create(Settings.RecentColors.Count > 0 ? Settings.RecentColors[0] : ToolFlyouts.PenColors[2],
                c => chosen = c,
                () => ArmEyedropper(c => Acting?.RecolorSelection(c), "Tap any ink or fill to recolor the selection with its color"),
                out _, expanded: true));
            var apply = new Button { Content = "Recolor selection", HorizontalAlignment = HorizontalAlignment.Right, CornerRadius = new CornerRadius(6) };
            apply.Click += (_, _) => flyout.Hide();
            root.Children.Add(apply);
            root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
            flyout.Content = root;
            flyout.Closed += (_, _) =>
            {
                if (chosen is { } c)
                {
                    Acting?.RecolorSelection(c);
                    AdvancedColorPicker.Remember(c);
                }
            };
            _toolFlyout = flyout;
            flyout.ShowAt(b);
        };
        return b;
    }

    private void AddBarDivider() => SelectionBarItems.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
    {
        Width = 1, Height = 16, Margin = new Thickness(4, 0, 4, 0),
        Fill = Toolbar.Divider(), VerticalAlignment = VerticalAlignment.Center,
    });

    private Button AddBarButton(string glyph, string name, Action a, uint? tintArgb = null)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 14 };
        if (tintArgb is { } tint) icon.Foreground = new SolidColorBrush(Colors2D.From(tint));
        var b = new Button { Content = icon, Width = 32, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = _clearBrush };
        DesignTokens.ApplyGhostButtonResources(b, Root.ActualTheme == ElementTheme.Dark);
        ToolTipService.SetToolTip(b, name);
        AutomationProperties_SetName(b, name);
        UiAnimator.AttachPressFeedback(b, 0.92f);
        b.Click += (_, _) => a();
        SelectionBarItems.Children.Add(b);
        return b;
    }

    private static void AutomationProperties_SetName(DependencyObject o, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(o, name);

    public void OnTextEditRequested(TextContainer container, ViewState view, bool isNew, int caretParagraph)
    {
        if (_editor is null) return;
        SetPageShortcutsEnabled(false);
        _editor.Begin(container, view, caretParagraph);
    }

    public void OnTextCommitRequested() => _editor?.Commit();

    public void OnTextEditEnded() => _editor?.Close();

    public void OnLayoutChanged(PageLayout layout) => _currentLayout = layout;

    private int _lastZoomPct = 100, _lastMinimapZoomPct = -1;
    private long _lastScrollPageId;

    private void SyncZoomIndicator(float zoom, bool allowShow)
    {
        int pct = Math.Clamp((int)MathF.Round(zoom * 100f), 1, 9999);
        if (pct == _lastZoomPct) return;
        _lastZoomPct = pct;
        string label = $"{pct}%";
        ZoomText.Text = label;
        bool lenChanged = label.Length != _lastZoomLabelLen;
        _lastZoomLabelLen = label.Length;
        if (_hoveringZoom)
            ToolTipService.SetToolTip(ZoomButton, ZoomToolTip());

        if (!allowShow || Stopwatch.GetTimestamp() < _zoomSuppressUntilTicks) return;
        if (ZoomButton.Visibility != Visibility.Visible || UiAnimator.IsHiding(ZoomButton))
        {
            UiAnimator.ShowOverlay(ZoomButton, slideY: -4f, originX: 0.5f, originY: 0f, scaleFromOrigin: true);
            QueuePassthroughUpdate();
        }
        else if (lenChanged)
        {
            QueuePassthroughUpdate();
        }
        _zoomActiveTicks = Stopwatch.GetTimestamp();
        if (!_zoomArmed && _zoomHideTimer is not null)
        {
            _zoomHideTimer.Interval = TimeSpan.FromMilliseconds(2600);
            _zoomArmed = true;
            _zoomHideTimer.Start();
        }
    }

    public void OnViewChanged(ViewState view)
    {
        _editor?.UpdateView(view);
        SyncZoomIndicator(view.Zoom, allowShow: true);
    }

    public void OnContextMenuRequested(Point position, bool hasSelection, bool canPaste) => ShowPageMenu(position, hasSelection, canPaste);

    private void ShowPageMenu(Point position, bool hasSelection, bool canPaste)
    {
        // Windows' standard clipboard order (Cut, Copy, Paste) with shortcuts; Delete, the destructive one, ends its group.
        var menu = new MenuFlyout();
        if (hasSelection)
        {
            MenuKit.Item(menu, "Cut", "\uE8C6", () => Acting?.CutSelection(CopyTextToClipboard), "Cut");
            MenuKit.Item(menu, "Copy", "\uE8C8", () => Acting?.CopySelection(CopyTextToClipboard), "Copy");
        }
        MenuKit.Item(menu, "Paste", "\uE77F", () => Run(PasteAsync()), "Paste", enabled: canPaste || ClipboardHasSomething());
        if (hasSelection) MenuKit.Item(menu, "Delete", "\uE74D", () => Acting?.DeleteSelection(), "Delete");
        MenuKit.Separator(menu);
        FillContextMenu(menu, hasSelection);
        MenuKit.Item(menu, "Type text here", "\uE8D2", () => SelectTool(ToolKind.Text));
        MenuKit.Item(menu, "Insert space", "\uE75B", () => SelectTool(ToolKind.InsertSpace));
        menu.ShowAt(ActingPanel, position);
    }

    private void SelectTool(ToolKind kind)
    {
        _toolbar.SetActive(kind, Settings.ActivePen);
        PushTool();
    }

    /// <summary>New fill bucket color (from the Fill popover or the eyedropper): the toolbar drop and the next fill use it.</summary>
    private void ApplyFillColor(uint color)
    {
        Settings.FillColor = color | 0xFF000000u;
        _toolbar.FillColor = Settings.FillColor;
        PushTool();
        _settings.SaveSoon();
    }

    public void OnPageShown(long pageId, string title, PageLayout layout)
    {
        if (!SideActive) RefreshLayers(now: true);
        _currentLayout = layout;
        _zoomSuppressUntilTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
        _lastHScrollVal = double.NaN;
        _lastVScrollVal = double.NaN;
        MinimapControl.HideNow();
        if (!_hoveringZoom && !_zoomMenuOpen && ZoomButton.Visibility == Visibility.Visible)
        {
            _hoveringZoom = false;
            _zoomArmed = false;
            _zoomHideTimer?.Stop();
            UiAnimator.Cancel(ZoomButton);
            ZoomButton.Visibility = Visibility.Collapsed;
            QueuePassthroughUpdate();
        }
        // The title box already shows this page's title (OpenPage): a title being typed before the page arrived stays.
        if (pageId != _titlePageId || !TitleHasPendingEdit) ShowTitle(pageId, title);
        NavigatorControl.SetActive(_notebook?.Id ?? 0, _section?.Id ?? 0, pageId);
        if (SideActive) return;
        UiAnimator.Cancel(SelectionBar);
        SelectionBar.Visibility = Visibility.Collapsed;
    }

    public void OnStatus(string message) => ShowToast(message);

    // ---- hover-only canvas scrollbars, minimap & keyboard panning ----

    private bool _updatingScrollbars, _draggingHScroll, _draggingVScroll;
    private bool _hoveringHScroll, _hoveringVScroll;
    private bool? _lastHScrollMarginReserved, _lastVScrollMarginReserved;
    private static readonly Thickness s_zeroThickness = new(0), s_hScrollMargin = new(0, 0, 14, 0), s_vScrollMargin = new(0, 0, 0, 14);
    private double _lastHScrollVal = double.NaN, _lastVScrollVal = double.NaN;

    public void OnScrollStateChanged(ScrollState scroll)
    {
        _updatingScrollbars = true;
        try
        {
            ApplyAxis(HorizontalCanvasScroll, scroll.Horizontal, _draggingHScroll);
            ApplyAxis(VerticalCanvasScroll, scroll.Vertical, _draggingVScroll);
            if (_lastHScrollMarginReserved != scroll.Vertical.Visible)
            {
                _lastHScrollMarginReserved = scroll.Vertical.Visible;
                HorizontalCanvasScroll.Margin = scroll.Vertical.Visible ? s_hScrollMargin : s_zeroThickness;
            }
            if (_lastVScrollMarginReserved != scroll.Horizontal.Visible)
            {
                _lastVScrollMarginReserved = scroll.Horizontal.Visible;
                VerticalCanvasScroll.Margin = scroll.Horizontal.Visible ? s_vScrollMargin : s_zeroThickness;
            }

            int zoomPct = Math.Clamp((int)MathF.Round(scroll.Zoom * 100f), 1, 9999);
            if (scroll.PageId != 0 && scroll.PageId != _lastScrollPageId)
            {
                _lastScrollPageId = scroll.PageId;
                _lastHScrollVal = scroll.Horizontal.Visible ? scroll.Horizontal.Value : double.NaN;
                _lastVScrollVal = scroll.Vertical.Visible ? scroll.Vertical.Value : double.NaN;
                _lastMinimapZoomPct = zoomPct;
                SyncZoomIndicator(scroll.Zoom, allowShow: false);
                MinimapControl.Update(scroll, zoomPct, reveal: false);
                MinimapControl.HideNow();
                return;
            }

            SyncZoomIndicator(scroll.Zoom, allowShow: true);

            bool hMoved = false;
            if (!scroll.Horizontal.Visible)
            {
                _hoveringHScroll = false;
                _draggingHScroll = false;
                _lastHScrollVal = double.NaN;
                _hScrollArmed = false;
                _hScrollTimer?.Stop();
                UiAnimator.SetOpacity(HorizontalCanvasScroll, 0f);
            }
            else if (Math.Abs(scroll.Horizontal.Value - _lastHScrollVal) > 0.5)
            {
                if (!double.IsNaN(_lastHScrollVal))
                {
                    hMoved = true;
                    UiAnimator.FadeOpacity(HorizontalCanvasScroll, 1f);
                    _hScrollActiveTicks = Stopwatch.GetTimestamp();
                    if (!_hScrollArmed && _hScrollTimer is not null)
                    {
                        _hScrollTimer.Interval = TimeSpan.FromMilliseconds(1200);
                        _hScrollArmed = true;
                        _hScrollTimer.Start();
                    }
                }
                _lastHScrollVal = scroll.Horizontal.Value;
            }

            bool vMoved = false;
            if (!scroll.Vertical.Visible)
            {
                _hoveringVScroll = false;
                _draggingVScroll = false;
                _lastVScrollVal = double.NaN;
                _vScrollArmed = false;
                _vScrollTimer?.Stop();
                UiAnimator.SetOpacity(VerticalCanvasScroll, 0f);
            }
            else if (Math.Abs(scroll.Vertical.Value - _lastVScrollVal) > 0.5)
            {
                if (!double.IsNaN(_lastVScrollVal))
                {
                    vMoved = true;
                    UiAnimator.FadeOpacity(VerticalCanvasScroll, 1f);
                    _vScrollActiveTicks = Stopwatch.GetTimestamp();
                    if (!_vScrollArmed && _vScrollTimer is not null)
                    {
                        _vScrollTimer.Interval = TimeSpan.FromMilliseconds(1200);
                        _vScrollArmed = true;
                        _vScrollTimer.Start();
                    }
                }
                _lastVScrollVal = scroll.Vertical.Value;
            }

            bool zoomChanged = _lastMinimapZoomPct > 0
                && zoomPct != _lastMinimapZoomPct
                && Stopwatch.GetTimestamp() >= _zoomSuppressUntilTicks;
            _lastMinimapZoomPct = zoomPct;

            MinimapControl.Update(scroll, zoomPct, reveal: hMoved || vMoved || zoomChanged);
        }
        finally { _updatingScrollbars = false; }
    }

    private void CanvasScroll_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        if (ReferenceEquals(sender, HorizontalCanvasScroll))
        {
            _hoveringHScroll = true;
            _hScrollArmed = false;
            _hScrollTimer?.Stop();
            UiAnimator.FadeOpacity(HorizontalCanvasScroll, 1f);
        }
        else if (ReferenceEquals(sender, VerticalCanvasScroll))
        {
            _hoveringVScroll = true;
            _vScrollArmed = false;
            _vScrollTimer?.Stop();
            UiAnimator.FadeOpacity(VerticalCanvasScroll, 1f);
        }
    }

    private void CanvasScroll_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, HorizontalCanvasScroll))
        {
            _hoveringHScroll = false;
            if (!_draggingHScroll) UiAnimator.FadeOpacity(HorizontalCanvasScroll, 0f);
        }
        else if (ReferenceEquals(sender, VerticalCanvasScroll))
        {
            _hoveringVScroll = false;
            if (!_draggingVScroll) UiAnimator.FadeOpacity(VerticalCanvasScroll, 0f);
        }
    }

    private static void ApplyAxis(ScrollBar bar, ScrollAxisState s, bool dragging)
    {
        var vis = s.Visible ? Visibility.Visible : Visibility.Collapsed;
        if (bar.Visibility != vis)
        {
            if (vis == Visibility.Visible) UiAnimator.SetOpacity(bar, 0f);
            bar.Visibility = vis;
        }
        if (!s.Visible) return;
        if (!dragging)
        {
            double vp = Math.Max(1.0, s.ViewportSize);
            double lc = Math.Max(60.0, vp * 0.8);
            double sc = Math.Max(24.0, vp * 0.12);
            double val = Math.Clamp(s.Value, s.Minimum, s.Maximum);
            if (Math.Abs(bar.Minimum - s.Minimum) > 0.01) bar.Minimum = s.Minimum;
            if (Math.Abs(bar.Maximum - s.Maximum) > 0.01) bar.Maximum = s.Maximum;
            if (Math.Abs(bar.ViewportSize - vp) > 0.01) bar.ViewportSize = vp;
            if (Math.Abs(bar.LargeChange - lc) > 0.01) bar.LargeChange = lc;
            if (Math.Abs(bar.SmallChange - sc) > 0.01) bar.SmallChange = sc;
            if (Math.Abs(bar.Value - val) > 0.01) bar.Value = val;
        }
    }

    private void CanvasScroll_Scroll(object sender, ScrollEventArgs e)
    {
        if (_updatingScrollbars || _engine is null) return;
        bool horizontal = ReferenceEquals(sender, HorizontalCanvasScroll);
        if (!horizontal && !ReferenceEquals(sender, VerticalCanvasScroll)) return;
        var bar = (ScrollBar)sender;
        var type = e.ScrollEventType;
        bool dragging = type == ScrollEventType.ThumbTrack;
        bool wasDragging = horizontal ? _draggingHScroll : _draggingVScroll;
        if (horizontal) _draggingHScroll = dragging; else _draggingVScroll = dragging;
        UiAnimator.FadeOpacity(bar, 1f);
        if (!dragging)
        {
            if (horizontal)
            {
                _hScrollActiveTicks = Stopwatch.GetTimestamp();
                if (!_hScrollArmed && _hScrollTimer is not null) { _hScrollTimer.Interval = TimeSpan.FromMilliseconds(1200); _hScrollArmed = true; _hScrollTimer.Start(); }
            }
            else
            {
                _vScrollActiveTicks = Stopwatch.GetTimestamp();
                if (!_vScrollArmed && _vScrollTimer is not null) { _vScrollTimer.Interval = TimeSpan.FromMilliseconds(1200); _vScrollArmed = true; _vScrollTimer.Start(); }
            }
        }

        // EndScroll repeats the bar's current value. After an arrow/track click that value is wherever the glide is mid-flight,
        // so applying it would stop the page short: only the EndScroll that ends a thumb drag carries a real position.
        if (type == ScrollEventType.EndScroll && !wasDragging) return;

        // Arrow buttons and track clicks are discrete jumps (up to a screen away): glide there, chaining repeated clicks.
        double step = type switch
        {
            ScrollEventType.SmallIncrement => bar.SmallChange,
            ScrollEventType.SmallDecrement => -bar.SmallChange,
            ScrollEventType.LargeIncrement => bar.LargeChange,
            ScrollEventType.LargeDecrement => -bar.LargeChange,
            _ => 0,
        };
        if (step != 0)
        {
            if (horizontal) _engine.ScrollByPage((float)step, 0f);
            else _engine.ScrollByPage(0f, (float)step);
            return;
        }

        // The thumb tracks the pointer 1:1; Home/End on the focused bar glide.
        bool glide = type is ScrollEventType.First or ScrollEventType.Last;
        if (horizontal) _engine.ScrollToPageX((float)e.NewValue, dragging, glide);
        else _engine.ScrollToPageY((float)e.NewValue, dragging, glide);
    }

    private bool CanCanvasConsumeKey(bool isSpace)
    {
        if (ActingEditor is { IsEditing: true } || PaletteControl.IsOpen) return false;
        if (Root.XamlRoot is null || VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Count > 0) return false;
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        if (focused is TextBox or RichEditBox or PasswordBox or NumberBox or ComboBox or Slider or ListViewBase or ListViewItem or ToggleSwitch)
            return false;
        if (isSpace && focused is ButtonBase) return false;
        return true;
    }

    private static bool AnyModifierHeld() => HeldModifiers() != VirtualKeyModifiers.None;

    private static VirtualKeyModifiers HeldModifiers()
    {
        static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        return (Down(VirtualKey.Control) ? VirtualKeyModifiers.Control : 0) | (Down(VirtualKey.Menu) ? VirtualKeyModifiers.Menu : 0)
            | (Down(VirtualKey.Shift) ? VirtualKeyModifiers.Shift : 0) | (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows) ? VirtualKeyModifiers.Windows : 0);
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Acting is null) return;
        if (e.Key == VirtualKey.Space)
        {
            if (CanCanvasConsumeKey(isSpace: true))
            {
                Acting.SetPanModifier(true);
                e.Handled = true;
            }
            return;
        }
        if (!CanCanvasConsumeKey(isSpace: false)) return;

        if (!AnyModifierHeld())
        {
            switch (e.Key)
            {
                case VirtualKey.Number1 or VirtualKey.NumberPad1: SelectTool(ToolKind.Pen); e.Handled = true; return;
                case VirtualKey.Number2 or VirtualKey.NumberPad2: SelectTool(ToolKind.Highlighter); e.Handled = true; return;
                case VirtualKey.Number3 or VirtualKey.NumberPad3: SelectTool(ToolKind.Eraser); e.Handled = true; return;
                case VirtualKey.Number4 or VirtualKey.NumberPad4: SelectTool(ToolKind.Lasso); e.Handled = true; return;
                case VirtualKey.Number5 or VirtualKey.NumberPad5: SelectTool(ToolKind.Text); e.Handled = true; return;
                case VirtualKey.Number6 or VirtualKey.NumberPad6: SelectTool(ToolKind.Shapes); e.Handled = true; return;
                case VirtualKey.Number7 or VirtualKey.NumberPad7: SelectTool(ToolKind.Fill); e.Handled = true; return;
                case VirtualKey.Number8 or VirtualKey.NumberPad8: SelectTool(ToolKind.Note); e.Handled = true; return;
                case VirtualKey.Number9 or VirtualKey.NumberPad9: ToggleRuler(); e.Handled = true; return;
                case VirtualKey.Enter when Acting.SelectionInfo.Cropping: Acting.EndCrop(keep: true); e.Handled = true; return;
                case VirtualKey.Escape when Acting.SelectionInfo.Cropping: Acting.EndCrop(keep: false); e.Handled = true; return;
                case VirtualKey.Escape when !Acting.SelectionInfo.IsEmpty: Acting.Deselect(); e.Handled = true; return;
                case VirtualKey.Back when !Acting.SelectionInfo.IsEmpty: Acting.DeleteSelection(); e.Handled = true; return;
                case VirtualKey.Enter or VirtualKey.F2 when Acting.SelectionInfo.EditableText != 0: Acting.EditSelectedText(); e.Handled = true; return;
            }
        }
        if (_toolKeys.TryGetValue((HeldModifiers(), e.Key), out var tool)) { RunAction(tool); e.Handled = true; return; }
        if (!Acting.SelectionInfo.IsEmpty && !Acting.SelectionInfo.Cropping && e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
        {
            float by = HeldModifiers() == VirtualKeyModifiers.Shift ? 20f : 2f;
            var (dx, dy) = e.Key switch { VirtualKey.Left => (-by, 0f), VirtualKey.Right => (by, 0f), VirtualKey.Up => (0f, -by), _ => (0f, by) };
            Acting.NudgeSelection(dx, dy);
            e.Handled = true;
            return;
        }

        const float step = 96f;
        switch (e.Key)
        {
            case VirtualKey.Left: Acting.ScrollBy(step, 0); e.Handled = true; break;
            case VirtualKey.Right: Acting.ScrollBy(-step, 0); e.Handled = true; break;
            case VirtualKey.Up: Acting.ScrollBy(0, step); e.Handled = true; break;
            case VirtualKey.Down: Acting.ScrollBy(0, -step); e.Handled = true; break;
        }
    }

    private void OnRootPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space) EachEngine(x => x.SetPanModifier(false));
    }

    private bool _toastPaused;

    private void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        var act = _toastAct;
        _toastAct = null;
        HideToast();
        act?.Invoke();
    }

    private void HideToast()
    {
        _toastTimer?.Stop();
        UiAnimator.HideOverlay(Toast, slideY: 8f, originX: 0.5f, originY: 1f, scaleFromOrigin: true);
    }

    // The mouse over a message with a button holds it there.
    private void Toast_PointerEntered(object sender, PointerRoutedEventArgs e) => _toastTimer?.Stop();

    private void Toast_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (Toast.Visibility == Visibility.Visible && !UiAnimator.IsHiding(Toast)) _toastTimer?.Start();
    }

    /// <summary>
    /// A toast never expires while Nib is in the background (Sonner's rule: a message nobody saw wasn't delivered). It holds
    /// while the window is inactive and gets a fresh read window once the user comes back.
    /// </summary>
    private void OnActivatedPauseToast(object sender, WindowActivatedEventArgs e)
    {
        if (_toastTimer is null) return;
        bool toastUp = Toast.Visibility == Visibility.Visible && !UiAnimator.IsHiding(Toast);
        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (toastUp && _toastTimer.IsRunning) { _toastTimer.Stop(); _toastPaused = true; }
        }
        else if (_toastPaused)
        {
            _toastPaused = false;
            if (toastUp) _toastTimer.Start();
        }
    }

    /// <summary>Read time for a toast: ~1 s to notice plus ~40 ms per character (≈25 chars/s), clamped to 1.6–5 s.</summary>
    private static int ToastReadMs(string message) => Math.Clamp(1000 + 40 * (message?.Length ?? 0), 1600, 5000);

    private void ShowToast(string message, int milliseconds = 0) => ShowToast(message, milliseconds, null, null);

    private Action? _toastAct;

    /// <summary>A message with something to do about it, such as Undo.</summary>
    private void ShowToast(string message, int milliseconds, string? action, Action? act)
    {
        if (milliseconds <= 0) milliseconds = ToastReadMs(message);
        _toastPaused = false;
        ToastText.Text = message;
        _toastAct = act;
        ToastAction.Content = action;
        ToastAction.Visibility = act is null ? Visibility.Collapsed : Visibility.Visible;
        Toast.IsHitTestVisible = act is not null; // only then it is in the way of the page
        if (Toast.Visibility == Visibility.Visible && !UiAnimator.IsHiding(Toast))
            UiAnimator.PulseSelect(Toast, pressScale: 0.97f);
        else
            UiAnimator.ShowOverlay(Toast, slideY: 10f, originX: 0.5f, originY: 1f, scaleFromOrigin: true);
        _toastTimer?.Stop();
        if (_toastTimer is not null) _toastTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _toastTimer?.Start();
    }

    // =====================================================================================
    // Background operations and shutdown
    // =====================================================================================

    private void Run(Task operation) => _ = ObserveAsync(operation);

    private void Run(Func<Task> operation)
    {
        Task t;
        try { t = operation(); }
        catch (Exception e) { t = Task.FromException(e); }
        Run(t);
    }

    private async Task ObserveAsync(Task operation)
    {
        try { await operation; }
        catch (Exception e)
        {
            CrashLog.Write(e);
            ShowToast("That didn't work: " + e.Message, 5000);
        }
    }

    internal void BringToFront()
    {
        if (_windows.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } op) op.Restore();
        Activate();
        Platform.SingleInstance.Foreground(_windows.Hwnd);
    }

    private void OnSessionEnding()
    {
        try
        {
            CommitText();
            _windows.SavePlacement();
            _settings.SaveNow();
            EachEngine(x => x.FlushAndWait(TimeSpan.FromSeconds(3)));
        }
        catch (Exception e) { CrashLog.Write(e); }
    }

    // =====================================================================================
    // Inline-editable Page Title
    // =====================================================================================

    private bool _titleFocused;

    private void TitleEditFrame_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_titleFocused || e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        // Same hover language as the search pill beside it: card hairline + the shared hover wash.
        TitleEditFrame.BorderBrush = DesignTokens.CardBorder(dark);
        TitleEditFrame.Background = DesignTokens.HoverFill(dark);
        UiAnimator.FadeOpacity(TitleEditCue, 0.65f, isMicro: true);
    }

    private void TitleEditFrame_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_titleFocused) return;
        TitleEditFrame.BorderBrush = _clearBrush;
        TitleEditFrame.Background = _clearBrush;
        UiAnimator.FadeOpacity(TitleEditCue, 0f, isMicro: true);
    }

    private void TitleBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _titleFocused = true;
        _titleAtFocus = _pageTitle;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        TitleEditFrame.BorderBrush = DesignTokens.AccentBrush(dark);
        TitleEditFrame.Background = DesignTokens.InputWellFocused(dark);
        UiAnimator.FadeOpacity(TitleEditCue, 0f, isMicro: true);
        TitleBox.SelectAll();
    }

    private void TitleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _titleFocused = false;
        TitleEditFrame.BorderBrush = _clearBrush;
        TitleEditFrame.Background = _clearBrush;
        UiAnimator.FadeOpacity(TitleEditCue, 0f, isMicro: true);
        CommitTitle();
    }

    private void TitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitTitle();
            if (!InkPanel.Focus(FocusState.Programmatic))
                SettingsButton.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            // Back to the title from before this edit: the pause timer may have saved part of it already.
            TitleBox.Text = _titleAtFocus;
            CommitTitle();
            if (!InkPanel.Focus(FocusState.Programmatic))
                SettingsButton.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Raised later than the assignment, so compare instead of relying on a flag around it.
        _titleTimer?.Stop();
        if (TitleHasPendingEdit) _titleTimer?.Start();
    }

    /// <summary>The page the title box belongs to. Not always <c>_pageId</c>, which moves on before the next page is open.</summary>
    private long _titlePageId;
    private string _titleAtFocus = "";

    private bool TitleHasPendingEdit => _titlePageId != 0 && TitleBox.Text.Trim() != _pageTitle.Trim();

    /// <summary>Shows a page's stored title in the title box, the window title and the toolbar.</summary>
    private void ShowTitle(long pageId, string title)
    {
        _titleTimer?.Stop();
        _titlePageId = pageId;
        _pageTitle = _titleAtFocus = title;
        if (TitleBox.Text != title) TitleBox.Text = title;
        ApplyTitleText(title);
    }

    private void ApplyTitleText(string title)
    {
        _toolbar.NavLabel = string.IsNullOrWhiteSpace(title) ? "Untitled page" : title;
        Title = string.IsNullOrWhiteSpace(title) ? "Nib" : $"{title} – Nib";
    }

    /// <summary>Stores the title being edited, for the page it was typed on.</summary>
    private void CommitTitle()
    {
        _titleTimer?.Stop();
        if (!TitleHasPendingEdit) return;
        string title = TitleBox.Text.Trim();
        _pageTitle = title;
        ApplyTitleText(title);
        NavigatorControl.UpdatePageTitle(_titlePageId, title);
        StoreTitle(_titlePageId, title);
    }

    /// <summary>
    /// Writes a title to the database at once, so that a reload of the navigator right after it never reads the old one, and
    /// hands it to the page in memory (also when that page is only cached).
    /// </summary>
    private void StoreTitle(long pageId, string title)
    {
        _storage?.Write(s => s.RenamePage(pageId, title));
        EachEngine(x => x.SetTitle(pageId, title));
        _side?.TitleChanged(pageId, title);
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].Id == pageId) { _pages[i] = _pages[i] with { Title = title }; break; }
        }
    }
}
