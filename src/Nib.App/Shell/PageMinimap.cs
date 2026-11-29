using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nib.Core.Input;
using Nib.Core.Layout;

namespace Nib.App.Shell;

/// <summary>
/// Non-intrusive, auto-hiding translucent page boundary &amp; viewport minimap for large, multi-sheet, or zoomed-in pages.
/// Appears during panning, zooming, or hover and fades out cleanly after inactivity. Clicking or dragging pans smoothly.
/// </summary>
public sealed partial class PageMinimap : UserControl
{
    private const double MapW = 120;
    private const double MapH = 78;

    private readonly Border _card = new()
    {
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(6, 6, 6, 4),
        Width = MapW + 14,
    };
    private readonly Canvas _canvas = new()
    {
        Width = MapW,
        Height = MapH,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };
    private readonly Rectangle _pageRect = new() { StrokeThickness = 1, RadiusX = 2, RadiusY = 2 };
    private readonly Rectangle _contentRect = new() { RadiusX = 1, RadiusY = 1, Visibility = Visibility.Collapsed };
    private readonly TranslateTransform _viewportTransform = new();
    private readonly Rectangle _viewportRect = new() { StrokeThickness = 1.5, RadiusX = 2, RadiusY = 2 };
    private readonly List<Line> _sheetLines = new();
    private readonly TextBlock _caption = new()
    {
        FontSize = 10.5,
        Opacity = 0.78,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 3, 0, 0),
    };
    private readonly DispatcherQueueTimer _hideTimer;

    private ScrollState _lastScroll;
    private bool _hasScroll, _dragging, _hovering, _hiding, _timerArmed, _enabled = true, _darkPages, _solidChrome;
    private int _zoomPct = 100, _lastRenderedZoomPct = -1;
    private long _lastRenderTicks, _lastActivityTicks;
    private SolidColorBrush? _sheetLineBrush;
    private bool _hasCaptionKey;
    private (bool IsInfinite, int Sheet, int SheetCount, int ZoomPct) _lastCaptionKey;
    private (int NeededLines, double X, double Y, double W, double H) _lastSheetKey;

    public int ThrottleMs { get; set; }

    public bool SolidChrome
    {
        get => _solidChrome;
        set { if (_solidChrome != value) { _solidChrome = value; UpdateTheme(_darkPages); } }
    }

    public bool Enabled
    {
        get => _enabled;
        set => SetEnabled(value, preview: false);
    }

    /// <summary>(pageX, pageY, dragging, glide): a press glides the page to the clicked spot; the drag that follows steers that glide.</summary>
    public event Action<float, float, bool, bool>? NavigateRequested;

    public PageMinimap()
    {
        DesignTokens.SetTabularNumbers(_caption);
        _viewportRect.RenderTransform = _viewportTransform;
        var dq = DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        _hideTimer = dq.CreateTimer();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(2000);
        _hideTimer.IsRepeating = false;
        _hideTimer.Tick += (_, _) =>
        {
            _timerArmed = false;
            if (_hovering || _dragging) return;
            double idleMs = _lastActivityTicks != 0 ? Stopwatch.GetElapsedTime(_lastActivityTicks).TotalMilliseconds : 2000;
            if (idleMs < 1920)
            {
                _hideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(80, 2000 - idleMs));
                _timerArmed = true;
                _hideTimer.Start();
                return;
            }
            _hideTimer.Interval = TimeSpan.FromMilliseconds(2000);
            _hiding = true;
            UiAnimator.HideOverlay(this, slideY: 6f, originX: 1f, originY: 1f, scaleFromOrigin: true, onCollapsed: () =>
            {
                _hiding = false;
                _hovering = false;
                _dragging = false;
            });
        };

        _canvas.Children.Add(_pageRect);
        _canvas.Children.Add(_contentRect);
        _canvas.Children.Add(_viewportRect);

        // Hovering holds the minimap open. Only a pointer that moves over it counts: the minimap appears under a cursor that
        // rests in its corner (a touchpad scroll), and that Entered alone used to keep it open until the cursor left.
        _card.PointerMoved += (_, e) =>
        {
            if (_hovering || e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
            var pos = e.GetCurrentPoint(_card).Position;
            if (_hoverEnterPos is { } p0 && Math.Abs(pos.X - p0.X) + Math.Abs(pos.Y - p0.Y) < 3) return;
            _hovering = true;
            _hideTimer.Stop();
            _timerArmed = false;
            if (_hiding || UiAnimator.IsHiding(this)) ShowAndArmTimer();
        };
        _card.PointerEntered += (_, e) => _hoverEnterPos = e.GetCurrentPoint(_card).Position;
        _card.PointerExited += (_, _) => EndHover();
        _card.PointerCanceled += (_, _) => EndHover();
        _card.PointerCaptureLost += (_, _) => { if (!_dragging) EndHover(); };

        _canvas.PointerPressed += Canvas_PointerPressed;
        _canvas.PointerMoved += Canvas_PointerMoved;
        _canvas.PointerReleased += Canvas_PointerReleased;
        _canvas.PointerCaptureLost += Canvas_PointerReleased;

        var stack = new StackPanel();
        stack.Children.Add(_canvas);
        stack.Children.Add(_caption);
        _card.Child = stack;
        Content = _card;
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(this, "Page minimap");
        ToolTipService.SetToolTip(this, "Page minimap · Click or drag to navigate");
        ActualThemeChanged += (_, _) => UpdateTheme(_darkPages);
    }

    private Windows.Foundation.Point? _hoverEnterPos;

    private void EndHover()
    {
        _hoverEnterPos = null;
        bool was = _hovering;
        _hovering = false;
        if (was && !_dragging && Visibility == Visibility.Visible && !_hiding)
        {
            _hideTimer.Stop();
            _timerArmed = true;
            _hideTimer.Start();
        }
    }

    public void SetEnabled(bool enabled, bool preview = false)
    {
        _enabled = enabled;
        if (!enabled || !_hasScroll || !IsScrollable(_lastScroll))
        {
            HideAnimated();
            return;
        }
        if (preview)
        {
            ShowAndArmTimer();
            RenderContents(_lastScroll, _zoomPct);
        }
    }

    public void HideNow()
    {
        _hideTimer.Stop();
        _timerArmed = false;
        _hiding = false;
        _hovering = false;
        _dragging = false;
        UiAnimator.Cancel(this);
        Visibility = Visibility.Collapsed;
    }

    private void HideAnimated()
    {
        _hideTimer.Stop();
        _timerArmed = false;
        _hovering = false;
        _dragging = false;
        if (Visibility != Visibility.Visible || _hiding || UiAnimator.IsHiding(this)) return;
        _hiding = true;
        UiAnimator.HideOverlay(this, slideY: 6f, originX: 1f, originY: 1f, scaleFromOrigin: true, onCollapsed: () =>
        {
            _hiding = false;
            _hovering = false;
            _dragging = false;
        });
    }

    public void UpdateTheme(bool darkPages)
    {
        _darkPages = darkPages;
        bool uiDark = ActualTheme == ElementTheme.Dark;
        _card.Background = DesignTokens.ElevatedSurface(uiDark, _solidChrome);
        _card.BorderBrush = DesignTokens.CardBorder(uiDark);
        // Glass: a small card, so it lifts (3 DIPs up, deeper shadow) while gazed at instead of brightening its edge only.
        double radius = DesignTokens.PanelRadius(8, 16);
        _card.CornerRadius = new CornerRadius(radius);
        GlassEffects.AttachPanel(_card, (float)radius, sheenRadius: 120f);
        GlassEffects.SetDepth(_card, 16f);
        GlassEffects.AttachLift(_card, restZ: 16f, liftZ: 30f);

        uint secAccent = DesignTokens.SecondaryAccentArgb(uiDark);
        _pageRect.Fill = new SolidColorBrush(darkPages ? Windows.UI.Color.FromArgb(0xFF, 0x18, 0x18, 0x1B) : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        _pageRect.Stroke = new SolidColorBrush(uiDark ? Windows.UI.Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x45, 0x00, 0x00, 0x00));
        _contentRect.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(uiDark ? (byte)0x42 : (byte)0x38, (byte)(secAccent >> 16), (byte)(secAccent >> 8), (byte)secAccent));
        _viewportRect.Fill = DesignTokens.AccentSubtleFill(uiDark);
        _viewportRect.Stroke = DesignTokens.AccentBrush(uiDark);

        _sheetLineBrush = new SolidColorBrush(uiDark ? Windows.UI.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x30, 0x00, 0x00, 0x00));
        foreach (var line in _sheetLines) line.Stroke = _sheetLineBrush;
    }

    public void Update(in ScrollState scroll, int zoomPct, bool reveal = true)
    {
        _lastScroll = scroll;
        _hasScroll = true;
        _zoomPct = zoomPct;

        if (!_enabled || !IsScrollable(scroll))
        {
            HideAnimated();
            return;
        }

        bool wasVisible = Visibility == Visibility.Visible && !UiAnimator.IsHiding(this);
        if (reveal || _hovering || _dragging) ShowAndArmTimer();
        if (Visibility != Visibility.Visible || _hiding || UiAnimator.IsHiding(this)) return;
        if (ThrottleMs > 0
            && wasVisible
            && !_dragging
            && zoomPct == _lastRenderedZoomPct
            && _lastRenderTicks != 0
            && Stopwatch.GetElapsedTime(_lastRenderTicks).TotalMilliseconds < ThrottleMs)
        {
            return;
        }

        RenderContents(scroll, zoomPct);
    }

    private void RenderContents(in ScrollState scroll, int zoomPct)
    {
        if (!MinimapMath.Project(scroll, MapW, MapH, out var m)) return;
        _lastRenderTicks = Stopwatch.GetTimestamp();
        _lastRenderedZoomPct = zoomPct;

        PositionRect(_pageRect, m.PageRect);
        if (m.HasContent)
        {
            _contentRect.Visibility = Visibility.Visible;
            PositionRect(_contentRect, m.ContentRect);
        }
        else
        {
            _contentRect.Visibility = Visibility.Collapsed;
        }
        PositionViewportRect(m.ViewportRect);

        // Multi-sheet horizontal dividers inside the page boundary on Fixed pages
        int neededLines = !scroll.IsInfinite && scroll.SheetCount > 1 ? Math.Min(scroll.SheetCount - 1, 16) : 0;
        var sheetKey = (neededLines, m.PageRect.X, m.PageRect.Y, m.PageRect.Width, m.PageRect.Height);
        if (sheetKey != _lastSheetKey)
        {
            _lastSheetKey = sheetKey;
            EnsureSheetLines(neededLines);
            for (int i = 0; i < _sheetLines.Count; i++)
            {
                if (i < neededLines)
                {
                    double frac = (i + 1) / (double)scroll.SheetCount;
                    double ly = m.PageRect.Y + m.PageRect.Height * frac;
                    _sheetLines[i].X1 = m.PageRect.X + 1;
                    _sheetLines[i].X2 = m.PageRect.X + m.PageRect.Width - 1;
                    _sheetLines[i].Y1 = ly;
                    _sheetLines[i].Y2 = ly;
                    _sheetLines[i].Visibility = Visibility.Visible;
                }
                else
                {
                    _sheetLines[i].Visibility = Visibility.Collapsed;
                }
            }
        }

        int sheet = 0;
        if (!scroll.IsInfinite && scroll.SheetCount > 1 && scroll.SheetHeight > 0)
        {
            double centerY = scroll.Vertical.Value + scroll.Vertical.ViewportSize * 0.5;
            sheet = Math.Clamp((int)(centerY / scroll.SheetHeight) + 1, 1, scroll.SheetCount);
        }
        var captionKey = (scroll.IsInfinite, sheet, scroll.SheetCount, zoomPct);
        if (!_hasCaptionKey || captionKey != _lastCaptionKey)
        {
            _hasCaptionKey = true;
            _lastCaptionKey = captionKey;
            if (scroll.IsInfinite) _caption.Text = $"Canvas · {zoomPct}%";
            else if (sheet > 0) _caption.Text = $"Sheet {sheet}/{scroll.SheetCount} · {zoomPct}%";
            else _caption.Text = $"Page · {zoomPct}%";
        }
    }

    private void ShowAndArmTimer()
    {
        bool needReveal = Visibility != Visibility.Visible || UiAnimator.IsHiding(this);
        _hiding = false;
        _lastActivityTicks = Stopwatch.GetTimestamp();
        if (needReveal) UiAnimator.ShowOverlay(this, slideY: 6f, originX: 1f, originY: 1f, scaleFromOrigin: true);
        if (!_hovering && !_dragging)
        {
            if (!_timerArmed)
            {
                _hideTimer.Interval = TimeSpan.FromMilliseconds(2000);
                _timerArmed = true;
                _hideTimer.Start();
            }
        }
        else if (_timerArmed)
        {
            _hideTimer.Stop();
            _timerArmed = false;
        }
    }

    private static bool IsScrollable(in ScrollState s) => s.Horizontal.Visible || s.Vertical.Visible;

    private void EnsureSheetLines(int count)
    {
        if (_sheetLines.Count >= count) return;
        bool uiDark = ActualTheme == ElementTheme.Dark;
        var stroke = _sheetLineBrush ??= new SolidColorBrush(uiDark ? Windows.UI.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x30, 0x00, 0x00, 0x00));
        int insertAt = _canvas.Children.IndexOf(_viewportRect);
        while (_sheetLines.Count < count)
        {
            var line = new Line { Stroke = stroke, StrokeThickness = 1 };
            _sheetLines.Add(line);
            _canvas.Children.Insert(insertAt++, line);
        }
    }

    private void PositionViewportRect(MinimapMath.Rect2D box)
    {
        if (Math.Abs(_viewportTransform.X - box.X) >= 0.15) _viewportTransform.X = box.X;
        if (Math.Abs(_viewportTransform.Y - box.Y) >= 0.15) _viewportTransform.Y = box.Y;
        if (!(Math.Abs(_viewportRect.Width - box.Width) < 0.25)) _viewportRect.Width = box.Width;
        if (!(Math.Abs(_viewportRect.Height - box.Height) < 0.25)) _viewportRect.Height = box.Height;
    }

    private static void PositionRect(Rectangle r, MinimapMath.Rect2D box)
    {
        if (!(Math.Abs(Canvas.GetLeft(r) - box.X) < 0.25)) Canvas.SetLeft(r, box.X);
        if (!(Math.Abs(Canvas.GetTop(r) - box.Y) < 0.25)) Canvas.SetTop(r, box.Y);
        if (!(Math.Abs(r.Width - box.Width) < 0.25)) r.Width = box.Width;
        if (!(Math.Abs(r.Height - box.Height) < 0.25)) r.Height = box.Height;
    }

    private void Canvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_hasScroll) return;
        _dragging = true;
        _hiding = false;
        _hideTimer.Stop();
        _canvas.CapturePointer(e.Pointer);
        // A click can land a whole page away: glide there (spatial continuity) rather than teleport.
        JumpTo(e.GetCurrentPoint(_canvas).Position, dragging: true, glide: true);
        e.Handled = true;
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || !_hasScroll) return;
        JumpTo(e.GetCurrentPoint(_canvas).Position, dragging: true);
        e.Handled = true;
    }

    private void Canvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _canvas.ReleasePointerCapture(e.Pointer);
        JumpTo(e.GetCurrentPoint(_canvas).Position, dragging: false);
        if (!_hovering && Visibility == Visibility.Visible)
        {
            _hideTimer.Stop();
            _hideTimer.Start();
        }
        e.Handled = true;
    }

    private void JumpTo(Windows.Foundation.Point pt, bool dragging, bool glide = false)
    {
        var (px, py) = MinimapMath.MapPointToScroll(pt.X, pt.Y, MapW, MapH, _lastScroll);
        NavigateRequested?.Invoke(px, py, dragging, glide);
    }
}
