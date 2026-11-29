using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.Interactions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Nib.App.Ink;
using Nib.App.Services;
using Nib.Core.Input;

namespace Nib.App.Platform;

/// <summary>
/// Hands Precision Touchpad pan and pinch over the page to Windows: an <see cref="InteractionTracker"/> with a
/// <see cref="VisualInteractionSource"/> in <see cref="VisualInteractionSourceRedirectionMode.CapableTouchpadOnly"/> mode on the
/// page surface. DWM then runs the gesture (and its fling) itself, as it does for Edge and XAML scrolling, instead of turning
/// it into a stream of synthesized wheel messages for Nib. Nothing is bound to a visual: the tracker's values are only read
/// back (<see cref="ValuesChanged"/>) and turned into page steps for the ink engine.
/// UI thread only. Needs <c>partial</c>: Native AOT (CsWinRT) generates the WinRT vtable for <see cref="IInteractionTrackerOwner"/>.
/// </summary>
internal sealed partial class TouchpadGestureBridge : IInteractionTrackerOwner, IDisposable
{
    // Travel either way from 0. The tracker goes back to 0 and scale 1 each time it rests, so float precision stays fine
    // (at 200 000 a float still resolves 1/64 DIP).
    private const float Range = 200_000f;

    private readonly InkEngine _engine;
    private readonly Func<Vector2?> _cursorInPanel;
    private InteractionTracker? _tracker;
    private VisualInteractionSource? _source;
    private Vector2 _lastPos;
    private float _lastScale = 1f;
    private Vector2 _cursor;
    private bool _interacting, _inInertia, _engineActive;
    private int _resetScaleId, _resetPosId, _cancelId;

    /// <param name="surface">The element over the page that the tracker listens on (it must be hit-testable).</param>
    /// <param name="cursorInPanel">The mouse cursor in page-panel DIPs, or null when unknown.</param>
    public TouchpadGestureBridge(UIElement surface, InkEngine engine, Func<Vector2?> cursorInPanel, bool inertia)
        : this(ElementCompositionPreview.GetElementVisual(surface), engine, cursorInPanel, inertia)
    {
    }

    /// <param name="visual">The composition visual the tracker hit-tests on. It needs content (a brush): Windows' touchpad hit test
    /// doesn't find XAML elements' own visuals.</param>
    public TouchpadGestureBridge(Visual visual, InkEngine engine, Func<Vector2?> cursorInPanel, bool inertia)
    {
        _engine = engine;
        _cursorInPanel = cursorInPanel;
        try
        {
            var tracker = InteractionTracker.CreateWithOwner(visual.Compositor, this);
            tracker.MinPosition = new Vector3(-Range, -Range, 0f);
            tracker.MaxPosition = new Vector3(Range, Range, 0f);
            tracker.MinScale = 0.05f;
            tracker.MaxScale = 20f;

            var source = VisualInteractionSource.Create(visual);
            source.ManipulationRedirectionMode = VisualInteractionSourceRedirectionMode.CapableTouchpadOnly;
            source.ScaleSourceMode = InteractionSourceMode.EnabledWithoutInertia;
            source.IsPositionXRailsEnabled = false;
            source.IsPositionYRailsEnabled = false;
            source.PositionXChainingMode = InteractionChainingMode.Never;
            source.PositionYChainingMode = InteractionChainingMode.Never;
            source.ScaleChainingMode = InteractionChainingMode.Never;
            tracker.InteractionSources.Add(source);

            _tracker = tracker;
            _source = source;
            SetInertiaEnabled(inertia);
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            Dispose();
        }
    }

    /// <summary>True when the tracker was created; false means touchpad input falls back to Windows' wheel messages.</summary>
    public bool IsActive => _tracker is not null;

    /// <summary>With canvas motion off, Windows doesn't fling the page after the fingers lift.</summary>
    public void SetInertiaEnabled(bool enabled)
    {
        if (_source is null) return;
        var mode = enabled ? InteractionSourceMode.EnabledWithInertia : InteractionSourceMode.EnabledWithoutInertia;
        _source.PositionXSourceMode = mode;
        _source.PositionYSourceMode = mode;
    }

    /// <summary>A pen or finger landed on the page: stop Windows' fling where it is.</summary>
    public void CancelInertia()
    {
        if (_tracker is null || !_inInertia || _interacting) return;
        _cancelId = _tracker.TryUpdatePositionBy(Vector3.Zero);
    }

    // ---- IInteractionTrackerOwner (called on the UI thread) ----

    public void InteractingStateEntered(InteractionTracker sender, InteractionTrackerInteractingStateEnteredArgs args)
    {
        _interacting = true;
        _inInertia = false;
        if (_cursorInPanel() is { } c) _cursor = c;
        BeginEngine();
    }

    public void InertiaStateEntered(InteractionTracker sender, InteractionTrackerInertiaStateEnteredArgs args)
    {
        _interacting = false;
        _inInertia = true;
        BeginEngine();
    }

    public void IdleStateEntered(InteractionTracker sender, InteractionTrackerIdleStateEnteredArgs args)
    {
        _interacting = false;
        _inInertia = false;
        if (_engineActive)
        {
            _engineActive = false;
            _engine.TouchpadEnd();
        }
        // Back to the middle of the range at scale 1, ready for the next gesture. Those changes are not page movement:
        // ValuesChanged only re-reads the tracker values for them (their request ids).
        if (MathF.Abs(_lastScale - 1f) > 1e-6f) _resetScaleId = sender.TryUpdateScale(1f, Vector3.Zero);
        if (_lastPos != Vector2.Zero) _resetPosId = sender.TryUpdatePosition(Vector3.Zero);
    }

    public void CustomAnimationStateEntered(InteractionTracker sender, InteractionTrackerCustomAnimationStateEnteredArgs args) { }

    public void RequestIgnored(InteractionTracker sender, InteractionTrackerRequestIgnoredArgs args) { }

    public void ValuesChanged(InteractionTracker sender, InteractionTrackerValuesChangedArgs args)
    {
        var pos = new Vector2(args.Position.X, args.Position.Y);
        float scale = args.Scale;
        int id = args.RequestId;
        bool ours = id != 0 && (id == _resetScaleId || id == _resetPosId || id == _cancelId);
        if (!ours && _engineActive &&
            TouchpadTrackerMath.ComputeStep(_lastPos, _lastScale, pos, scale, _cursor, out float dx, out float dy, out float zoom))
        {
            _engine.TouchpadStep(dx, dy, zoom, _cursor, _inInertia);
        }
        _lastPos = pos;
        _lastScale = scale;
    }

    private void BeginEngine()
    {
        if (_engineActive) return;
        _engineActive = true;
        _engine.TouchpadBegin();
    }

    public void Dispose()
    {
        if (_engineActive)
        {
            _engineActive = false;
            _engine.TouchpadEnd();
        }
        try
        {
            if (_tracker is not null && _source is not null) _tracker.InteractionSources.Remove(_source);
        }
        catch (Exception) { }
        try { _source?.Dispose(); } catch (Exception) { }
        try { _tracker?.Dispose(); } catch (Exception) { }
        _source = null;
        _tracker = null;
    }
}
