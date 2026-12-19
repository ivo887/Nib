using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Input;
using Nib.App.Platform;
using Nib.Core.Diagnostics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Windows.System;

namespace Nib.App.Ink;

/// <summary>Pointer handling. Every method here runs on the ink thread.</summary>
internal sealed partial class InkEngine
{
    private enum Mode { None, Ink, Erase, Lasso, MoveSelection, ScaleSelection, RotateSelection, InsertSpace, Gesture, MousePan, Checkbox, Crop, Tape, Ruler, NotePress }
    private enum SelectionHit { None, Move, Scale, Rotate }

    private Mode _mode;
    private uint _activePointer;
    private bool _activeIsPen, _activeIsTouch;
    private ulong _lastSampleTs;
    private Vector2 _pressScreen, _pressPage, _lastScreen, _lastEraserPage;
    private Vector2 _lastCursorScreen = new(400, 300);
    private float _eraserRadiusPage;
    private EraserMode _eraserMode;
    private Matrix3x2 _dragTransform = Matrix3x2.Identity;
    private Vector2 _selAnchor;
    private (long Id, int Paragraph) _pendingCheck;
    private bool _insertDecided, _insertVertical;
    private bool _dragMoved; // the selection was really dragged: without that, lifting is a tap on it
    private long _pressedNote;
    private Vector2 _gestureAt;
    private long _touchInkStartMs;
    private long _touchFirstHwMs;
    private long _lastTouchTapMs;
    private Vector2 _lastTouchTapPos;
    private long _touchSessionStartMs;
    private Vector2 _touchSessionStart;
    private int _touchSessionMax;
    private readonly HashSet<uint> _rejectedTouches = new();
    private readonly HashSet<uint> _gestureTouches = new();
    private readonly List<Stroke> _touched = new(16);
    private readonly List<Stroke> _removed = new(16);
    private readonly List<Stroke> _added = new(16);
    private readonly List<TextContainer> _textHits = new(8);
    private InputPoint[] _sampleBuf = new InputPoint[64];
    private readonly WetInk _wet = new();
    private bool _panModifierHeld, _hoverTailEraser, _inkIsShapeTool;
    private InputCursor? _cursorCross, _cursorArrow, _cursorIBeam, _cursorHand, _cursorBlank, _appliedCursor;
    private bool _blankCursorTried;
    private static readonly PointerSettings DefaultPointer = new();

    private static long NowMs => (long)PerfCounters.NowMs;
    private static long PointerTimeMs(InputPoint pt) => pt.Timestamp != 0 ? (long)(pt.Timestamp / 1000UL) : NowMs;

    // =====================================================================================
    // Pointer events
    // =====================================================================================

    // Input can start GPU work (a fresh wet layer, a snapped shape redrawn), which throws if the device was lost since the last
    // frame: those handlers recover instead of crashing. The filter costs nothing unless something is thrown.
    private void OnPointerPressed(InputPointerSource sender, PointerEventArgs args)
    {
        try { SignalBusy(); HandlePointerPressed(args, new InputPoint(args.CurrentPoint)); }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    private void OnPointerMoved(InputPointerSource sender, PointerEventArgs args)
    {
        try { HandlePointerMoved(args, new InputPoint(args.CurrentPoint), null); }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    // ---- Mouse (and the odd touch or pen), forwarded from XAML (the window's SurfaceHost) ----
    // A touch or pen that lands while the touchpad's hit-test sprite is on reaches XAML instead of this source; the window
    // forwards that one contact through the same methods (MainWindow.HandOffPenOrTouch).
    // The page's input source takes only pen and touch: with Mouse on it, it also takes the Precision Touchpad (a mouse-kind
    // pointer), and Windows can't hand two-finger pans to the InteractionTracker (TouchpadGestureBridge). So the window handles
    // mouse events in XAML and posts them here. A XAML PointerPoint can't be read on the ink thread (RPC_E_WRONG_THREAD, which
    // took the app down in the 20:55 build), so the window copies it first (InputPoint.Copy). The same handlers run with args == null.

    /// <summary>UI thread: a mouse button went down on the page (position relative to the page panel).</summary>
    public void MousePressed(InputPoint pt) => PostMouse(() => HandlePointerPressed(null, pt));

    /// <summary>UI thread: the mouse moved over the page or while captured; <paramref name="intermediates"/> are all samples since the last move.</summary>
    public void MouseMoved(InputPoint pt, InputPoint[] intermediates) => PostMouse(() => HandlePointerMoved(null, pt, intermediates));

    /// <summary>UI thread: the mouse button that started the interaction was released.</summary>
    public void MouseReleased(InputPoint pt, InputPoint[] intermediates) => PostMouse(() => HandlePointerReleased(null, pt, intermediates));

    public void MouseEntered(InputPoint pt) => PostMouse(() => HandlePointerEntered(pt));

    public void MouseExited(InputPoint pt) => PostMouse(() => HandlePointerExited(pt));

    /// <summary>UI thread: the window lost the mouse capture without a release (another window, a dialog).</summary>
    public void MouseCaptureLost(uint pointerId) => PostMouse(() => HandlePointerCaptureLost(pointerId));

    /// <summary>UI thread: a mouse wheel notch over the page (Ctrl zooms, Shift scrolls sideways).</summary>
    public void MouseWheel(InputPoint pt, VirtualKeyModifiers modifiers) => PostMouse(() => HandleWheelPoint(pt, modifiers));

    private int _inputErrors;

    /// <summary>Logs an unexpected input-handler exception: the first 10 per run, so a repeating one can't flood crash.log or stall the ink thread.</summary>
    private void LogInputError(Exception e)
    {
        if (System.Threading.Interlocked.Increment(ref _inputErrors) <= 10) Services.CrashLog.Write(e);
    }

    private void PostMouse(Action a) => _ink.TryEnqueue(() =>
    {
        try { a(); }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    });

    private void HandlePointerPressed(PointerEventArgs? args, InputPoint pt)
    {
        if (_page is null || _renderer is null || PageIsGone) return;
        Pressed?.Invoke();
        DrainCommits();
        var screen = new Vector2((float)pt.Position.X, (float)pt.Position.Y);
        _lastCursorScreen = screen;
        var pagePt = _view.State.ToPage(screen.X, screen.Y);
        long now = NowMs;
        long hwMs = PointerTimeMs(pt);
        _inertia.Stop();
        _wheel.Stop();
        StopViewAnimation();
        StopTouchpadInertia();
        if (args is not null) args.Handled = true;

        switch (pt.PointerDeviceType)
        {
            case PointerDeviceType.Pen:
            {
                _palm.PenSeen(now);
                // Re-reading the refresh rate and re-asserting the compositor boost are calls into DWM; they run right after
                // the next frame is presented instead of delaying the stroke's first frame (prediction starts with the first move).
                _penDownHousekeeping = true;
                if (_gestures.ContactCount > 0 || _mode == Mode.Gesture)
                {
                    _gestures.CancelAll();
                    _gestureTouches.Clear();
                    if (_mode == Mode.Gesture) _mode = Mode.None;
                }
                if (_mode == Mode.Ink && _activeIsTouch) CancelActiveInput(); // the pen always wins over a finger
                if (_mode != Mode.None) return;
                if (_panModifierHeld)
                {
                    _mode = Mode.MousePan;
                    _activePointer = pt.PointerId;
                    _lastScreen = screen;
                    ApplyCursorShape(Tool);
                    return;
                }
                var kind = Tool.Kind;
                if (pt.IsEraser || pt.IsInverted) kind = ToolKind.Eraser;
                else if (pt.IsBarrelButtonPressed)
                {
                    switch (Tool.Barrel)
                    {
                        case BarrelButtonAction.Eraser: kind = ToolKind.Eraser; break;
                        case BarrelButtonAction.Lasso: kind = ToolKind.Lasso; break;
                        case BarrelButtonAction.RightClick: RequestContextMenu(screen); return;
                    }
                }
                BeginTool(kind, pt, screen, pagePt, isPen: true, isTouch: false);
                break;
            }
            case PointerDeviceType.Touch:
            {
                // Windows reuses touch ids: a press for an id still recorded as down means its release never reached the page.
                // Drop the stale record, or that finger stays behind as a phantom the next gesture pinches against.
                _rejectedTouches.Remove(pt.PointerId);
                if (_gestureTouches.Remove(pt.PointerId))
                {
                    _gestures.Cancel(pt.PointerId);
                    if (_gestureTouches.Count == 0 && _mode == Mode.Gesture) { _gestures.CancelAll(); _mode = Mode.None; }
                }
                var cr = pt.ContactRect;
                if (_palm.ShouldRejectTouch(now, (float)cr.Width, (float)cr.Height) || (_mode != Mode.None && _mode != Mode.Gesture && !TouchUsesTool))
                {
                    _rejectedTouches.Add(pt.PointerId);
                    return;
                }
                if (RulerTouchDown(pt.PointerId, screen, now)) break;
                if (TouchUsesTool)
                {
                    // A second finger right after the first: it was the start of a pan/zoom, not a stroke (or an erase).
                    if (JustStarted(now))
                    {
                        _eraseQueue.Clear(); // nothing has been erased yet
                        uint first = _activePointer;
                        var firstPos = _lastScreen;
                        CancelActiveInput();
                        StartGesture(first, firstPos, now, _touchFirstHwMs);
                    }
                    else
                    {
                        _rejectedTouches.Add(pt.PointerId);
                        return;
                    }
                }
                bool uses = Tool.TouchDraws && Tool.Kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes or ToolKind.Eraser or ToolKind.Lasso or ToolKind.Tape;
                if (_mode == Mode.None && _gestures.ContactCount == 0 && (uses || TouchGrabs(screen, pagePt)))
                {
                    _touchInkStartMs = now;
                    _touchFirstHwMs = hwMs;
                    BeginTool(Tool.Kind, pt, screen, pagePt, isPen: false, isTouch: true);
                    break;
                }
                StartGesture(pt.PointerId, screen, now, hwMs);
                break;
            }
            default: // mouse
            {
                if (pt.IsRightButtonPressed) { RequestContextMenu(screen); return; }
                if ((pt.IsMiddleButtonPressed || _panModifierHeld) && _mode == Mode.None)
                {
                    _mode = Mode.MousePan;
                    _activePointer = pt.PointerId;
                    _lastScreen = screen;
                    if (_renderer.Hover is not null) _renderer.Hover = null;
                    ApplyCursorShape(Tool);
                    return;
                }
                if (_mode != Mode.None) return;
                BeginTool(Tool.Kind, pt, screen, pagePt, isPen: false, isTouch: false);
                break;
            }
        }
        MarkInput();
        RequestRender();
    }

    /// <summary>One finger works with the tool, or drags something; a second one can still turn that into a scroll or zoom.</summary>
    private bool TouchUsesTool => _activeIsTouch && _mode is Mode.Ink or Mode.Erase or Mode.Lasso or Mode.Tape or Mode.NotePress
        or Mode.MoveSelection or Mode.ScaleSelection or Mode.RotateSelection or Mode.Crop;

    private bool JustStarted(long now) => _mode switch
    {
        Mode.Erase => TouchEraseHeld(now),
        Mode.Ink => now - _touchInkStartMs < 180 || _processor.Count < 6,
        Mode.MoveSelection or Mode.ScaleSelection or Mode.RotateSelection => now - _touchInkStartMs < 180 || !_dragMoved,
        Mode.NotePress => true,
        _ => now - _touchInkStartMs < 180,
    };

    /// <summary>What is selected, a note under the Note tool and the picture being cropped follow the finger, also when fingers only scroll otherwise.</summary>
    private bool TouchGrabs(Vector2 screen, Vector2 pagePt)
    {
        if (_eyedropperArmed) return false;
        if (_renderer!.Cropping is { } crop) return crop.Bounds.Inflate(24f / MathF.Max(_view.State.Zoom, 0.01f)).Contains(pagePt.X, pagePt.Y);
        if (!_selection.IsEmpty && HitSelection(screen, 24f) != SelectionHit.None) return true;
        return Tool.Kind == ToolKind.Note && NoteUnder(pagePt) is not null;
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _touchHold;
    private uint _touchHoldId;

    /// <summary>A finger that rests on the page opens the menu of what is under it, like a right click.</summary>
    private void StartTouchHold(uint id)
    {
        if (_gestureTouches.Count > 0) { _touchHold?.Stop(); return; } // a second finger: scrolling or zooming
        if (_touchHold is null)
        {
            _touchHold = _ink.CreateTimer();
            _touchHold.IsRepeating = false;
            _touchHold.Interval = TimeSpan.FromMilliseconds(550);
            _touchHold.Tick += (_, _) =>
            {
                if (_mode != Mode.Gesture || _gestureTouches.Count != 1 || !_gestureTouches.Contains(_touchHoldId) || _gestures.IsManipulating
                    || Vector2.Distance(_gestureAt, _touchSessionStart) > 10f) return;
                _gestures.CancelAll();
                _gestureTouches.Clear();
                _mode = Mode.None;
                _rejectedTouches.Add(_touchHoldId); // lifting it does nothing more
                RequestContextMenu(_gestureAt);
                RequestRender();
            };
        }
        _touchHoldId = id;
        _touchHold.Stop();
        _touchHold.Start();
    }

    private void StartGesture(uint id, Vector2 screen, long now, long hwMs)
    {
        StartTouchHold(id);
        _gestureAt = screen;
        if (_gestureTouches.Count == 0)
        {
            if (_gestures.ContactCount > 0) _gestures.CancelAll(); // leftovers of a contact that vanished: start clean
            _touchSessionStartMs = now;
            _touchSessionStart = screen;
            _touchSessionMax = 0;
        }
        _mode = Mode.Gesture;
        _gestureTouches.Add(id);
        _touchSessionMax = Math.Max(_touchSessionMax, _gestureTouches.Count);
        _gestures.OneFingerPans = !Tool.TouchDraws;
        _gestures.Down(id, screen.X, screen.Y, hwMs);
    }

    private void HandlePointerMoved(PointerEventArgs? args, InputPoint pt, InputPoint[]? intermediates)
    {
        if (_page is null || _renderer is null) return;
        var screen = new Vector2((float)pt.Position.X, (float)pt.Position.Y);
        _lastCursorScreen = screen;
        if (args is not null) args.Handled = true;

        if (pt.PointerDeviceType == PointerDeviceType.Pen && !pt.IsInContact)
        {
            _palm.PenSeen(NowMs);
            _perf?.PenNear();
            if (_mode == Mode.None) UpdateHover(pt, screen);
            return;
        }
        if (pt.PointerDeviceType == PointerDeviceType.Touch && RulerTouchMove(pt.PointerId, screen)) return;
        if (pt.PointerDeviceType == PointerDeviceType.Touch && _gestureTouches.Contains(pt.PointerId))
        {
            _gestureAt = screen;
            _gestures.Move(pt.PointerId, screen.X, screen.Y, PointerTimeMs(pt));
            return;
        }
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && _mode == Mode.None)
        {
            if (Tool.Kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes or ToolKind.Eraser) UpdateHover(pt, screen);
            return;
        }
        if (pt.PointerId != _activePointer || _mode == Mode.None) return;

        var pagePt = _view.State.ToPage(screen.X, screen.Y);
        switch (_mode)
        {
            case Mode.Ink:
                ProcessSamples(args, intermediates);
                if (_snapped) { _latestPenPoint = null; _renderer.Predicted.Clear(); }
                else _latestPenPoint = pt.Native; // null for the mouse: the predictor only knows the page source's points
                if (_inkIsShapeTool || Tool.ShapeSnap) TrackHold(pagePt);
                if (Tool.Pointer?.ShowWhileDrawing == true) UpdateHover(pt, screen);
                MarkInput();
                break;
            case Mode.Erase:
                QueueEraseSamples(args, intermediates);
                QueueErase(pagePt);
                MarkInput();
                _lastScreen = screen;
                return;
            case Mode.Lasso:
                if (_renderer.Lasso.Count == 0 || Vector2.Distance(_renderer.Lasso[^1], pagePt) * _view.State.Zoom > 2f) _renderer.Lasso.Add(pagePt);
                break;
            case Mode.Crop:
                DragCrop(pagePt);
                break;
            case Mode.Tape:
                DragTape(pagePt);
                break;
            case Mode.Ruler:
                DragRuler(screen - _lastScreen);
                break;
            case Mode.MoveSelection:
            case Mode.ScaleSelection:
            case Mode.RotateSelection:
                if (!_dragMoved && Vector2.Distance(screen, _pressScreen) < 4f) break;
                _dragMoved = true;
                DragSelection(pagePt);
                break;
            case Mode.NotePress:
                if (Vector2.Distance(screen, _pressScreen) < 4f) break;
                if (_page.FindText(_pressedNote) is not { } pulled) { _mode = Mode.None; break; }
                SelectNote(pulled);
                BeginSelectionDrag(SelectionHit.Move, pagePt);
                _dragMoved = true;
                DragSelection(pagePt);
                break;
            case Mode.InsertSpace:
                DragInsertSpace(pagePt);
                break;
            case Mode.MousePan:
                _perf?.MotionActive();
                _view.Pan(screen.X - _lastScreen.X, screen.Y - _lastScreen.Y);
                PostViewIfEditing();
                NotifyScrollState();
                _lastScreen = screen;
                RequestMotionFrame();
                return;
            case Mode.Checkbox:
                if (Vector2.Distance(screen, _pressScreen) > 6) _mode = Mode.None;
                break;
        }
        _lastScreen = screen;
        // Pace continuous 133–240 Hz move streams to display VSync (pen-down and pen-up still present immediately).
        RequestPacedRender();
    }

    private void OnPointerReleased(InputPointerSource sender, PointerEventArgs args)
    {
        try
        {
            var pt = new InputPoint(args.CurrentPoint);
            HandlePointerReleased(args, pt, null);
            if (pt.PointerDeviceType == PointerDeviceType.Touch && _gestureTouches.Count == 0 && _mode == Mode.None) SignalIdle();
        }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    /// <summary>Ink thread: the last finger lifted, or the pen left hover range. The window may hand the touchpad its hit test back.</summary>
    public Action? PenTouchIdle { get; set; }

    /// <summary>
    /// Ink thread: a pen or finger is back on the page before the window gave the touchpad its hit test back. It has to wait again: given
    /// back in the middle of a stroke, the next stroke landed on the touchpad's sprite and could get lost.
    /// </summary>
    public Action? PenTouchBusy { get; set; }
    private bool _penTouchIdle;

    private void SignalIdle()
    {
        _penTouchIdle = true;
        PenTouchIdle?.Invoke();
    }

    private void SignalBusy()
    {
        if (!_penTouchIdle) return;
        _penTouchIdle = false;
        PenTouchBusy?.Invoke();
    }

    private void HandlePointerReleased(PointerEventArgs? args, InputPoint pt, InputPoint[]? intermediates)
    {
        if (_page is null || _renderer is null) return;
        var screen = new Vector2((float)pt.Position.X, (float)pt.Position.Y);
        long now = NowMs;
        if (args is not null) args.Handled = true;

        if (pt.PointerDeviceType == PointerDeviceType.Touch)
        {
            if (_rejectedTouches.Remove(pt.PointerId)) return;
            if (RulerTouchUp(pt.PointerId, screen)) return;
            if (_gestureTouches.Remove(pt.PointerId))
            {
                bool wasManipulating = _gestures.IsManipulating;
                _gestures.Up(pt.PointerId, screen.X, screen.Y, PointerTimeMs(pt));
                if (_gestureTouches.Count == 0)
                {
                    _mode = Mode.None;
                    if (!wasManipulating && _touchSessionMax == 1 && now - _touchSessionStartMs < 300 && Vector2.Distance(screen, _touchSessionStart) < 10)
                        OnSingleTap(screen, now);
                    if (!_inertia.IsActive) ScheduleSettle();
                }
                RequestRender();
                return;
            }
        }
        if (pt.PointerDeviceType == PointerDeviceType.Pen) _palm.PenSeen(now);
        if (pt.PointerId != _activePointer) return;

        var pagePt = _view.State.ToPage(screen.X, screen.Y);
        switch (_mode)
        {
            case Mode.Ink:
                ProcessSamples(args, intermediates);
                CommitInk();
                MarkInput();
                break;
            case Mode.Erase:
                QueueEraseSamples(args, intermediates);
                QueueErase(pagePt);
                FlushErase(final: true);
                _renderer.IsErasing = false;
                _page.Undo.EndGroup();
                break;
            case Mode.Lasso:
                FinishLasso();
                break;
            case Mode.Crop:
                DragCrop(pagePt);
                _cropPress = null;
                break;
            case Mode.Tape:
                FinishTape(pagePt);
                break;
            case Mode.Ruler:
                if (Vector2.Distance(screen, _pressScreen) < 5f) TapRuler(screen);
                break;
            case Mode.MoveSelection:
            case Mode.ScaleSelection:
            case Mode.RotateSelection:
            {
                bool tapped = !_dragMoved && _mode == Mode.MoveSelection;
                CommitSelectionDrag();
                if (tapped) TapSelection(pagePt);
                break;
            }
            case Mode.NotePress:
                if (_page.FindText(_pressedNote) is { } note) SelectNote(note);
                break;
            case Mode.InsertSpace:
                CommitInsertSpace();
                break;
            case Mode.Checkbox:
                ToggleCheckbox();
                break;
            case Mode.MousePan:
                ScheduleSettle();
                break;
        }
        bool wasPan = _mode == Mode.MousePan;
        _mode = Mode.None;
        if (wasPan) ApplyCursorShape(Tool);
        if (pt.PointerDeviceType is PointerDeviceType.Pen or PointerDeviceType.Mouse) UpdateHover(pt, screen);
        RequestRender();
    }

    private void OnPointerEntered(InputPointerSource sender, PointerEventArgs args)
    {
        try { SignalBusy(); HandlePointerEntered(new InputPoint(args.CurrentPoint)); }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    private void HandlePointerEntered(InputPoint pt)
    {
        _lastCursorScreen = new Vector2((float)pt.Position.X, (float)pt.Position.Y);
        if (pt.PointerDeviceType == PointerDeviceType.Pen)
        {
            _palm.PenSeen(NowMs);
            _perf?.PenNear(); // before the nib touches: high refresh and fast cores are ready for the first stroke
            // A pen arriving cancels any touch in progress (it is almost certainly the palm).
            if (_mode == Mode.Gesture) { _gestures.CancelAll(); _gestureTouches.Clear(); _mode = Mode.None; }
            if (_mode == Mode.None && !pt.IsInContact && _renderer is not null)
                UpdateHover(pt, new Vector2((float)pt.Position.X, (float)pt.Position.Y));
        }
        else if (pt.PointerDeviceType == PointerDeviceType.Mouse && _mode == Mode.None && _renderer is not null)
        {
            if (Tool.Kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes or ToolKind.Eraser)
                UpdateHover(pt, new Vector2((float)pt.Position.X, (float)pt.Position.Y));
        }
    }

    private void OnPointerExited(InputPointerSource sender, PointerEventArgs args)
    {
        try
        {
            var pt = new InputPoint(args.CurrentPoint);
            HandlePointerExited(pt);
            if (pt.PointerDeviceType == PointerDeviceType.Pen && !pt.IsInContact) SignalIdle();
        }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    private void HandlePointerExited(InputPoint pt)
    {
        if (_hoverTailEraser) { _hoverTailEraser = false; ApplyCursorShape(Tool); }
        if (pt.PointerDeviceType == PointerDeviceType.Pen && !pt.IsInContact)
        {
            _palm.PenLeft(NowMs);
            _perf?.PenAway();
            if (_renderer is not null && _renderer.Hover is not null) { _renderer.Hover = null; RequestRender(); }
        }
        else if (pt.PointerDeviceType == PointerDeviceType.Mouse && _mode == Mode.None && _renderer is not null)
        {
            if (_renderer.Hover is not null) { _renderer.Hover = null; RequestRender(); }
        }
    }

    /// <summary>Capture lost, or the pointer was routed to another input source: no release will reach the page for it.</summary>
    private void OnPointerCaptureLost(InputPointerSource sender, PointerEventArgs args)
    {
        try { HandlePointerCaptureLost(args.CurrentPoint.PointerId); }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    private void HandlePointerCaptureLost(uint id)
    {
        _rejectedTouches.Remove(id);
        _rulerTouches.Remove(id);
        if (_gestureTouches.Remove(id))
        {
            // The recognizer must forget it too: left there, the next finger would pinch against its last position.
            _gestures.Cancel(id);
            if (_gestureTouches.Count == 0) { _gestures.CancelAll(); _mode = Mode.None; }
            return;
        }
        if (id != _activePointer) return;
        bool wasPan = _mode == Mode.MousePan;
        if (_mode == Mode.Ink) CommitInk(); // never lose ink that was already written
        else CancelActiveInput();
        _mode = Mode.None;
        if (wasPan) ApplyCursorShape(Tool);
        RequestRender();
    }

    private void OnPointerWheelChanged(InputPointerSource sender, PointerEventArgs args)
    {
        try { if (HandleWheelPoint(new InputPoint(args.CurrentPoint), args.KeyModifiers)) args.Handled = true; }
        catch (Exception e) when (DeviceLost(e)) { }
        catch (Exception e) { LogInputError(e); } // an input event must never take the app down
    }

    /// <summary>A wheel event from the page source or from XAML. False when it carried no wheel delta.</summary>
    private bool HandleWheelPoint(InputPoint pt, VirtualKeyModifiers modifiers)
    {
        int delta = pt.MouseWheelDelta;
        if (delta == 0) return false;
        // While Windows' touchpad tracker drives the page, any wheel input it still synthesizes for the same gesture is a duplicate.
        if (_touchpadActive) return true;
        HandleWheel(delta, pt.IsHorizontalMouseWheel,
            (modifiers & VirtualKeyModifiers.Control) != 0,
            (modifiers & VirtualKeyModifiers.Shift) != 0,
            new Vector2((float)pt.Position.X, (float)pt.Position.Y), PointerTimeMs(pt), pt.Timestamp);
        return true;
    }


    private void HandleWheel(int delta, bool horiz, bool ctrl, bool shift, Vector2 screen, long timeMs, ulong hwTimestampUs)
    {
        if (_page is null || _renderer is null || delta == 0) return;
        _lastCursorScreen = screen;

        if (!ctrl && !horiz && RulerWheel(screen, delta, shift)) return;
        _inertia.Stop();
        StopViewAnimation();
        _perf?.MotionActive();
        if (ctrl)
        {
            _lastZoomAnchor = screen;
            _hasZoomAnchor = true;
        }
        bool starting = !_wheel.IsActive;
        _wheel.OnWheel(delta, horiz, ctrl, shift, screen.X, screen.Y, timeMs, _canvasMotionEnabled);
        if (starting) _lastAnimTicks = 0;
        if (ctrl) ScheduleSettle();
        RequestMotionFrame();
    }

    // =====================================================================================
    // Tools
    // =====================================================================================

    private void BeginTool(ToolKind kind, InputPoint pt, Vector2 screen, Vector2 pagePt, bool isPen, bool isTouch)
    {
        _activePointer = pt.PointerId;
        _activeIsPen = isPen;
        _activeIsTouch = isTouch;
        _pressScreen = _lastScreen = screen;
        _pressPage = pagePt;
        _lastPagePoint = pagePt;
        if (_editingId != 0 && kind != ToolKind.Text) _host.Post(_ui, h => h.OnTextCommitRequested());
        if (_eyedropperArmed && kind != ToolKind.Eraser) { FillOrPickAt(pagePt); return; } // a tap picks a color, any tool
        bool keepDrawingHover = kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes && Tool.Pointer?.ShowWhileDrawing == true;
        if (_renderer!.Hover is not null && kind != ToolKind.Eraser && !keepDrawingHover) _renderer.Hover = null;

        if (_renderer.Cropping is not null) { PressWhileCropping(screen, pagePt); return; }
        if (PressRuler(kind, screen)) return;

        if (kind != ToolKind.Eraser && HitCheckbox(pagePt, out long tid, out int para))
        {
            _mode = Mode.Checkbox;
            _pendingCheck = (tid, para);
            return;
        }

        if (!_selection.IsEmpty)
        {
            var hit = HitSelection(screen, isTouch ? 24f : 14f);
            if (hit != SelectionHit.None)
            {
                BeginSelectionDrag(hit, pagePt);
                return;
            }
            ClearSelection();
            if (kind == ToolKind.Note && NoteUnder(pagePt) is null) return; // a tap beside the selected note only lets go of it
        }

        switch (kind)
        {
            case ToolKind.Pen:
            case ToolKind.Highlighter:
            case ToolKind.Shapes:
                BeginInk(kind, pt, pagePt, isPen);
                break;
            case ToolKind.Eraser:
                BeginErase(pagePt);
                break;
            case ToolKind.Lasso:
                _mode = Mode.Lasso;
                _renderer.Lasso.Clear();
                _renderer.Lasso.Add(pagePt);
                break;
            case ToolKind.InsertSpace:
                _mode = Mode.InsertSpace;
                _insertDecided = false;
                _insertVertical = true;
                _renderer.InsertSpaceAt = pagePt.Y;
                _renderer.InsertSpaceVertical = true;
                _renderer.InsertSpaceDelta = 0;
                break;
            case ToolKind.Text:
                EditOrCreateTextAt(pagePt);
                break;
            case ToolKind.Fill:
                FillOrPickAt(pagePt); // a tap: nothing follows on move or release
                break;
            case ToolKind.Note:
                if (NoteUnder(pagePt) is { } note) { _mode = Mode.NotePress; _pressedNote = note.Id; } // a drag moves it, a tap selects it
                else NoteAt(pagePt);
                break;
            case ToolKind.Tape:
                if (CanWriteHere()) _mode = Mode.Tape;
                break;
        }
    }

    private void OnToolKindChanged(ToolKind kind)
    {
        if (kind is not (ToolKind.Text or ToolKind.Note) && _editingId != 0) _host.Post(_ui, h => h.OnTextCommitRequested());
        if (kind != ToolKind.Lasso) ClearSelection();
        _eyedropperArmed = false; // the window arms it again after a tool switch it makes itself
        if (_renderer is not null) _renderer.Hover = null;
        ApplyCursorShape(Tool);
        RequestRender();
    }

    /// <summary>
    /// Sets the page's WinUI 3 <see cref="InputCursor"/> directly on the independent input source. Uses a transparent custom
    /// cursor when hidden or when Nib draws its own hover pointer, so the toolbar, menus and other apps always keep their cursor.
    /// </summary>
    private void ApplyCursorShape(ToolState tool)
    {
        if (_input is null) return;
        InputCursor desired;
        Shell.CanvasCursorKind kind;
        if (_panModifierHeld || _mode == Mode.MousePan)
        {
            desired = _cursorHand ??= InputSystemCursor.Create(InputSystemCursorShape.Hand);
            kind = Shell.CanvasCursorKind.Hand;
        }
        else if (tool.Kind == ToolKind.Text)
        {
            desired = _cursorIBeam ??= InputSystemCursor.Create(InputSystemCursorShape.IBeam);
            kind = Shell.CanvasCursorKind.IBeam;
        }
        else
        {
            var p = tool.Pointer ?? DefaultPointer;
            bool nibDrawsPointer = _hoverTailEraser
                || tool.Kind == ToolKind.Eraser
                || (tool.Kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes && p.Style != PointerStyle.None);
            bool hide = p.SystemCursor == SystemCursorMode.Hidden
                || (p.SystemCursor == SystemCursorMode.Auto && nibDrawsPointer);
            if (hide)
            {
                if (!_blankCursorTried)
                {
                    _blankCursorTried = true;
                    _cursorBlank = Platform.CursorHider.CreateBlankCursor();
                }
                desired = _cursorBlank ?? (_cursorCross ??= InputSystemCursor.Create(InputSystemCursorShape.Cross));
                kind = Shell.CanvasCursorKind.Blank;
            }
            else if (p.SystemCursor == SystemCursorMode.Arrow)
            {
                desired = _cursorArrow ??= InputSystemCursor.Create(InputSystemCursorShape.Arrow);
                kind = Shell.CanvasCursorKind.Arrow;
            }
            else
            {
                desired = _cursorCross ??= InputSystemCursor.Create(InputSystemCursorShape.Cross);
                kind = Shell.CanvasCursorKind.Cross;
            }
        }
        if (!ReferenceEquals(_appliedCursor, desired))
        {
            _appliedCursor = desired;
            _input.Cursor = desired; // pen and touch (the page's input source)
        }
        if (_appliedCursorKind != kind)
        {
            _appliedCursorKind = kind;
            CursorKindChanged?.Invoke(kind); // the mouse: the window sets it on SurfaceHost
        }
    }

    private Shell.CanvasCursorKind? _appliedCursorKind;

    /// <summary>Called on the ink thread when the page wants another mouse cursor; the window marshals it to the UI thread.</summary>
    public Action<Shell.CanvasCursorKind>? CursorKindChanged { get; set; }

    private void DisposeCursors()
    {
        _appliedCursor = null;
        _cursorCross?.Dispose(); _cursorCross = null;
        _cursorArrow?.Dispose(); _cursorArrow = null;
        _cursorIBeam?.Dispose(); _cursorIBeam = null;
        _cursorHand?.Dispose(); _cursorHand = null;
        _cursorBlank?.Dispose(); _cursorBlank = null;
    }

    // ---- ink ----

    private static readonly TiltSettings DefaultTilt = new();

    private void RecordTilt(float rawX, float rawY, float appX, float appY, string source)
    {
        _tiltRawX = rawX; _tiltRawY = rawY;
        _tiltAppX = appX; _tiltAppY = appY;
        System.Threading.Volatile.Write(ref _tiltSource, source);
    }

    private RawSample ToRaw(InputPoint p, ref bool didFallback, ref (float TiltX, float TiltY, float Twist, string Source) cachedFallback)
    {
        var page = _view.State.ToPage((float)p.Position.X, (float)p.Position.Y);
        bool pen = p.PointerDeviceType == PointerDeviceType.Pen;
        float tx = 0f, ty = 0f, twist = -1f;
        if (pen)
        {
            var (rawX, rawY, rawTwist, source) = p.ReadTilt(ref didFallback, ref cachedFallback);
            (tx, ty) = (Tool.Tilt ?? DefaultTilt).Apply(rawX, rawY);
            twist = rawTwist;
            RecordTilt(rawX, rawY, tx, ty, source);
        }
        if (_ruled) page = Nib.Core.Input.Ruler.Project(page, _ruledAt, _ruledAlong);
        return new RawSample(page.X, page.Y, pen ? p.Pressure : 0.5f, tx, ty, twist, p.Timestamp);
    }

    private void BeginInk(ToolKind kind, InputPoint pt, Vector2 pagePt, bool isPen)
    {
        if (!CanWriteHere()) return;
        var tool = Tool;
        _inkIsShapeTool = kind == ToolKind.Shapes;
        var preset = kind == ToolKind.Highlighter ? tool.Highlighter : tool.Pen;
        BeginRuled(_pressScreen, preset.Width);
        bool didFallback = false;
        (float, float, float, string) cachedFallback = default;
        var raw = ToRaw(pt, ref didFallback, ref cachedFallback);
        if (isPen && raw.Pressure > 0 && raw.Pressure != 0.5f) _penPressureKnown = true;
        var flags = InkProcessor.BaseFlagsFor(isPen, _penPressureKnown, raw.Pressure);
        _processor.Begin(raw, preset.Stabilizer, flags);
        _lastSampleTs = pt.Timestamp;
        _latestPenPoint = null;
        _wet.Kind = preset.Kind;
        _wet.Color = preset.Color;
        _wet.Width = preset.Width;
        _wet.Dynamics = preset.Dynamics;
        _wet.Flags = _processor.Flags;
        _renderer!.BeginWet(_wet);
        _mode = Mode.Ink;
        // Pointer shows only while hovering unless the user wants it while drawing too.
        if (tool.Pointer?.ShowWhileDrawing == true) UpdateHover(pt, _pressScreen);
        else _renderer.Hover = null;
        _snapped = false; _snapFailed = false;
        if ((_inkIsShapeTool || tool.ShapeSnap) && !_ruled)
        {
            _holdAnchor = pagePt;
            _lastMoveTicks = Stopwatch.GetTimestamp();
            _holdTimer?.Start();
        }
    }

    /// <summary>Feeds every hardware sample since the last event (coalesced points included), oldest first.</summary>
    private void ProcessSamples(PointerEventArgs? args, InputPoint[]? xamlPoints)
    {
        int n;
        if (args is not null)
        {
            var points = args.GetIntermediatePoints();
            n = points.Count;
            if (n == 0) return;
            if (_sampleBuf.Length < n) _sampleBuf = new InputPoint[n * 2];
            for (int i = 0; i < n; i++) _sampleBuf[i] = new InputPoint(points[i]);
        }
        else
        {
            if (xamlPoints is null || xamlPoints.Length == 0) return;
            n = xamlPoints.Length;
            if (_sampleBuf.Length < n) _sampleBuf = new InputPoint[n * 2];
            Array.Copy(xamlPoints, _sampleBuf, n);
        }
        // GetIntermediatePoints() arrives newest-first from WinUI; reverse in place so insertion sort is O(n).
        if (n > 1 && _sampleBuf[0].Timestamp > _sampleBuf[n - 1].Timestamp) Array.Reverse(_sampleBuf, 0, n);
        for (int i = 1; i < n; i++)
        {
            var v = _sampleBuf[i];
            int j = i - 1;
            while (j >= 0 && _sampleBuf[j].Timestamp > v.Timestamp) { _sampleBuf[j + 1] = _sampleBuf[j]; j--; }
            _sampleBuf[j + 1] = v;
        }
        bool didFallback = false;
        (float, float, float, string) cachedFallback = default;
        for (int i = 0; i < n; i++)
        {
            var p = _sampleBuf[i];
            if (p.Timestamp <= _lastSampleTs) continue;
            _lastSampleTs = p.Timestamp;
            _processor.Add(ToRaw(p, ref didFallback, ref cachedFallback));
        }
        Array.Clear(_sampleBuf, 0, n);
        _wet.Flags = _processor.Flags;
    }

    private void UpdatePrediction(PointerPoint current)
    {
        var predicted = _renderer!.Predicted;
        predicted.Clear();
        if (_predictor is null || _predictionMs <= 0) return;
        var list = _predictor.GetPredictedPoints(current);
        if (list is null || list.Length == 0) return;
        int n = list.Length;
        Span<Vector2> raw = n <= 16 ? stackalloc Vector2[n] : new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            raw[i] = _view.State.ToPage((float)list[i].Position.X, (float)list[i].Position.Y);
            if (_ruled) raw[i] = Nib.Core.Input.Ruler.Project(raw[i], _ruledAt, _ruledAlong);
        }
        float maxReach = 64f / MathF.Max(_view.State.Zoom, 0.1f);
        WetStrokeGeometryBuilder.FilterPredictedPoints(_processor.PointSpan, raw, maxReach, predicted);
    }

    // ---- shape snapping: hold the pen still at the end of a stroke ----

    private long _lastMoveTicks;
    private Vector2 _holdAnchor, _snapStart, _snapEnd;
    private bool _snapped, _snapFailed;
    private ShapeKind _snapKind;
    private LineEnds _snapEnds;

    /// <summary>Called on every move while inking: restarts the hold clock when the pen really moved, or drags a snapped line's end.</summary>
    private void TrackHold(Vector2 pagePt)
    {
        if (_snapped)
        {
            if (_snapKind is ShapeKind.Line or ShapeKind.Arrow) FollowSnappedLine(pagePt);
            return;
        }
        if (Vector2.Distance(pagePt, _holdAnchor) * _view.State.Zoom > 3f)
        {
            _holdAnchor = pagePt;
            _lastMoveTicks = Stopwatch.GetTimestamp();
            _snapFailed = false;
        }
    }

    private void OnHoldTick()
    {
        if (_mode != Mode.Ink || !_processor.IsActive) { _holdTimer?.Stop(); return; }
        if (_snapped || _snapFailed) return;
        var tool = Tool;
        if (!_inkIsShapeTool && !tool.ShapeSnap) return;
        double holdMs = _inkIsShapeTool ? Math.Min(Math.Clamp(tool.ShapeHoldMs, 250, 2500), 320) : Math.Clamp(tool.ShapeHoldMs, 250, 2500);
        double restedMs = (Stopwatch.GetTimestamp() - _lastMoveTicks) * 1000.0 / Stopwatch.Frequency;
        if (restedMs < holdMs) return;
        try { TrySnap(tool); }
        catch (Exception e) when (DeviceLost(e)) { }
    }

    private void TrySnap(ToolState tool)
    {
        var shape = ShapeRecognizer.Recognize(_processor.PointSpan, tool.SnapLineAngles && !_ruled);
        if (!shape.IsShape) { _snapFailed = true; return; }
        _snapStart = shape.Vertices[0];
        _snapEnd = shape.Vertices[^1];
        _snapEnds = LineEnds.None;
        if (shape.Kind == ShapeKind.Arrow) _snapEnds = LineEnds.End;
        if (_inkIsShapeTool && shape.Kind is ShapeKind.Line or ShapeKind.Arrow && tool.LineEnds > _snapEnds) _snapEnds = tool.LineEnds;
        // The chosen ends also go on arcs, curves and angles.
        var ends = shape.Kind == ShapeKind.CurvedArrow ? LineEnds.End : LineEnds.None;
        if (_inkIsShapeTool && shape.Kind is ShapeKind.CurvedArrow or ShapeKind.Arc or ShapeKind.Curve or ShapeKind.Angle && tool.LineEnds > ends) ends = tool.LineEnds;
        if (ends != LineEnds.None) shape = new ShapeResult(ShapeKind.CurvedArrow, ShapeRecognizer.WithHeads(shape.Vertices, ends, _wet.Width), false);
        if (_snapEnds != LineEnds.None) shape = new ShapeResult(ShapeKind.Arrow, ShapeRecognizer.LinePath(_snapStart, _snapEnd, _snapEnds, _wet.Width), false);
        var ink = ShapeRecognizer.ToInkPoints(shape, _processor.PointSpan);
        _processor.ReplacePoints(ink);
        _snapped = true;
        _snapKind = shape.Kind;
        RedrawWetStroke();
        string name = ShapeRecognizer.NameOf(shape.Kind);
        _host.Post(_ui, h => h.OnStatus(name));
    }

    /// <summary>A snapped line keeps following the pen (with angle snapping) until it lifts, so its length can still be adjusted.</summary>
    private void FollowSnappedLine(Vector2 pagePt)
    {
        var end = ShapeRecognizer.SnapEndpoint(_snapStart, pagePt, Tool.SnapLineAngles);
        if (Vector2.DistanceSquared(end, _snapEnd) < 0.25f) return;
        _snapEnd = end;
        var line = new ShapeResult(_snapKind, ShapeRecognizer.LinePath(_snapStart, end, _snapEnds, _wet.Width), false);
        _processor.ReplacePoints(ShapeRecognizer.ToInkPoints(line, _processor.PointSpan));
        RedrawWetStroke();
    }

    /// <summary>The wet layer draws incrementally; after the points were replaced it has to start over.</summary>
    private void RedrawWetStroke()
    {
        _renderer!.Predicted.Clear();
        _renderer.BeginWet(_wet);
        RequestRender();
    }

    private void CommitInk()
    {
        _holdTimer?.Stop();
        _latestPenPoint = null;
        bool wasSnapped = _snapped;
        bool wasShapeTool = _inkIsShapeTool;
        _snapped = false;
        if (_page is null || _renderer is null || !_processor.IsActive) { _inkIsShapeTool = _ruled = false; return; }
        if (wasShapeTool && !wasSnapped && _processor.Count >= 4) TrySnap(Tool);
        _inkIsShapeTool = _ruled = false;
        bool snappedShape = wasShapeTool && (wasSnapped || _snapped);
        _snapped = false;
        var pts = _processor.End();
        if (IsTap(pts) && ToggleTapeAt(new Vector2(pts[0].X, pts[0].Y))) { _renderer.EndWet(); return; } // a tap with the pen lifts tape, like a finger
        var stroke = new Stroke(IdGenerator.Next(), _page.NextZ(), _wet.Kind, _wet.Color, _wet.Width, _wet.Dynamics, _processor.Flags, pts) { Layer = _page.ActiveLayer };
        var shapeFill = snappedShape ? ShapeFillFor(_page, _snapKind, stroke, Tool)?.WithLayer(_page.ActiveLayer) : null;
        _lastPagePoint = new Vector2(pts[^1].X, pts[^1].Y + 24);
        // Turning the stroke into tessellated geometry costs 1-10 ms, which would make the pen-up frame late. A worker does
        // it while the wet ink stays on screen; then, in one frame, the wet layer goes and the stroke joins the page and
        // the tiles (no flicker). Anything that touches the page before that calls DrainCommits() first.
        _renderer.Predicted.Clear();
        var commit = new PendingCommit(_page, stroke) { Fill = shapeFill };
        _commits.Add(commit);
        _renderer.PrepareAsync(stroke, () => FinishCommit(commit));
    }

    private bool IsTap(InkPoint[] pts)
    {
        float reach = 0f;
        foreach (var p in pts) reach = MathF.Max(reach, MathF.Max(MathF.Abs(p.X - pts[0].X), MathF.Abs(p.Y - pts[0].Y)));
        return reach * _view.State.Zoom < 4f;
    }

    private sealed class PendingCommit
    {
        public readonly Page Page;
        public readonly Stroke Stroke;
        /// <summary>A filled shape's fill, added in the same undo step as its outline.</summary>
        public Stroke? Fill;
        public bool Done;
        public PendingCommit(Page page, Stroke stroke) { Page = page; Stroke = stroke; }
    }

    private readonly List<PendingCommit> _commits = new(2);

    private void FinishCommit(PendingCommit c)
    {
        if (c.Done) return;
        c.Done = true;
        _commits.Remove(c);
        if (_renderer is null) return;
        if (_mode != Mode.Ink) _renderer.EndWet();
        c.Page.Execute(c.Fill is null ? StrokesCommand.Add(c.Stroke) : new StrokesCommand("Shape", null, new[] { c.Fill, c.Stroke }));
        RequestRender();
        NotifyScrollState();
    }

    /// <summary>Completes strokes still being prepared (a few ms at most), so the page is whole before it is read or changed.</summary>
    private void DrainCommits()
    {
        while (_commits.Count > 0) FinishCommit(_commits[0]);
    }

    // ---- erasers ----

    private void BeginErase(Vector2 pagePt)
    {
        _mode = Mode.Erase;
        _eraserMode = Tool.EraserMode;
        _eraseTape = TapeAt(pagePt) is not null;
        _eraserRadiusPage = Tool.EraserSizeDips * 0.5f / _view.State.Zoom;
        _lastEraserPage = pagePt;
        _page!.Undo.BeginGroup("Erase");
        _renderer!.IsErasing = true;
        _renderer.HoverEraser = true;
        _renderer.EraserRadiusDips = Tool.EraserSizeDips * 0.5f;
        _eraseQueue.Clear();
        _eraseQueue.Add(pagePt);
        _renderer.Hover = pagePt;
        RequestRender();
    }

    // ---- erasing: positions are queued as they arrive and applied once per VSync frame ----
    //
    // A pen reports 133-240 times a second. Cutting and repainting for every report caused swap-chain stalls,
    // dropped frames and heavy battery drain. Each report queues a position (skipping sub-pixel jitter) and paces
    // rendering cleanly to the display refresh; the frame applies the whole sweep as ONE edit.

    private readonly List<Vector2> _eraseQueue = new(32);
    private bool _eraseTape; // this sweep started on a strip of tape

    /// <summary>
    /// The positions Windows merged into this event, oldest first: without them a fast curved sweep is cut short to a straight
    /// line between two frames and leaves ink it passed over.
    /// </summary>
    private void QueueEraseSamples(PointerEventArgs? args, InputPoint[]? xamlPoints)
    {
        var native = args?.GetIntermediatePoints();
        int n = native?.Count ?? xamlPoints?.Length ?? 0;
        if (n < 2) return;
        InputPoint At(int i) => native is not null ? new InputPoint(native[i]) : xamlPoints![i];
        bool newestFirst = At(0).Timestamp > At(n - 1).Timestamp;
        for (int i = 0; i < n; i++)
        {
            var p = At(newestFirst ? n - 1 - i : i);
            QueueErase(_view.State.ToPage((float)p.Position.X, (float)p.Position.Y));
        }
    }

    private void QueueErase(Vector2 pagePt)
    {
        float minStep = 0.5f / MathF.Max(_view.State.Zoom, 0.1f);
        if (_eraseQueue.Count == 0 || Vector2.DistanceSquared(_eraseQueue[^1], pagePt) >= minStep * minStep)
            _eraseQueue.Add(pagePt);
        _renderer!.Hover = pagePt;
        RequestPacedRender();
    }

    /// <summary>
    /// A finger has only just started erasing. Until it is clear that no second finger follows (two fingers scroll, zoom and
    /// undo), positions are only collected, so scrolling with the eraser selected never takes ink with it.
    /// </summary>
    private bool TouchEraseHeld(long now) => _mode == Mode.Erase && _activeIsTouch && now - _touchInkStartMs < 120;

    private void FlushErase(bool final = false)
    {
        if (_eraseQueue.Count == 0 || _page is null) return;
        if (!final && TouchEraseHeld(NowMs)) { RequestPacedRender(); return; }
        var page = _page;
        page.BeginBatch();
        RectF dirty = RectF.Empty;
        bool any = false;
        float minSweep2 = (0.75f / MathF.Max(_view.State.Zoom, 0.1f));
        minSweep2 *= minSweep2;
        int lastIdx = _eraseQueue.Count - 1;
        for (int q = 0; q <= lastIdx; q++)
        {
            var pagePt = _eraseQueue[q];
            // Coalesce sub-pixel intermediate reports within the same frame so we never re-cut the same stroke 4× per VBlank.
            if (q < lastIdx && Vector2.DistanceSquared(_lastEraserPage, pagePt) < minSweep2) continue;
            _touched.Clear();
            _eraser.FindTouched(page, _lastEraserPage.X, _lastEraserPage.Y, pagePt.X, pagePt.Y, _eraserRadiusPage, _touched);
            if (_eraseTape) _touched.RemoveAll(static s => !s.IsTape); // rubbing off tape leaves what it covers alone
            if (_touched.Count > 0)
            {
                float extent = 0f;
                for (int i = 0; i < _touched.Count; i++) extent = MathF.Max(extent, NibModel.MaxExtent(_touched[i].Kind, _touched[i].Width));
                var swept = new RectF(MathF.Min(_lastEraserPage.X, pagePt.X), MathF.Min(_lastEraserPage.Y, pagePt.Y),
                    MathF.Max(_lastEraserPage.X, pagePt.X), MathF.Max(_lastEraserPage.Y, pagePt.Y)).Inflate(_eraserRadiusPage + extent + 2f);
                dirty = any ? dirty.Union(swept) : swept;
                any = true;

                if (_eraserMode == EraserMode.Stroke)
                {
                    // Whole strokes are removed, so tiles covering their full bounds (not just the eraser sweep) must repaint.
                    for (int i = 0; i < _touched.Count; i++) dirty = dirty.Union(_touched[i].Bounds);
                    page.BatchReplaceStrokes(_touched, null);
                }
                else
                {
                    _removed.Clear();
                    _added.Clear();
                    foreach (var s in _touched)
                    {
                        var pieces = _eraser.Cut(s, _lastEraserPage.X, _lastEraserPage.Y, pagePt.X, pagePt.Y, _eraserRadiusPage);
                        if (pieces is null) continue;
                        if (s.IsFill) dirty = dirty.Union(s.Bounds); // a fill goes whole, not just under the eraser
                        _removed.Add(s);
                        _added.AddRange(pieces);
                    }
                    if (_removed.Count > 0) page.BatchReplaceStrokes(_removed, _added);
                }
            }
            _lastEraserPage = pagePt;
        }
        _eraseQueue.Clear();
        var (removed, added) = page.EndBatch(any ? dirty : null);
        if (removed.Length > 0 || added.Length > 0)
        {
            page.Undo.Push(new StrokesCommand("Erase", removed, added));
            NotifyScrollState();
        }
    }

    // ---- lasso and selection ----

    private void FinishLasso()
    {
        var lasso = _renderer!.Lasso;
        if (lasso.Count == 0) return;
        var first = lasso[0];
        float reach = 0f;
        foreach (var p in lasso) reach = MathF.Max(reach, Vector2.Distance(p, first));
        bool tap = reach * _view.State.Zoom < 8f;
        if (!tap && lasso.Count >= 3) SelectionOps.Select(_page!, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(lasso), _selection);
        lasso.Clear();
        if (tap) SelectAt(first);
        else ShowSelection();
    }

    private void PostSelection()
    {
        UpdateSelectionInfo();
        Windows.Foundation.Rect? rect;
        if (_selection.IsEmpty)
        {
            rect = null;
        }
        else
        {
            var b = _renderer?.Cropping is { } crop ? crop.Bounds : _selection.Bounds;
            var tl = _view.State.ToScreen(b.Left, b.Top);
            var br = _view.State.ToScreen(b.Right, b.Bottom);
            rect = new Windows.Foundation.Rect(tl.X, tl.Y, Math.Max(1, br.X - tl.X), Math.Max(1, br.Y - tl.Y));
        }
        EnqueueSelection(rect);
    }

    private void EnqueueSelection(Windows.Foundation.Rect? rect)
    {
        lock (_selectionGate) _latestSelectionRect = rect;
        if (System.Threading.Interlocked.Exchange(ref _selectionPostPending, 1) == 0)
        {
            Platform.UiTimers.Post(_ui, () =>
            {
                System.Threading.Volatile.Write(ref _selectionPostPending, 0);
                Windows.Foundation.Rect? snap;
                lock (_selectionGate) snap = _latestSelectionRect;
                _host.OnSelectionChanged(snap);
            });
        }
    }

    private void ClearSelection()
    {
        FinishCrop(keep: true);
        if (_selection.IsEmpty && (_renderer is null || _renderer.SelectionBounds.IsEmpty)) return;
        _selection.Clear();
        UpdateSelectionInfo();
        if (_renderer is not null)
        {
            _renderer.UnhideAll();
            _renderer.SelectionBounds = RectF.Empty;
            _renderer.SelectionStrokes = null;
            _renderer.SelectionTexts = null;
            _renderer.SelectionImages = null;
            _renderer.SelectionTransform = Matrix3x2.Identity;
        }
        EnqueueSelection(null);
    }

    /// <param name="reach">How close to a handle counts: more for a finger.</param>
    private SelectionHit HitSelection(Vector2 screen, float reach = 14f)
    {
        var b = _selection.Bounds;
        var tl = _view.State.ToScreen(b.Left, b.Top);
        var br = _view.State.ToScreen(b.Right, b.Bottom);
        var r = new Windows.Foundation.Rect(tl.X - 6, tl.Y - 6, br.X - tl.X + 12, br.Y - tl.Y + 12);
        Span<Vector2> handles = stackalloc Vector2[4];
        PageRenderer.FillSelectionHandles(r, handles);
        for (int i = 0; i < handles.Length; i++)
            if (Vector2.Distance(handles[i], screen) <= reach) return SelectionHit.Scale;
        var rot = new Vector2((float)(r.X + r.Width / 2), (float)r.Y - 22);
        if (Vector2.Distance(rot, screen) <= reach) return SelectionHit.Rotate;
        if (r.Contains(new Windows.Foundation.Point(screen.X, screen.Y))) return SelectionHit.Move;
        return SelectionHit.None;
    }

    private void BeginSelectionDrag(SelectionHit hit, Vector2 pagePt)
    {
        var b = _selection.Bounds;
        _dragMoved = false;
        _mode = hit switch { SelectionHit.Scale => Mode.ScaleSelection, SelectionHit.Rotate => Mode.RotateSelection, _ => Mode.MoveSelection };
        if (_mode == Mode.ScaleSelection)
        {
            // Anchor is the corner opposite the grabbed handle.
            float ax = MathF.Abs(pagePt.X - b.Left) < MathF.Abs(pagePt.X - b.Right) ? b.Right : b.Left;
            float ay = MathF.Abs(pagePt.Y - b.Top) < MathF.Abs(pagePt.Y - b.Bottom) ? b.Bottom : b.Top;
            _selAnchor = new Vector2(ax, ay);
        }
        else _selAnchor = new Vector2(b.CenterX, b.CenterY);
        _dragTransform = Matrix3x2.Identity;
        _renderer!.Hide(_selection);
        ShareSelection();
    }

    private void DragSelection(Vector2 pagePt)
    {
        switch (_mode)
        {
            case Mode.MoveSelection:
                _dragTransform = Matrix3x2.CreateTranslation(pagePt - _pressPage);
                break;
            case Mode.ScaleSelection:
            {
                float d0 = Vector2.Distance(_pressPage, _selAnchor), d1 = Vector2.Distance(pagePt, _selAnchor);
                float s = d0 > 1e-3f ? Math.Clamp(d1 / d0, 0.05f, 20f) : 1f;
                _dragTransform = SelectionOps.ScaleAround(_selAnchor, s);
                break;
            }
            case Mode.RotateSelection:
            {
                var a = _pressPage - _selAnchor;
                var c = pagePt - _selAnchor;
                float angle = MathF.Atan2(c.Y, c.X) - MathF.Atan2(a.Y, a.X);
                _dragTransform = SelectionOps.RotateAround(_selAnchor, angle);
                break;
            }
        }
        _renderer!.SelectionTransform = _dragTransform;
    }

    private void CommitSelectionDrag()
    {
        var page = _page!;
        string name = _mode switch { Mode.ScaleSelection => "Resize", Mode.RotateSelection => "Rotate", _ => "Move" };
        _renderer!.UnhideAll();
        _renderer.SelectionTransform = Matrix3x2.Identity;
        if (!_dragTransform.IsIdentity && !_selection.IsEmpty) // an undo during the drag can take the selected ink away
        {
            page.Execute(SelectionOps.Transform(_selection, _dragTransform, name));
            _selection.Refresh(page);
            NotifyScrollState();
        }
        ShareSelection();
        _renderer.SelectionBounds = _selection.Bounds;
        PostSelection();
    }

    // ---- insert space ----

    private void DragInsertSpace(Vector2 pagePt)
    {
        var d = pagePt - _pressPage;
        if (!_insertDecided && d.Length() * _view.State.Zoom > 6)
        {
            _insertDecided = true;
            _insertVertical = MathF.Abs(d.Y) >= MathF.Abs(d.X);
            _renderer!.InsertSpaceVertical = _insertVertical;
            _renderer.InsertSpaceAt = _insertVertical ? _pressPage.Y : _pressPage.X;
        }
        _renderer!.InsertSpaceDelta = _insertVertical ? d.Y : d.X;
    }

    private void CommitInsertSpace()
    {
        var at = _renderer!.InsertSpaceAt;
        float delta = _renderer.InsertSpaceDelta;
        _renderer.InsertSpaceAt = null;
        _renderer.InsertSpaceDelta = 0;
        if (!_insertDecided || at is null) return;
        var cmd = SelectionOps.InsertSpace(_page!, at.Value, delta, _insertVertical);
        if (cmd is not null)
        {
            _page!.Execute(cmd);
            NotifyScrollState();
        }
    }

    // ---- text, tags, taps ----

    private bool HitText(Vector2 pagePt, out TextContainer? hit)
    {
        hit = null;
        _textHits.Clear();
        _page!.TextIndex.Query(RectF.FromCenter(pagePt.X, pagePt.Y, 2, 2), _textHits);
        long bestZ = long.MinValue;
        for (int i = 0; i < _textHits.Count; i++)
        {
            var t = _textHits[i];
            if (t.Z > bestZ && t.Bounds.Contains(pagePt.X, pagePt.Y) && _page.IsVisible(t.Layer) && !_page.IsCovered(t.Z, t.Layer, pagePt.X, pagePt.Y)) { hit = t; bestZ = t.Z; }
        }
        return hit is not null;
    }

    private bool HitCheckbox(Vector2 pagePt, out long textId, out int paragraph)
    {
        textId = 0;
        paragraph = -1;
        _textHits.Clear();
        // Expand rightwards so text containers with multiple stacked left-gutter tags are still found in TextIndex.
        _page!.TextIndex.Query(new RectF(pagePt.X - 4f, pagePt.Y - 4f, pagePt.X + TextContainer.TagGutter * 3f + 4f, pagePt.Y + 4f), _textHits);
        for (int i = 0; i < _textHits.Count; i++)
        {
            var t = _textHits[i];
            var visual = _renderer!.GetTextVisual(t);
            bool hit = visual.HitTag(pagePt.X, pagePt.Y, out int para, out int tagId) && _tags.TryGetValue(tagId, out var def) && def.IsCheckbox;
            if (!ReferenceEquals(t.RenderCache, visual) && !ReferenceEquals(_page.FindText(t.Id)?.RenderCache, visual)) visual.Dispose();
            if (hit)
            {
                textId = t.Id;
                paragraph = para;
                return true;
            }
        }
        return false;
    }

    private void ToggleCheckbox()
    {
        var c = _page!.FindText(_pendingCheck.Id);
        if (c is null || _pendingCheck.Paragraph >= c.Text.Paragraphs.Length) return;
        bool now = c.Text.Paragraphs[_pendingCheck.Paragraph].Checked;
        var cmd = TagOps.SetChecked(c, _pendingCheck.Paragraph, !now);
        if (cmd is not null) _page.Execute(cmd);
    }

    private void EditOrCreateTextAt(Vector2 pagePt)
    {
        if (HitText(pagePt, out var existing) && _page!.IsEditable(existing!.Layer))
        {
            BeginTextEdit(existing!, isNew: false, caretParagraph: ParagraphAt(existing!, pagePt.Y));
            return;
        }
        if (!CanWriteHere()) return;
        float lineHeight = TextStyle.Default.SizeUnits * 1.35f;
        var c = new TextContainer(IdGenerator.Next(), _page!.NextZ(), pagePt.X, pagePt.Y - lineHeight * 0.5f,
            DefaultTextWidth(pagePt.X), RichText.Empty) { Layer = _page.ActiveLayer };
        BeginTextEdit(c, isNew: true, caretParagraph: 0);
    }

    private int ParagraphAt(TextContainer c, float y)
    {
        var visual = _renderer!.GetTextVisual(c);
        int best = 0;
        foreach (var line in visual.Lines) if (line.Y <= y) best = line.Index;
        if (!ReferenceEquals(c.RenderCache, visual) && !ReferenceEquals(_page?.FindText(c.Id)?.RenderCache, visual)) visual.Dispose();
        return best;
    }

    private void OnSingleTap(Vector2 screen, long now)
    {
        // Double-tap with a finger: edit the text box under it, or start typing a new one there.
        var pagePt = _view.State.ToPage(screen.X, screen.Y);
        _lastPagePoint = pagePt;
        if (HitCheckbox(pagePt, out long tid, out int para))
        {
            _pendingCheck = (tid, para);
            ToggleCheckbox();
            return;
        }
        if (_eyedropperArmed || Tool.Kind == ToolKind.Fill) { FillOrPickAt(pagePt); return; } // a finger tap picks or fills, like the pen
        if (_renderer!.Cropping is { } crop)
        {
            if (!crop.Contains(pagePt.X, pagePt.Y)) FinishCrop(keep: true);
            return;
        }
        if (!_selection.IsEmpty && HitSelection(screen) == SelectionHit.None)
        {
            ClearSelection();
            RequestRender();
            if (Tool.Kind is not (ToolKind.Lasso or ToolKind.Tape)) return;
        }
        if (Tool.Kind is ToolKind.Lasso or ToolKind.Tape ? SelectTapeAt(pagePt) : ToggleTapeAt(pagePt)) return;
        if (LinkAt(pagePt) is { } link) { LinkOpened?.Invoke(link); return; }
        if (Tool.Kind == ToolKind.Note)
        {
            if (_editingId != 0) _host.Post(_ui, h => h.OnTextCommitRequested());
            NoteAt(pagePt);
            return;
        }
        if (Tool.Kind == ToolKind.Lasso && (_selection.IsEmpty || HitSelection(screen) == SelectionHit.None)) { SelectAt(pagePt); return; }
        if (now - _lastTouchTapMs < 400 && Vector2.Distance(screen, _lastTouchTapPos) < 24)
        {
            _lastTouchTapMs = 0;
            EditOrCreateTextAt(pagePt);
            return;
        }
        _lastTouchTapMs = now;
        _lastTouchTapPos = screen;
    }

    private void RequestContextMenu(Vector2 screen)
    {
        if (_page is null || _renderer is null) return;
        _lastPagePoint = _view.State.ToPage(screen.X, screen.Y);
        if (_editingId == 0 && _renderer.Cropping is null && (_selection.IsEmpty || HitSelection(screen) == SelectionHit.None)) SelectAt(_lastPagePoint, cardsOnly: true);
        UpdateContext(_lastPagePoint);
        bool sel = !_selection.IsEmpty, paste = HasClipboard;
        var p = new Windows.Foundation.Point(screen.X, screen.Y);
        _host.Post(_ui, h => h.OnContextMenuRequested(p, sel, paste));
    }

    // ---- hover cursor ----

    private void UpdateHover(InputPoint pt, Vector2 screen)
    {
        if (_panModifierHeld)
        {
            if (_renderer!.Hover is not null) { _renderer.Hover = null; RequestRender(); }
            return;
        }
        var tool = Tool;
        bool tailEraser = pt.PointerDeviceType == PointerDeviceType.Pen && (pt.IsEraser || pt.IsInverted);
        if (tailEraser != _hoverTailEraser)
        {
            _hoverTailEraser = tailEraser;
            ApplyCursorShape(tool);
        }
        bool eraser = tool.Kind == ToolKind.Eraser || tailEraser;
        var pagePt = _view.State.ToPage(screen.X, screen.Y);
        if (eraser)
        {
            _renderer!.Hover = pagePt;
            _renderer.HoverEraser = true;
            _renderer.EraserRadiusDips = tool.EraserSizeDips * 0.5f;
        }
        else if (tool.Kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes)
        {
            var preset = tool.Kind == ToolKind.Highlighter ? tool.Highlighter : tool.Pen;
            bool pen = pt.PointerDeviceType == PointerDeviceType.Pen;
            float hx = 0f, hy = 0f, twist = -1f;
            if (pen)
            {
                bool didFallback = false;
                (float, float, float, string) cachedFallback = default;
                var (rawX, rawY, rawTwist, source) = pt.ReadTilt(ref didFallback, ref cachedFallback);
                (hx, hy) = (tool.Tilt ?? DefaultTilt).Apply(rawX, rawY);
                twist = rawTwist;
                RecordTilt(rawX, rawY, hx, hy, source);
            }
            var flags = StrokeFlags.HasPressure
                | (pen && (hx != 0 || hy != 0) ? StrokeFlags.HasTilt : 0)
                | (pen && twist >= 0 ? StrokeFlags.HasTwist : 0);
            var p = new InkPoint(pagePt.X, pagePt.Y, 0.6f, hx, hy, twist);
            NibModel.Compute(preset.Kind, preset.Width, preset.Dynamics, flags, p, 0, out var f);
            _renderer!.Hover = pagePt;
            _renderer.HoverEraser = false;
            _renderer.HoverFootprint = f;
            _renderer.HoverColor = preset.Color;
        }
        else if (_renderer!.Hover is null) return;
        else _renderer.Hover = null;
        // A pen resting in hover range keeps reporting sub-pixel moves at 133–240 Hz: draw only visible changes and pace to VSync.
        if (_renderer.HoverChanged(_view.State)) RequestPacedRender();
    }

    // ---- gestures ----

    public void OnPan(float dx, float dy)
    {
        StopViewAnimation();
        _perf?.MotionActive();
        _view.Pan(dx, dy);
        RequestMotionFrame();
        PostViewIfEditing();
        NotifyScrollState();
    }

    public void OnZoom(float factor, float centerX, float centerY)
    {
        StopViewAnimation();
        _perf?.MotionActive();
        _lastZoomAnchor = new Vector2(centerX, centerY);
        _hasZoomAnchor = true;
        _view.ZoomAt(factor, centerX, centerY);
        RequestMotionFrame();
        PostViewIfEditing();
        NotifyScrollState();
    }

    public void OnPanEnd(float velocityX, float velocityY)
    {
        if (!_canvasMotionEnabled)
        {
            _inertia.Stop();
            ScheduleSettle();
            RequestRender();
            return;
        }
        _inertia.Start(velocityX, velocityY);
        if (_inertia.IsActive) _perf?.MotionActive();
        _lastAnimTicks = 0;
        if (!_inertia.IsActive) ScheduleSettle();
        RequestRender();
    }

    public void OnMultiFingerTap(int fingers)
    {
        if (_page is null) return;
        var t = Tool;
        if (fingers == 2 && t.TwoFingerUndo && ApplyUndoRedo(redo: false)) _host.Post(_ui, h => h.OnStatus("Undo"));
        else if (fingers == 3 && t.ThreeFingerRedo && ApplyUndoRedo(redo: true)) _host.Post(_ui, h => h.OnStatus("Redo"));
    }

    /// <summary>Ends whatever the pointer is doing and keeps its result: ink written so far is committed, an erase sweep applied.</summary>
    private void FinishActiveInput()
    {
        FinishCrop(keep: true);
        if (_mode != Mode.Ink) { CancelActiveInput(); return; }
        CommitInk();
        _mode = Mode.None;
    }

    private void CancelActiveInput()
    {
        switch (_mode)
        {
            case Mode.Ink:
                _holdTimer?.Stop();
                _latestPenPoint = null;
                _snapped = false;
                _inkIsShapeTool = _ruled = false;
                _processor.Cancel();
                _renderer?.EndWet();
                break;
            case Mode.Erase:
                FlushErase(final: true);
                if (_renderer is not null) _renderer.IsErasing = false;
                _page?.Undo.EndGroup();
                break;
            case Mode.Lasso:
                _renderer?.Lasso.Clear();
                break;
            case Mode.Tape:
                if (_renderer is not null) _renderer.TapePreview = null;
                break;
            case Mode.MoveSelection:
            case Mode.ScaleSelection:
            case Mode.RotateSelection:
                _renderer?.UnhideAll();
                if (_renderer is not null) _renderer.SelectionTransform = Matrix3x2.Identity;
                break;
            case Mode.InsertSpace:
                if (_renderer is not null) { _renderer.InsertSpaceAt = null; _renderer.InsertSpaceDelta = 0; }
                break;
        }
        _mode = Mode.None;
    }
}
