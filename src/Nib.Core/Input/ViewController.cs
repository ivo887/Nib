using System;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Model;

namespace Nib.Core.Input;

/// <summary>Maps page units to surface DIPs: screen = page × Zoom + Offset.</summary>
public struct ViewState : IEquatable<ViewState>
{
    public float Zoom;
    public float OffsetX;
    public float OffsetY;

    public ViewState(float zoom, float offsetX, float offsetY) { Zoom = zoom; OffsetX = offsetX; OffsetY = offsetY; }

    public readonly Vector2 ToScreen(float x, float y) => new(x * Zoom + OffsetX, y * Zoom + OffsetY);
    public readonly Vector2 ToPage(float sx, float sy) => new((sx - OffsetX) / Zoom, (sy - OffsetY) / Zoom);
    public readonly Matrix3x2 PageToScreen => new(Zoom, 0, 0, Zoom, OffsetX, OffsetY);
    public readonly RectF VisiblePageRect(float viewportW, float viewportH)
    {
        float invZ = 1f / Zoom;
        return new(-OffsetX * invZ, -OffsetY * invZ, (viewportW - OffsetX) * invZ, (viewportH - OffsetY) * invZ);
    }

    /// <summary>
    /// Smoothly interpolates between two views using perceptually uniform exponential zoom and straight focal-point
    /// motion around (<paramref name="anchorX"/>, <paramref name="anchorY"/>) in surface DIPs (zero arc drift).
    /// </summary>
    public static ViewState Interpolate(ViewState from, ViewState to, float anchorX, float anchorY, float t)
    {
        if (t <= 0f) return from;
        if (t >= 1f) return to;
        if (!(from.Zoom > 0f) || !(to.Zoom > 0f) || !float.IsFinite(from.Zoom) || !float.IsFinite(to.Zoom))
        {
            return new ViewState(
                from.Zoom + (to.Zoom - from.Zoom) * t,
                from.OffsetX + (to.OffsetX - from.OffsetX) * t,
                from.OffsetY + (to.OffsetY - from.OffsetY) * t);
        }
        var pFrom = from.ToPage(anchorX, anchorY);
        var pTo = to.ToPage(anchorX, anchorY);
        float z = MathF.Abs(to.Zoom - from.Zoom) > 1e-4f
            ? from.Zoom * MathF.Pow(to.Zoom / from.Zoom, t)
            : from.Zoom;
        float px = pFrom.X + (pTo.X - pFrom.X) * t;
        float py = pFrom.Y + (pTo.Y - pFrom.Y) * t;
        return new ViewState(z, anchorX - px * z, anchorY - py * z);
    }

    public readonly bool Equals(ViewState o) => Zoom == o.Zoom && OffsetX == o.OffsetX && OffsetY == o.OffsetY;
    public override readonly bool Equals(object? obj) => obj is ViewState v && Equals(v);
    public override readonly int GetHashCode() => HashCode.Combine(Zoom, OffsetX, OffsetY);
}

public enum ZoomPreset { PageWidth, Actual, FitPage }

/// <summary>
/// Pan / zoom state and rules for one surface: clamping to fixed pages, zoom presets, keeping the
/// reading position stable across window resizes and rotation. Pure math, unit-tested.
/// </summary>
public sealed class ViewController
{
    public const float MinZoom = 0.1f;
    public const float MaxZoom = 8f;
    /// <summary>Gap between page and viewport edge, DIPs.</summary>
    public float Margin { get; set; } = 24f;

    public ViewState State;
    public float ViewportWidth { get; private set; } = 1;
    public float ViewportHeight { get; private set; } = 1;
    public PageLayout Layout { get; private set; } = new();
    /// <summary>The preset the user last chose; reapplied on resize until they zoom manually.</summary>
    public ZoomPreset? StickyPreset { get; private set; } = ZoomPreset.PageWidth;

    /// <summary>
    /// Device pixels per DIP. When set, presets land on a zoom that tiles are drawn at pixel for pixel: at any other
    /// zoom tiles are resampled, and small text loses lines. 0 keeps the exact preset zoom.
    /// </summary>
    public float RasterScale { get; set; }

    public ViewController() { State = new ViewState(1, 0, 0); }

    public RectF VisiblePageRect => State.VisiblePageRect(ViewportWidth, ViewportHeight);

    /// <summary>Switches to a page. Pass a remembered view for that page to restore its position.</summary>
    public void SetPage(PageLayout layout, ViewState? remembered)
    {
        Layout = layout;
        if (remembered is { } v && v.Zoom > 0 && float.IsFinite(v.Zoom) && float.IsFinite(v.OffsetX) && float.IsFinite(v.OffsetY))
        {
            State = v;
            StickyPreset = null;
            Clamp();
        }
        else
        {
            ApplyPreset(Layout.Mode == PageMode.Fixed ? ZoomPreset.PageWidth : ZoomPreset.Actual);
            State.OffsetY = Margin;
            Clamp();
        }
    }

    public void UpdateLayout(PageLayout layout)
    {
        Layout = layout;
        Clamp();
    }

    /// <summary>
    /// Called on resize, rotation or taskbar/keyboard changes. Re-applies the sticky preset or keeps the
    /// page point under the viewport's top-center fixed, so text the user was reading stays in place.
    /// </summary>
    public void SetViewport(float width, float height)
    {
        width = MathF.Max(width, 1);
        height = MathF.Max(height, 1);
        if (width == ViewportWidth && height == ViewportHeight) return;
        var anchor = State.ToPage(ViewportWidth * 0.5f, 0);
        ViewportWidth = width;
        ViewportHeight = height;
        if (StickyPreset is { } preset && Layout.Mode == PageMode.Fixed)
        {
            float oldTopPage = anchor.Y;
            ApplyPreset(preset, keepSticky: true);
            if (preset != ZoomPreset.FitPage) State.OffsetY = -oldTopPage * State.Zoom;
        }
        else
        {
            State.OffsetX = width * 0.5f - anchor.X * State.Zoom;
            State.OffsetY = -anchor.Y * State.Zoom;
        }
        Clamp();
    }

    public void Pan(float dx, float dy)
    {
        State.OffsetX += dx;
        State.OffsetY += dy;
        Clamp();
    }

    public void SetOffset(float offsetX, float offsetY)
    {
        State.OffsetX = offsetX;
        State.OffsetY = offsetY;
        Clamp();
    }

    /// <summary>Zooms by <paramref name="factor"/> keeping the screen point (cx, cy) fixed.</summary>
    public void ZoomAt(float factor, float cx, float cy)
    {
        if (!(factor > 0f) || !float.IsFinite(factor)) return;
        float z = Math.Clamp(State.Zoom * factor, MinZoom, MaxZoom);
        float f = z / State.Zoom;
        State.OffsetX = cx - (cx - State.OffsetX) * f;
        State.OffsetY = cy - (cy - State.OffsetY) * f;
        State.Zoom = z;
        StickyPreset = null;
        Clamp();
    }

    public void ApplyPreset(ZoomPreset preset) => ApplyPreset(preset, keepSticky: true);

    private void ApplyPreset(ZoomPreset preset, bool keepSticky)
    {
        float pageW = Layout.Mode == PageMode.Fixed ? Layout.SheetWidth : 816f; // 8.5" for infinite canvases
        float sheetH = Layout.Mode == PageMode.Fixed ? Layout.SheetHeight : 1056f;
        float availW = MathF.Max(ViewportWidth - 2 * Margin, 50);
        float availH = MathF.Max(ViewportHeight - 2 * Margin, 50);
        float topPage = State.ToPage(0, 0).Y;
        float z = preset switch
        {
            ZoomPreset.PageWidth => availW / pageW,
            ZoomPreset.FitPage => MathF.Min(availW / pageW, availH / sheetH),
            _ => 1f,
        };
        if (RasterScale > 0)
        {
            int key = Rendering.TileMath.ZoomKey(z * RasterScale);
            float snapped = Rendering.TileMath.PixelsPerUnit(key) / RasterScale;
            // Rounding up may use some of the margin, never push the page out of view.
            bool cut = preset != ZoomPreset.Actual && (pageW * snapped > ViewportWidth - Margin || (preset == ZoomPreset.FitPage && sheetH * snapped > ViewportHeight - Margin));
            z = cut ? Rendering.TileMath.PixelsPerUnit(key - 1) / RasterScale : snapped;
        }
        State.Zoom = Math.Clamp(z, MinZoom, MaxZoom);
        State.OffsetX = (ViewportWidth - pageW * State.Zoom) * 0.5f;
        if (preset == ZoomPreset.FitPage)
        {
            // Show the whole sheet that was at the top of the view.
            int maxSheet = Math.Max(1, Layout.SheetCount) - 1;
            int sheet = Layout.Mode == PageMode.Fixed ? Math.Clamp((int)MathF.Floor(MathF.Max(topPage, 0) / sheetH), 0, maxSheet) : 0;
            State.OffsetY = (ViewportHeight - sheetH * State.Zoom) * 0.5f - sheet * sheetH * State.Zoom;
        }
        else
        {
            State.OffsetY = -topPage * State.Zoom;
        }
        StickyPreset = keepSticky ? preset : null;
        Clamp();
    }

    /// <summary>Scrolls minimally so <paramref name="pageRect"/> is visible (e.g. caret above the touch keyboard).</summary>
    public void EnsureVisible(RectF pageRect, float paddingDips = 16)
    {
        if (pageRect.IsEmpty) return;
        var tl = State.ToScreen(pageRect.Left, pageRect.Top);
        var br = State.ToScreen(pageRect.Right, pageRect.Bottom);
        float dx = 0, dy = 0;
        if (br.Y > ViewportHeight - paddingDips) dy = ViewportHeight - paddingDips - br.Y;
        if (tl.Y + dy < paddingDips) dy = paddingDips - tl.Y;
        if (br.X > ViewportWidth - paddingDips) dx = ViewportWidth - paddingDips - br.X;
        if (tl.X + dx < paddingDips) dx = paddingDips - tl.X;
        if (dx != 0 || dy != 0) Pan(dx, dy);
    }

    /// <summary>Keeps fixed pages in reach: centered when narrower than the view, never scrolled past their edges.</summary>
    public void Clamp()
    {
        State.Zoom = Math.Clamp(State.Zoom, MinZoom, MaxZoom);
        if (Layout.Mode != PageMode.Fixed) return;
        var b = Layout.Bounds;
        float w = b.Width * State.Zoom, h = b.Height * State.Zoom;
        if (w + 2 * Margin <= ViewportWidth) State.OffsetX = (ViewportWidth - w) * 0.5f;
        else State.OffsetX = Math.Clamp(State.OffsetX, ViewportWidth - w - Margin, Margin);
        if (h + 2 * Margin <= ViewportHeight) State.OffsetY = Math.Clamp(State.OffsetY, Margin, ViewportHeight - h - Margin);
        else State.OffsetY = Math.Clamp(State.OffsetY, ViewportHeight - h - Margin, Margin);
    }
}

/// <summary>Decelerating fling after a pan, frame-rate independent.</summary>
public sealed class InertiaAnimator
{
    private const float TimeConstant = 0.325f; // seconds, iOS-like feel
    private const float StopSpeed = 12f;        // DIPs per second
    private const float StopSpeed2 = StopSpeed * StopSpeed;
    private float _vx, _vy;
    private float _cachedDt = -1f, _cachedDecay, _cachedK;

    public bool IsActive { get; private set; }

    public void Start(float vx, float vy)
    {
        if (!float.IsFinite(vx) || !float.IsFinite(vy)) { Stop(); return; }
        double speed = Math.Sqrt((double)vx * vx + (double)vy * vy);
        if (!(speed >= 80.0)) { Stop(); return; }
        const double maxSpeed = 9000.0;
        if (speed > maxSpeed)
        {
            double s = maxSpeed / speed;
            vx = (float)(vx * s);
            vy = (float)(vy * s);
        }
        _vx = vx; _vy = vy;
        IsActive = true;
    }

    public void Stop() { IsActive = false; _vx = _vy = 0; }

    /// <summary>Advances by <paramref name="dt"/> seconds; returns the displacement to apply.</summary>
    public bool Step(float dt, out float dx, out float dy)
    {
        dx = dy = 0;
        if (!IsActive) return false;
        if (!float.IsFinite(dt)) return false;
        dt = Math.Clamp(dt, 0f, 0.1f);
        float decay, k;
        if (dt == _cachedDt)
        {
            decay = _cachedDecay;
            k = _cachedK;
        }
        else
        {
            decay = MathF.Exp(dt * (-1f / TimeConstant));
            // Exact integral of v·e^(−t/τ) over the step.
            k = TimeConstant * (1f - decay);
            _cachedDt = dt;
            _cachedDecay = decay;
            _cachedK = k;
        }
        dx = _vx * k;
        dy = _vy * k;
        _vx *= decay;
        _vy *= decay;
        if (!(_vx * _vx + _vy * _vy >= StopSpeed2)) Stop();
        return true;
    }
}

/// <summary>
/// Allocation-free touchpad two-finger scroll, pinch-zoom, and discrete mouse-wheel smoothing engine.
/// <list type="bullet">
/// <item>Distinguishes Windows Precision Touchpad streams from notched mouse wheels accurately (sub-detent deltas or
///   high-cadence bursts lock into touchpad mode so fast flicks crossing ±120 never switch modes or drop scroll distance).</item>
/// <item>Conserves 100% of scroll and zoom deltas in an unapplied residual stepped per VBlank with frame-rate-independent
///   exponential decay (<c>τ = 12 ms</c> for touchpad to eliminate 60–100 Hz input vs 120–240 Hz display beat stutter while
///   keeping sub-frame 1:1 feel; <c>τ = 42 ms</c> for notched mouse wheels for additive velocity-continuous glide).</item>
/// <item>Tracks active wheel/pinch zoom state and exact cursor focal anchor so GPU tile caches stay locked during pinch-zoom
///   and settle around the cursor rather than jumping toward the viewport center.</item>
/// </list>
/// </summary>
public sealed class WheelScrollAnimator
{
    /// <summary>Standard Windows 3-line scroll per 120 wheel detent (96 DIPs / 120 = 0.8 DIPs per wheel unit).</summary>
    public const float ScrollDipsPerUnit = 0.8f;
    /// <summary>Exponential log-zoom per wheel unit (120 units → exp(0.192) ≈ 1.212×).</summary>
    public const float ZoomLogPerUnit = 0.0016f;

    private const float MouseWheelTau = 0.030f; // 30 ms: snappy additive notched mouse-wheel glide (touchpad streams flush 100% 1:1 immediately)
    private const long TouchpadHoldMs = 400;

    private float _pendingPanX, _pendingPanY;
    private float _pendingLogZoom;
    private long _lastWheelMs = long.MinValue / 2;
    private long _lastSubDetentMs = long.MinValue / 2;
    private bool _isTouchpadStream;
    private bool _immediateFlush;

    /// <summary>System wheel-lines multiplier (1.0 = Windows default 3 lines per detent).</summary>
    public float ScrollScale { get; set; } = 1f;
    public bool IsActive { get; private set; }
    public bool IsZooming { get; private set; }
    public bool IsTouchpadStream => _isTouchpadStream;
    public float AnchorX { get; private set; }
    public float AnchorY { get; private set; }

    public void OnWheel(int delta, bool isHorizontal, bool ctrl, bool shift, float cursorX, float cursorY, long nowMs, bool smoothEnabled)
    {
        if (delta == 0) return;

        bool subDetent = (delta % 120) != 0 || (isHorizontal && Math.Abs(delta) < 120);
        long gapMs = nowMs - _lastWheelMs;
        if (subDetent)
        {
            _lastSubDetentMs = nowMs;
            _isTouchpadStream = true;
        }
        else if (nowMs - _lastSubDetentMs <= TouchpadHoldMs || (_isTouchpadStream && gapMs <= 220) || (gapMs >= 0 && gapMs < 24 && Math.Abs(delta) <= 240))
        {
            _isTouchpadStream = true;
        }
        else if (gapMs > TouchpadHoldMs)
        {
            _isTouchpadStream = false;
        }
        _lastWheelMs = nowMs;

        AnchorX = cursorX;
        AnchorY = cursorY;

        if (ctrl)
        {
            IsZooming = true;
            float logStep = delta * ZoomLogPerUnit;
            _pendingLogZoom = Math.Clamp(_pendingLogZoom + logStep, -3.5f, 3.5f);
        }
        else
        {
            float scale = float.IsFinite(ScrollScale) ? Math.Clamp(ScrollScale, 0.25f, 4f) : 1f;
            float dips = delta * ScrollDipsPerUnit * scale;
            if (isHorizontal) _pendingPanX -= dips;
            else if (shift) _pendingPanX += dips;
            else _pendingPanY += dips;
        }

        _immediateFlush = !smoothEnabled;
        IsActive = true;
    }

    public bool Step(float dtSeconds, out float panDx, out float panDy, out float zoomFactor, out float anchorX, out float anchorY)
    {
        panDx = panDy = 0f;
        zoomFactor = 1f;
        anchorX = AnchorX;
        anchorY = AnchorY;
        if (!IsActive) return false;

        // Touchpad streams are already continuous finger/inertia deltas from Windows: flush 100% 1:1 on this frame
        // so fast flicks NEVER buffer unapplied scroll distance after fingers stop.
        if (_isTouchpadStream || _immediateFlush || !float.IsFinite(dtSeconds) || dtSeconds <= 0f)
        {
            panDx = _pendingPanX;
            panDy = _pendingPanY;
            zoomFactor = MathF.Abs(_pendingLogZoom) > 0f ? MathF.Exp(_pendingLogZoom) : 1f;
            _pendingPanX = _pendingPanY = _pendingLogZoom = 0f;
            _immediateFlush = false;
            IsActive = false;
            return true;
        }

        float dt = Math.Clamp(dtSeconds, 0.001f, 0.1f);
        float alpha = 1f - MathF.Exp(-dt / MouseWheelTau);

        if (_pendingPanX != 0f || _pendingPanY != 0f)
        {
            panDx = _pendingPanX * alpha;
            panDy = _pendingPanY * alpha;
            _pendingPanX -= panDx;
            _pendingPanY -= panDy;
            if (MathF.Abs(_pendingPanX) < 0.12f && MathF.Abs(_pendingPanY) < 0.12f)
            {
                panDx += _pendingPanX;
                panDy += _pendingPanY;
                _pendingPanX = _pendingPanY = 0f;
            }
        }

        if (_pendingLogZoom != 0f)
        {
            float dLog = _pendingLogZoom * alpha;
            _pendingLogZoom -= dLog;
            if (MathF.Abs(_pendingLogZoom) < 0.0004f)
            {
                dLog += _pendingLogZoom;
                _pendingLogZoom = 0f;
            }
            zoomFactor = MathF.Exp(dLog);
        }

        if (_pendingPanX == 0f && _pendingPanY == 0f && _pendingLogZoom == 0f)
            IsActive = false;

        return true;
    }

    public void EndZoomGesture() => IsZooming = false;

    public void Stop()
    {
        _pendingPanX = _pendingPanY = _pendingLogZoom = 0f;
        _immediateFlush = false;
        IsActive = false;
        IsZooming = false;
    }
}

/// <summary>
/// Pure incremental math for Windows DirectManipulation / <c>InteractionTracker</c> Precision Touchpad input.
/// <para>
/// In Windows Composition, <c>InteractionTracker</c> maps unscaled content coordinates <c>c</c> to visual DIPs via
/// <c>s = c * Scale - Position</c>. Between two samples <c>(P0, S0)</c> and <c>(P1, S1)</c> with <c>k = S1 / S0</c>,
/// every screen point transforms as <c>s1 = s0 * k + (P0 * k - P1)</c>. Decomposing around cursor <c>C</c> as
/// <c>ZoomAt(k, C)</c> followed by <c>Pan(P0 * k - P1 + C * (k - 1))</c> preserves DWM's exact sub-pixel focal point
/// when unclamped (<c>C</c> cancels identically) AND keeps panning smooth without sideways jump when zoom hits
/// <see cref="ViewController.MinZoom"/> or <see cref="ViewController.MaxZoom"/>.
/// </para>
/// </summary>
public static class TouchpadTrackerMath
{
    /// <summary>Pans the view and returns how far it went, which the edges of the page can limit.</summary>
    public static Vector2 PanBy(ViewController view, Vector2 by)
    {
        var before = new Vector2(view.State.OffsetX, view.State.OffsetY);
        view.Pan(by.X, by.Y);
        return new Vector2(view.State.OffsetX, view.State.OffsetY) - before;
    }

    public static bool ComputeStep(
        Vector2 prevPosition,
        float prevScale,
        Vector2 nextPosition,
        float nextScale,
        Vector2 cursorScreen,
        out float panDx,
        out float panDy,
        out float zoomFactor)
    {
        panDx = 0f;
        panDy = 0f;
        zoomFactor = 1f;
        if (!float.IsFinite(nextPosition.X) || !float.IsFinite(nextPosition.Y) || !float.IsFinite(nextScale) || !(nextScale > 1e-5f))
            return false;
        float s0 = float.IsFinite(prevScale) && prevScale > 1e-5f ? prevScale : 1f;
        float k = Math.Clamp(nextScale / s0, 0.2f, 5f);
        float cx = float.IsFinite(cursorScreen.X) ? cursorScreen.X : 0f;
        float cy = float.IsFinite(cursorScreen.Y) ? cursorScreen.Y : 0f;

        if (MathF.Abs(k - 1f) > 1e-5f)
        {
            zoomFactor = k;
            panDx = prevPosition.X * k - nextPosition.X + cx * (k - 1f);
            panDy = prevPosition.Y * k - nextPosition.Y + cy * (k - 1f);
        }
        else
        {
            panDx = prevPosition.X - nextPosition.X;
            panDy = prevPosition.Y - nextPosition.Y;
        }
        return MathF.Abs(panDx) > 1e-4f || MathF.Abs(panDy) > 1e-4f || zoomFactor != 1f;
    }

    /// <summary>Composes a newly arrived (panDx, panDy, zoomFactor) step around <paramref name="cursor"/> onto an unconsumed accumulator.</summary>
    public static void Accumulate(
        ref float accPanX,
        ref float accPanY,
        ref float accZoom,
        float stepPanX,
        float stepPanY,
        float stepZoom,
        Vector2 cursor)
    {
        if (MathF.Abs(stepZoom - 1f) > 1e-5f)
        {
            // Applying ZoomAt(stepZoom, cursor) after Pan(accPan) scales the already-accumulated pan by stepZoom.
            accZoom = Math.Clamp(accZoom * stepZoom, 0.05f, 20f);
            accPanX = accPanX * stepZoom + stepPanX;
            accPanY = accPanY * stepZoom + stepPanY;
        }
        else
        {
            accPanX += stepPanX;
            accPanY += stepPanY;
        }
    }

    /// <summary>How many frames one touchpad step (one per refresh) is spread over, so that every frame above the refresh rate moves.</summary>
    public static int FramesPerStep(double targetFps, double refreshHz) =>
        targetFps > refreshHz && refreshHz > 1 ? (int)Math.Clamp(Math.Ceiling(targetFps / refreshHz - 0.05), 1, 8) : 1;

    /// <summary>
    /// Takes one of <paramref name="frames"/> equal shares out of the accumulator. Taking them all, each applied as ZoomAt then Pan,
    /// moves the view exactly as the whole step does.
    /// </summary>
    public static void TakeShare(ref float accPanX, ref float accPanY, ref float accZoom, int frames, out float panDx, out float panDy, out float zoomFactor)
    {
        if (frames <= 1)
        {
            (panDx, panDy, zoomFactor) = (accPanX, accPanY, accZoom);
            accPanX = accPanY = 0f;
            accZoom = 1f;
            return;
        }
        zoomFactor = MathF.Abs(accZoom - 1f) > 1e-6f ? MathF.Pow(accZoom, 1f / frames) : 1f;
        panDx = accPanX / frames;
        panDy = accPanY / frames;
        accZoom /= zoomFactor;
        accPanX -= panDx * accZoom; // the zoom still to come scales the pan already done
        accPanY -= panDy * accZoom;
    }
}

/// <summary>One axis of the canvas scrollbar (page coordinates).</summary>
public readonly record struct ScrollAxisState(bool Visible, double Minimum, double Maximum, double Value, double ViewportSize);

/// <summary>Horizontal and vertical scrollbar metrics plus page/content geometry for the canvas minimap.</summary>
public readonly record struct ScrollState(
    ScrollAxisState Horizontal,
    ScrollAxisState Vertical,
    RectF PageBounds = default,
    RectF ContentBounds = default,
    int SheetCount = 1,
    float SheetHeight = 0f,
    bool IsInfinite = false,
    float Zoom = 1f,
    long PageId = 0);

/// <summary>
/// Computes scrollbar ranges and thumb positions for both fixed sheets and infinite canvases.
/// On infinite canvases, the scrollable extent ratchets outward whenever the viewport or content approaches an edge
/// (paused while dragging a scrollbar thumb so the thumb tracks the pointer 1:1, then expanded on release).
/// </summary>
public static class CanvasScrollMath
{
    public static ScrollState Compute(
        PageLayout layout,
        RectF contentBounds,
        ViewState view,
        float viewportW,
        float viewportH,
        float margin,
        ref RectF infiniteExtent,
        bool lockExtent)
    {
        float zoom = float.IsFinite(view.Zoom) ? MathF.Max(view.Zoom, ViewController.MinZoom) : ViewController.MinZoom;
        var clampedView = new ViewState(zoom, view.OffsetX, view.OffsetY);
        var vis = clampedView.VisiblePageRect(MathF.Max(viewportW, 1f), MathF.Max(viewportH, 1f));

        if (layout.Mode == PageMode.Fixed)
        {
            infiniteExtent = RectF.Empty;
            var b = layout.Bounds;
            float m = margin / zoom;
            double minX = b.Left - m, maxX = Math.Max(minX, b.Right + m - vis.Width);
            double minY = b.Top - m, maxY = Math.Max(minY, b.Bottom + m - vis.Height);
            bool hVis = b.Width * zoom + 2f * margin > viewportW + 1f;
            bool vVis = b.Height * zoom + 2f * margin > viewportH + 1f;
            return new ScrollState(
                new ScrollAxisState(hVis, minX, maxX, Math.Clamp(vis.Left, minX, maxX), vis.Width),
                new ScrollAxisState(vVis, minY, maxY, Math.Clamp(vis.Top, minY, maxY), vis.Height),
                PageBounds: b,
                ContentBounds: contentBounds,
                SheetCount: Math.Max(1, layout.SheetCount),
                SheetHeight: layout.SheetHeight,
                IsInfinite: false,
                Zoom: zoom);
        }

        float padX = MathF.Max(vis.Width * 0.75f, 400f / zoom);
        float padY = MathF.Max(vis.Height * 0.75f, 400f / zoom);
        var core = contentBounds.IsEmpty ? vis : contentBounds.Union(vis);

        if (infiniteExtent.IsEmpty)
        {
            infiniteExtent = new RectF(core.Left - padX, core.Top - padY, core.Right + padX, core.Bottom + padY);
        }
        else if (!lockExtent)
        {
            float l = infiniteExtent.Left, t = infiniteExtent.Top, r = infiniteExtent.Right, b = infiniteExtent.Bottom;
            float threshX = padX * 0.35f, threshY = padY * 0.35f;
            if (core.Left - threshX < l) l = core.Left - padX;
            if (core.Right + threshX > r) r = core.Right + padX;
            if (core.Top - threshY < t) t = core.Top - padY;
            if (core.Bottom + threshY > b) b = core.Bottom + padY;
            infiniteExtent = new RectF(l, t, r, b);
        }

        double infMinX = infiniteExtent.Left, infMaxX = Math.Max(infMinX, infiniteExtent.Right - vis.Width);
        double infMinY = infiniteExtent.Top, infMaxY = Math.Max(infMinY, infiniteExtent.Bottom - vis.Height);
        return new ScrollState(
            new ScrollAxisState(true, infMinX, infMaxX, Math.Clamp(vis.Left, infMinX, infMaxX), vis.Width),
            new ScrollAxisState(true, infMinY, infMaxY, Math.Clamp(vis.Top, infMinY, infMaxY), vis.Height),
            PageBounds: RectF.Empty,
            ContentBounds: contentBounds,
            SheetCount: 1,
            SheetHeight: 0f,
            IsInfinite: true,
            Zoom: zoom);
    }
}
