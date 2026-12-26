using System;
using System.Numerics;
using System.Threading;
using Microsoft.UI.Dispatching;
using Nib.Core.Input;

namespace Nib.App.Ink;

/// <summary>
/// Precision Touchpad pan and pinch over the page. Windows runs the gesture itself in an <c>InteractionTracker</c>
/// (<see cref="Nib.App.Platform.TouchpadGestureBridge"/>, UI thread), the same way it drives Edge and XAML scrolling, so the
/// touchpad stream is never held back behind Nib. The bridge turns each tracker change into a (pan, zoom) step with
/// <see cref="TouchpadTrackerMath.ComputeStep"/>; steps are accumulated here under a lock and the ink thread applies
/// everything pending once per frame, 1:1 (ZoomAt first, then Pan, matching <see cref="TouchpadTrackerMath.Accumulate"/>).
/// The public methods may be called from any thread.
/// </summary>
internal sealed partial class InkEngine
{
    private volatile bool _touchpadActive;   // fingers down, or Windows' own fling running, on a tracker gesture
    private volatile bool _tpInertiaCancelled; // a pen or finger landed during the fling: ignore the rest of it
    private bool _touchpadZooming;           // ink thread
    private readonly object _tpGate = new();
    private float _tpPanX, _tpPanY, _tpZoom = 1f; // pending, under _tpGate
    private Vector2 _tpCursor;                    // zoom focal point of the pending step, under _tpGate
    private bool _tpHasPending;                   // under _tpGate (read without it as a hint)
    private int _tpWakeQueued;
    private int _tpGestures;
    private DispatcherQueueHandler? _tpWake;

    /// <summary>Set by the window: stops Windows' touchpad fling (called on the ink thread; the window marshals to the UI thread).</summary>
    public Action? CancelTouchpadInertiaRequested { get; set; }

    /// <summary>Touchpad gestures the page has received from Windows' tracker (debug overlay).</summary>
    public int TouchpadGestureCount => Volatile.Read(ref _tpGestures);

    private bool HasTouchpadPending => Volatile.Read(ref _tpHasPending);

    /// <summary>Fingers went down on the page (or Windows' fling started): the tracker owns the view until <see cref="TouchpadEnd"/>.</summary>
    public void TouchpadBegin()
    {
        _touchpadActive = true;
        _tpInertiaCancelled = false;
        Interlocked.Increment(ref _tpGestures);
        _ink.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            _inertia.Stop();
            _wheel.Stop();
            StopViewAnimation();
            _perf?.TouchpadMotion();
            RequestAnimationFrame(); // start the per-refresh frame loop now, so the first step doesn't wait for a cold pacer
        });
    }

    /// <summary>
    /// One tracker step: zoom by <paramref name="zoomFactor"/> around <paramref name="cursor"/> (page-panel DIPs), then pan by
    /// (<paramref name="panDx"/>, <paramref name="panDy"/>) DIPs. <paramref name="isInertia"/> marks steps of Windows' fling.
    /// </summary>
    public void TouchpadStep(float panDx, float panDy, float zoomFactor, Vector2 cursor, bool isInertia)
    {
        if (!float.IsFinite(panDx) || !float.IsFinite(panDy) || !float.IsFinite(zoomFactor) || zoomFactor <= 0f) return;
        if (isInertia && _tpInertiaCancelled) return;
        lock (_tpGate)
        {
            if (!_tpHasPending) _tpCursor = cursor;
            TouchpadTrackerMath.Accumulate(ref _tpPanX, ref _tpPanY, ref _tpZoom, panDx, panDy, zoomFactor, _tpCursor);
            _tpHasPending = true;
            _tpFrames = PresentsAtOnce && _touchpadActive ? TouchpadTrackerMath.FramesPerStep(TargetFps, _lastRefreshHz) : 1;
        }
        if (Interlocked.CompareExchange(ref _tpWakeQueued, 1, 0) == 0)
        {
            _tpWake ??= () =>
            {
                Volatile.Write(ref _tpWakeQueued, 0);
                _perf?.TouchpadMotion();
                // During a tracker gesture steps are applied only on pacer ticks (one frame per refresh, the latest state).
                // Drawing the moment a step arrived followed the UI thread's timing: two frames in some refreshes, none in others.
                if (_touchpadActive) RequestAnimationFrame();
                else RequestMotionFrame();
            };
            if (!_ink.TryEnqueue(DispatcherQueuePriority.High, _tpWake)) Volatile.Write(ref _tpWakeQueued, 0);
        }
    }

    /// <summary>The tracker came to rest (fingers lifted and the fling finished, or it was cancelled).</summary>
    public void TouchpadEnd()
    {
        _touchpadActive = false;
        _ink.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            if (StepTouchpadPending(all: true)) PostViewIfEditing();
            _touchpadZooming = false;
            ScheduleSettle();
            NotifyScrollState(force: true);
            RequestRender();
        });
    }

    /// <summary>Frames left to spread the pending steps over. Windows reports a touchpad once per refresh; faster frames would show no motion in between.</summary>
    private int _tpFrames = 1;

    /// <summary>Render-frame step (ink thread): applies the pending tracker steps, or this frame's share of them above the refresh rate.</summary>
    private bool StepTouchpadPending(bool all = false)
    {
        float dx, dy, zoom;
        Vector2 c;
        lock (_tpGate)
        {
            if (all && _tpBridged) _tpHasPending = true; // give back what was moved ahead
            if (!_tpHasPending) return false;
            _tpBridged = false;
            c = _tpCursor;
            int frames = all ? 1 : Math.Max(1, _tpFrames);
            TouchpadTrackerMath.TakeShare(ref _tpPanX, ref _tpPanY, ref _tpZoom, frames, out dx, out dy, out zoom);
            _tpFrames = frames - 1;
            _tpHasPending = frames > 1;
            _tpSteady = zoom == 1f && new Vector2(dx, dy) is var now && now.LengthSquared() >= 1f && Vector2.Dot(now, _tpShare) >= 0.8f * _tpShare.LengthSquared();
            _tpShare = zoom == 1f ? new Vector2(dx, dy) : default;
        }
        if (MathF.Abs(zoom - 1f) > 1e-6f)
        {
            _view.ZoomAt(zoom, c.X, c.Y);
            _lastZoomAnchor = c;
            _hasZoomAnchor = true;
            _touchpadZooming = true;
            ScheduleSettle();
        }
        if (dx != 0f || dy != 0f) _view.Pan(dx, dy);
        return true;
    }

    private Vector2 _tpShare;            // what the last frame moved
    private bool _tpSteady, _tpBridged;  // that was no slower than the one before; the view is one share ahead of the fingers

    /// <summary>
    /// Above the refresh rate Windows' next step sometimes comes just after the frame that needs it, which left that frame out. A
    /// steady scroll goes on for that one frame, and the step that follows is shortened by as much. False when there is nothing to bridge.
    /// </summary>
    private bool BridgeTouchpadStep()
    {
        if (!PresentsAtOnce) return false;
        lock (_tpGate)
        {
            if (_tpHasPending) return true;
            if (_tpBridged) { _tpHasPending = true; _tpFrames = 1; return true; } // no step came: back to where the fingers are
            if (!_tpSteady) return false;
            _tpSteady = false;
            var moved = TouchpadTrackerMath.PanBy(_view, _tpShare); // less than the share at the edge of the page
            if (moved == default) return false;
            _tpBridged = true;
            TouchpadTrackerMath.Accumulate(ref _tpPanX, ref _tpPanY, ref _tpZoom, -moved.X, -moved.Y, 1f, _tpCursor);
        }
        return true;
    }

    /// <summary>Pen or finger down on the page (ink thread): stop Windows' touchpad fling.</summary>
    private void StopTouchpadInertia()
    {
        if (!_touchpadActive) return;
        _tpInertiaCancelled = true;
        CancelTouchpadInertiaRequested?.Invoke();
    }
}
