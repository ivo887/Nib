using System;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.App.Platform;
using Nib.App.Services;
using Nib.App.Text;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Model;
using Nib.Storage;
using Windows.Foundation;

namespace Nib.App.Shell;

/// <summary>
/// The second of two pages side by side: a strip to drag, a header with the page's name, and a page surface with an ink engine
/// of its own. The window decides which page it shows and which of the two pages the tools, menus and keys work on. UI thread only.
/// </summary>
internal sealed partial class SidePane : Grid, IInkEngineHost
{
    public const double HeaderHeight = 40, DividerWidth = 12;

    private readonly CanvasSurfaceHost _surface = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Canvas _overlay = new();
    private readonly Grid _body = new(), _header = new();
    private readonly CanvasSurfaceHost _divider = new() { Width = DividerWidth };
    private readonly Border _grip = new() { Width = 4, Height = 36, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _mark = new() { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
    private readonly Button _titleButton, _swap, _close;
    private readonly TextBlock _title = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollBar _across = Bar(Orientation.Horizontal), _down = Bar(Orientation.Vertical);
    private readonly TaskCompletionSource _ready = new();
    private bool _updatingBars, _started;

    public SidePane(DispatcherQueue ui, StorageService storage, ImageStore pictures, ToolState tool)
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        SetRowSpan(_divider, 2);
        _divider.BorderThickness = new Thickness(1, 0, 1, 0);
        _divider.Children.Add(new Border { Width = 36, Height = 112, Margin = new Thickness(-12, 0, -12, 0), VerticalAlignment = VerticalAlignment.Center, Background = _surface.Background }); // finger-sized
        _divider.Children.Add(_grip);
        Canvas.SetZIndex(_divider, 1);
        _divider.ApplyCursor(CanvasCursorKind.Resize);
        ToolTipService.SetToolTip(_divider, "Drag to resize. Double-click for equal widths");
        AutomationProperties.SetName(_divider, "Resize the two pages");
        Children.Add(_divider);

        var face = new Grid { ColumnSpacing = 8 };
        face.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        face.Children.Add(_title);
        var more = new FontIcon { Glyph = "\uE70D", FontSize = 9, Opacity = 0.62 };
        SetColumn(more, 1);
        face.Children.Add(more);
        _titleButton = new Button { Content = face, Height = 32, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Background = _surface.Background, BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(_titleButton, "Show another page here");
        UiAnimator.AttachPressFeedback(_titleButton);
        _titleButton.Click += (_, _) => PickPage?.Invoke(_titleButton);
        _swap = IconButton("\uE8AB", "Swap the two pages", () => Swap?.Invoke());
        _close = IconButton("\uE711", "Close this page", () => CloseAsked?.Invoke());
        _header.Padding = new Thickness(4, 0, 6, 0);
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.Children.Add(_titleButton);
        SetColumn(_swap, 1);
        _header.Children.Add(_swap);
        SetColumn(_close, 2);
        _header.Children.Add(_close);
        SetColumnSpan(_mark, 3);
        _mark.Margin = new Thickness(-4, 0, -6, 0);
        _header.Children.Add(_mark);
        SetColumn(_header, 1);
        Children.Add(_header);

        Panel = new CanvasSwapChainPanel();
        AutomationProperties.SetName(Panel, "Page at the side");
        _surface.Children.Add(Panel);
        _body.Children.Add(_surface);
        _body.Children.Add(_overlay);
        _body.Children.Add(_across);
        _body.Children.Add(_down);
        SetColumn(_body, 1);
        SetRow(_body, 1);
        Children.Add(_body);

        Engine = new InkEngine(Panel, ui, this, storage, tool, pictures);
        Engine.CursorKindChanged = kind => Platform.UiTimers.Post(ui, () => _surface.ApplyCursor(kind));
        Editor = new TextEditorOverlay(_overlay, Engine, ui);
        Panel.Loaded += (_, _) => Start();
        Panel.SizeChanged += (_, _) => Resize();
        Panel.CompositionScaleChanged += (_, _) => Resize();
        Touchpad = new TouchpadSurface(_surface, Panel, Engine, ui);
        WireMouse();
        WireDivider();
        WireBar(_across, horizontal: true);
        WireBar(_down, horizontal: false);
    }

    public CanvasSwapChainPanel Panel { get; }
    public InkEngine Engine { get; }
    public TextEditorOverlay Editor { get; }
    public TouchpadSurface Touchpad { get; }
    public PageLayout Layout { get; set; } = new();
    /// <summary>The page to show here, 0 for none.</summary>
    public long PageId { get; set; }
    /// <summary>The page the engine has in hand. It lags behind <see cref="PageId"/> while pages change hands.</summary>
    public long Held { get; set; }
    public bool Open { get; set; }
    public (bool Undo, bool Redo) History { get; private set; }
    /// <summary>Set up and able to show a page.</summary>
    public Task Ready => _ready.Task;

    // What the window does with it.
    public Action<FrameworkElement>? PickPage { get; set; }
    public Action? Swap { get; set; }
    public Action? CloseAsked { get; set; }
    public Action? HistoryChanged { get; set; }
    public Action<Rect?>? Selected { get; set; }
    public Action<Point, bool, bool>? MenuAsked { get; set; }
    public Action<string>? Status { get; set; }
    public Action? EditStarted { get; set; }
    public Action<float>? Zoomed { get; set; }
    /// <summary>The strip was dragged: the new width of this pane, strip included, or 0 to close it.</summary>
    public Action<double>? Dragged { get; set; }
    public Action? EvenOut { get; set; }

    private void Start()
    {
        if (_started) return;
        _started = true;
        Engine.Start((float)Math.Max(8, Panel.ActualWidth), (float)Math.Max(8, Panel.ActualHeight), Panel.CompositionScaleX);
        _ready.TrySetResult();
    }

    private void Resize()
    {
        if (!_started || Panel.ActualWidth <= 0 || Panel.ActualHeight <= 0) return;
        Engine.Resize((float)Panel.ActualWidth, (float)Panel.ActualHeight, Panel.CompositionScaleX);
    }

    /// <summary>Where the page surface starts, in <paramref name="area"/>.</summary>
    public Point Origin(UIElement area) => _body.TransformToVisual(area).TransformPoint(new Point(0, 0));

    public bool Covers(DragEventArgs e)
    {
        var p = e.GetPosition(this);
        return Open && p.X >= 0 && p.X <= ActualWidth;
    }

    public void ShowTitle(string title)
    {
        _title.Text = string.IsNullOrWhiteSpace(title) ? "Untitled page" : title;
        AutomationProperties.SetName(_titleButton, "Page at the side: " + _title.Text);
    }

    public void TitleChanged(long pageId, string title)
    {
        if (pageId == PageId) ShowTitle(title);
    }

    /// <summary>The line under the header says that the tools, menus and keys work on this page.</summary>
    public void ShowActive(bool active)
    {
        _mark.Opacity = active ? 1 : 0;
        _title.Opacity = active ? 1 : 0.72;
    }

    public void ApplyTheme(bool dark)
    {
        _header.Background = _divider.Background = DesignTokens.SettingsCardBackground(dark);
        _divider.BorderBrush = DesignTokens.SubtleBorder(dark);
        _grip.Background = DesignTokens.PrimaryText(dark);
        _grip.Opacity = 0.32;
        _mark.Background = DesignTokens.AccentBrush(dark);
        foreach (var b in new[] { _titleButton, _swap, _close })
        {
            DesignTokens.ApplyGhostButtonResources(b, dark);
            b.Foreground = DesignTokens.PrimaryText(dark);
        }
        _title.Foreground = DesignTokens.PrimaryText(dark);
    }

    private static Button IconButton(string glyph, string name, Action act)
    {
        var b = new Button { Width = 36, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), Content = new FontIcon { Glyph = glyph, FontSize = 13 }, VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(b, name);
        AutomationProperties.SetName(b, name);
        UiAnimator.AttachPressFeedback(b, 0.94f);
        b.Click += (_, _) => act();
        return b;
    }

    // ---- the strip between the pages ----

    private uint? _dragPointer;
    private double _grab;

    private void WireDivider()
    {
        _divider.PointerEntered += (_, _) => { if (_dragPointer is null) _grip.Opacity = 0.6; };
        _divider.PointerExited += (_, _) => { if (_dragPointer is null) _grip.Opacity = 0.32; };
        _divider.PointerPressed += (_, e) =>
        {
            if (_dragPointer is not null || !_divider.CapturePointer(e.Pointer)) return; // a second finger is ignored
            _dragPointer = e.Pointer.PointerId;
            _grab = e.GetCurrentPoint(_divider).Position.X;
            _grip.Opacity = 0.9;
            e.Handled = true;
        };
        _divider.PointerMoved += (_, e) =>
        {
            if (_dragPointer != e.Pointer.PointerId) return;
            e.Handled = true;
            double width = WidthAt(e);
            Opacity = width < SplitMath.MinPane / 2 ? 0.45 : 1; // let go here and the page closes
            Dragged?.Invoke(Math.Max(width, 1));
        };
        _divider.PointerReleased += (_, e) =>
        {
            if (_dragPointer != e.Pointer.PointerId) return;
            e.Handled = true;
            bool close = WidthAt(e) < SplitMath.MinPane / 2;
            EndDrag();
            _divider.ReleasePointerCapture(e.Pointer);
            if (close) Dragged?.Invoke(0);
        };
        _divider.PointerCaptureLost += (_, e) => { if (_dragPointer == e.Pointer.PointerId) EndDrag(); };
        _divider.DoubleTapped += (_, e) => { e.Handled = true; EvenOut?.Invoke(); };
        _divider.IsTabStop = _divider.UseSystemFocusVisuals = true;
        _divider.KeyDown += (_, e) =>
        {
            if (e.Key is not (Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)) return;
            e.Handled = true;
            Dragged?.Invoke(Math.Max(SplitMath.MinPane, ActualWidth + (e.Key == Windows.System.VirtualKey.Left ? 40 : -40)));
        };
    }

    private void EndDrag()
    {
        _dragPointer = null;
        _grip.Opacity = 0.32;
        Opacity = 1;
    }

    private double WidthAt(PointerRoutedEventArgs e) =>
        Parent is FrameworkElement area ? area.ActualWidth - (e.GetCurrentPoint(area).Position.X - _grab) : ActualWidth;

    // ---- the mouse, forwarded like the main page's (pen and touch go straight to the engine, or by way of Touchpad) ----

    private void WireMouse()
    {
        bool captured = false;
        InputPoint At(PointerRoutedEventArgs e) => InputPoint.Copy(e.GetCurrentPoint(Panel));
        InputPoint[] All(PointerRoutedEventArgs e)
        {
            var list = e.GetIntermediatePoints(Panel);
            var points = new InputPoint[list.Count];
            for (int i = 0; i < points.Length; i++) points[i] = InputPoint.Copy(list[i]);
            return points;
        }
        _surface.PointerPressed += (_, e) =>
        {
            if (Touchpad.Pressed(e)) return;
            e.Handled = true;
            captured = _surface.CapturePointer(e.Pointer);
            Engine.MousePressed(At(e));
        };
        _surface.PointerMoved += (_, e) =>
        {
            var points = e.Pointer.IsInContact ? All(e) : Array.Empty<InputPoint>();
            if (Touchpad.Moved(e, points)) return;
            e.Handled = true;
            Touchpad.MouseSeen();
            Engine.MouseMoved(At(e), points);
        };
        _surface.PointerReleased += (_, e) =>
        {
            var points = All(e);
            if (Touchpad.Released(e, points)) return;
            e.Handled = true;
            var pt = At(e);
            if (captured)
            {
                captured = false; // a release, not a lost capture
                _surface.ReleasePointerCapture(e.Pointer);
            }
            Engine.MouseReleased(pt, points);
        };
        _surface.PointerEntered += (_, e) => Engine.MouseEntered(At(e));
        _surface.PointerExited += (_, e) => Engine.MouseExited(At(e));
        void Lost(object _, PointerRoutedEventArgs e)
        {
            if (!captured) return;
            captured = false;
            Engine.MouseCaptureLost(e.Pointer.PointerId);
        }
        _surface.PointerCaptureLost += (s, e) => { if (!Touchpad.CaptureLost(e)) Lost(s, e); };
        _surface.PointerCanceled += (s, e) => { if (!Touchpad.Canceled(e)) Lost(s, e); };
        _surface.PointerWheelChanged += (_, e) => { e.Handled = true; Touchpad.MouseSeen(); Engine.MouseWheel(At(e), e.KeyModifiers); };
    }

    // ---- scrollbars, seen while the mouse is over them ----

    private static ScrollBar Bar(Orientation o) => new()
    {
        Orientation = o, IndicatorMode = ScrollingIndicatorMode.MouseIndicator, Visibility = Visibility.Collapsed, Opacity = 0,
        HorizontalAlignment = o == Orientation.Horizontal ? HorizontalAlignment.Stretch : HorizontalAlignment.Right,
        VerticalAlignment = o == Orientation.Horizontal ? VerticalAlignment.Bottom : VerticalAlignment.Stretch,
        Margin = o == Orientation.Horizontal ? new Thickness(0, 0, 14, 0) : new Thickness(0, 0, 0, 14),
    };

    private void WireBar(ScrollBar bar, bool horizontal)
    {
        AutomationProperties.SetName(bar, horizontal ? "Horizontal scroll, page at the side" : "Vertical scroll, page at the side");
        bool tracking = false;
        bar.PointerEntered += (_, _) => bar.Opacity = 1;
        bar.PointerExited += (_, _) => { if (!tracking) bar.Opacity = 0; };
        bar.Scroll += (_, e) =>
        {
            if (_updatingBars) return;
            bool was = tracking;
            tracking = e.ScrollEventType == ScrollEventType.ThumbTrack;
            if (e.ScrollEventType == ScrollEventType.EndScroll && !was) return; // repeats where an arrow click's glide is right now
            double step = e.ScrollEventType switch
            {
                ScrollEventType.SmallIncrement => bar.SmallChange,
                ScrollEventType.SmallDecrement => -bar.SmallChange,
                ScrollEventType.LargeIncrement => bar.LargeChange,
                ScrollEventType.LargeDecrement => -bar.LargeChange,
                _ => 0,
            };
            bool glide = e.ScrollEventType is ScrollEventType.First or ScrollEventType.Last;
            if (step != 0) Engine.ScrollByPage(horizontal ? (float)step : 0f, horizontal ? 0f : (float)step);
            else if (horizontal) Engine.ScrollToPageX((float)e.NewValue, tracking, glide);
            else Engine.ScrollToPageY((float)e.NewValue, tracking, glide);
        };
    }

    private static void Apply(ScrollBar bar, bool visible, double min, double max, double viewport, double value)
    {
        bar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        double view = Math.Max(1, viewport);
        bar.Minimum = min;
        bar.Maximum = max;
        bar.ViewportSize = view;
        bar.LargeChange = Math.Max(60, view * 0.8);
        bar.SmallChange = Math.Max(24, view * 0.12);
        bar.Value = Math.Clamp(value, min, Math.Max(min, max));
    }

    // ---- the engine's reports ----

    public void OnUndoStateChanged(bool canUndo, bool canRedo)
    {
        History = (canUndo, canRedo);
        HistoryChanged?.Invoke();
    }

    public void OnSelectionChanged(Rect? bounds) => Selected?.Invoke(bounds);

    public void OnTextEditRequested(TextContainer container, ViewState view, bool isNew, int caretParagraph)
    {
        EditStarted?.Invoke();
        Editor.Begin(container, view, caretParagraph);
    }

    public void OnTextCommitRequested() => Editor.Commit();

    public void OnTextEditEnded() => Editor.Close();

    public void OnViewChanged(ViewState view)
    {
        Editor.UpdateView(view);
        Zoomed?.Invoke(view.Zoom);
    }

    public void OnLayoutChanged(PageLayout layout) => Layout = layout;

    public void OnContextMenuRequested(Point position, bool hasSelection, bool canPaste) => MenuAsked?.Invoke(position, hasSelection, canPaste);

    public void OnPageShown(long pageId, string title, PageLayout layout)
    {
        if (pageId != PageId) return;
        Layout = layout;
        ShowTitle(title);
    }

    public void OnStatus(string message) => Status?.Invoke(message);

    public void OnScrollStateChanged(ScrollState scroll)
    {
        _updatingBars = true;
        try
        {
            var (x, y) = (scroll.Horizontal, scroll.Vertical);
            Apply(_across, x.Visible, x.Minimum, x.Maximum, x.ViewportSize, x.Value);
            Apply(_down, y.Visible, y.Minimum, y.Maximum, y.ViewportSize, y.Value);
        }
        finally { _updatingBars = false; }
    }
}
