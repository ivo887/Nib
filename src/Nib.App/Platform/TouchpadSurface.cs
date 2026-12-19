using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Nib.App.Ink;
using Nib.App.Services;
using Nib.Core.Input;
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;

namespace Nib.App.Platform;

/// <summary>
/// Touchpad scrolling by Windows' tracker (<see cref="TouchpadGestureBridge"/>) for the page at the side, and the pens and
/// fingers that reach XAML because of it. The main page has the same rules in MainWindow ("The page's mouse input, in XAML"):
/// the tracker's sprite lies over the page and takes every pointer's hit test, so it is hit-testable only while the mouse or
/// touchpad is in use, and a pen or finger that lands on it first is forwarded to the engine until it lifts. UI thread only.
/// </summary>
internal sealed class TouchpadSurface : IDisposable
{
    private readonly FrameworkElement _surface, _panel;
    private readonly InkEngine _engine;
    private readonly DispatcherQueueTimer _rearm;
    private readonly HashSet<uint> _contacts = new(); // pens and fingers in contact that XAML has
    private SpriteVisual? _sprite;
    private TouchpadGestureBridge? _bridge;

    public TouchpadSurface(FrameworkElement surface, FrameworkElement panel, InkEngine engine, DispatcherQueue ui)
    {
        (_surface, _panel, _engine) = (surface, panel, engine);
        _rearm = UiTimers.Create(ui, 350, () => { if (_contacts.Count == 0) SetHitTesting(true); });
        engine.CancelTouchpadInertiaRequested = () => ui.Post(() => _bridge?.CancelInertia(), DispatcherQueuePriority.High);
        engine.PenTouchIdle = () => ui.Post(Rearm);
        engine.PenTouchBusy = () => ui.Post(_rearm.Stop);
    }

    /// <param name="cursor">The mouse cursor in panel DIPs, or null when unknown.</param>
    public void Start(Func<Vector2?> cursor, bool inertia)
    {
        if (_bridge is not null) return;
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(_surface).Compositor;
            _sprite = compositor.CreateSpriteVisual();
            _sprite.Brush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(1, 0, 0, 0)); // Windows' hit test needs content
            _sprite.Size = new Vector2((float)_surface.ActualWidth, (float)_surface.ActualHeight);
            ElementCompositionPreview.SetElementChildVisual(_surface, _sprite);
            _surface.SizeChanged += OnSizeChanged;
            _bridge = new TouchpadGestureBridge(_sprite, _engine, cursor, inertia);
        }
        catch (Exception e) { CrashLog.Write(e); } // the touchpad then scrolls by wheel messages
    }

    public void SetInertia(bool enabled) => _bridge?.SetInertiaEnabled(enabled);

    /// <summary>The mouse or touchpad is in use over the page: two-finger scrolls go to the tracker.</summary>
    public void MouseSeen() => SetHitTesting(true);

    /// <summary>True when a pen or finger sent the event: it is dealt with here.</summary>
    public bool Pressed(PointerRoutedEventArgs e)
    {
        if (!HandOff(e)) return false;
        e.Handled = true;
        _contacts.Add(e.Pointer.PointerId);
        _engine.MousePressed(At(e));
        return true;
    }

    public bool Moved(PointerRoutedEventArgs e, InputPoint[] points)
    {
        if (!HandOff(e)) return false;
        if (!_contacts.Contains(e.Pointer.PointerId)) return true;
        e.Handled = true;
        _engine.MouseMoved(At(e), points);
        return true;
    }

    public bool Released(PointerRoutedEventArgs e, InputPoint[] points)
    {
        if (!HandOff(e)) return false;
        if (!_contacts.Remove(e.Pointer.PointerId)) return true;
        e.Handled = true;
        _engine.MouseReleased(At(e), points);
        if (_contacts.Count == 0) Rearm();
        return true;
    }

    /// <summary>XAML may drop its capture of a contact that is still down and still reporting: that one goes on.</summary>
    public bool CaptureLost(PointerRoutedEventArgs e) => IsPenOrTouch(e) && (e.Pointer.IsInContact || Canceled(e));

    public bool Canceled(PointerRoutedEventArgs e)
    {
        if (!IsPenOrTouch(e)) return false;
        if (_contacts.Remove(e.Pointer.PointerId))
        {
            _engine.MouseCaptureLost(e.Pointer.PointerId);
            if (_contacts.Count == 0) Rearm();
        }
        return true;
    }

    /// <summary>A forwarded contact lifted somewhere else in the window.</summary>
    public void Ended(PointerRoutedEventArgs e)
    {
        if (_contacts.Contains(e.Pointer.PointerId)) Released(e, Array.Empty<InputPoint>());
    }

    private static bool IsPenOrTouch(PointerRoutedEventArgs e) => e.Pointer.PointerDeviceType is PointerDeviceType.Pen or PointerDeviceType.Touch;

    private InputPoint At(PointerRoutedEventArgs e) => InputPoint.Copy(e.GetCurrentPoint(_panel));

    private bool HandOff(PointerRoutedEventArgs e)
    {
        if (!IsPenOrTouch(e)) return false;
        SetHitTesting(false);
        return true;
    }

    private void SetHitTesting(bool on)
    {
        if (!on) _rearm.Stop();
        if (_sprite is { } v && v.IsHitTestVisible != on) v.IsHitTestVisible = on;
    }

    private void Rearm()
    {
        if (_contacts.Count > 0) return;
        _rearm.Stop();
        _rearm.Start();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_sprite is { } v) v.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
    }

    public void Dispose()
    {
        _rearm.Stop();
        _bridge?.Dispose();
        _bridge = null;
        if (_sprite is not { } v) return;
        _sprite = null;
        _surface.SizeChanged -= OnSizeChanged;
        try { ElementCompositionPreview.SetElementChildVisual(_surface, null); v.Dispose(); } catch (Exception) { }
    }
}
