using System;
using System.Collections.Generic;
using System.Numerics;
using Nib.Core.Input;

namespace Nib.App.Ink;

/// <summary>The ruler: drag it, turn it with two fingers or the wheel, tap its angle for the next 45°, and draw along its edges.</summary>
internal sealed partial class InkEngine
{
    /// <summary>Raised on the UI thread when the ruler was put away from the page itself (its X).</summary>
    public Action? RulerClosed { get; set; }

    private readonly Dictionary<uint, Vector2> _rulerTouches = new(2);
    private bool _ruled;                    // the stroke being written follows an edge
    private Vector2 _ruledAt, _ruledAlong;  // that edge, in page units
    private float _rulerTurn;               // rotation not shown yet because the ruler rests on a snap angle

    public void ShowRuler(bool on) => _ink.TryEnqueue(() =>
    {
        if (_renderer is null) return;
        _rulerTouches.Clear();
        _renderer.Ruler = on ? _renderer.Ruler ?? new Ruler(new Vector2(_w / 2, _h / 2), 0f) : null;
        RequestRender();
    });

    private void SetRuler(Ruler r)
    {
        _renderer!.Ruler = r.Within(_w, _h);
        RequestPacedRender();
    }

    /// <summary>Pen, mouse or a drawing finger came down: the middle of the ruler moves it. Next to an edge the tool works as usual.</summary>
    private bool PressRuler(ToolKind kind, Vector2 screen)
    {
        if (_renderer!.Ruler is not { } r || !r.Contains(screen)) return false;
        bool draws = kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes;
        if (draws && r.EdgeAt(screen) != 0 && !PageRenderer.RulerCloseHit(r, screen)) return false;
        _mode = Mode.Ruler;
        return true;
    }

    private void DragRuler(Vector2 by)
    {
        if (_renderer!.Ruler is { } r) SetRuler(r with { Center = r.Center + by });
    }

    private void TapRuler(Vector2 screen)
    {
        if (_renderer!.Ruler is not { } r) return;
        if (PageRenderer.RulerCloseHit(r, screen))
        {
            _renderer.Ruler = null;
            Platform.UiTimers.Post(_ui, () => RulerClosed?.Invoke());
        }
        else if (Vector2.Distance(screen, r.Center) < 30f) SetRuler(r.NextAngle());
    }

    private bool RulerWheel(Vector2 screen, int delta, bool coarse)
    {
        if (_renderer!.Ruler is not { } r || !r.Contains(screen)) return false;
        float by = -delta / 120f * (coarse ? 5f : 1f) * MathF.PI / 180f;
        SetRuler(r.Turned(by, r.Center, snap: false));
        return true;
    }

    /// <summary>
    /// A finger on the ruler holds it; a second finger, on it or beside it and before or after the first, turns it. While it is held
    /// no finger moves the page: a palm or a third finger is ignored.
    /// </summary>
    private bool RulerTouchDown(uint id, Vector2 screen, long now)
    {
        if (_renderer!.Ruler is not { } r) return false;
        if (_rulerTouches.Count == 0)
        {
            // A finger is wide: next to the ruler counts too, unless fingers draw there.
            bool draws = Tool.TouchDraws && Tool.Kind is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Shapes;
            if (!r.Contains(screen, draws ? 0f : 14f)) return false;
            if (_mode == Mode.Gesture)
            {
                if (_gestureTouches.Count > 1) { _rejectedTouches.Add(id); return true; } // two fingers are already zooming
                foreach (uint first in _gestureTouches) _rulerTouches[first] = _gestureAt;
                _gestures.CancelAll();
                _gestureTouches.Clear();
                _mode = Mode.None;
                ScheduleSettle();
            }
            else if (TouchUsesTool && JustStarted(now))
            {
                _eraseQueue.Clear();
                CancelActiveInput();
                _rulerTouches[_activePointer] = _lastScreen;
            }
        }
        if (_rulerTouches.Count >= 2) { _rejectedTouches.Add(id); return true; }
        _rulerTouches[id] = screen;
        _rulerTurn = 0;
        _rulerPress = screen;
        _rulerTap = _rulerTouches.Count == 1;
        return true;
    }

    private Vector2 _rulerPress;
    private bool _rulerTap; // one finger that has not moved yet: lifting it is a tap

    private bool RulerTouchMove(uint id, Vector2 screen)
    {
        if (!_rulerTouches.TryGetValue(id, out var from)) return false;
        if (_renderer!.Ruler is not { } r) { _rulerTouches.Clear(); return true; }
        _rulerTouches[id] = screen;
        if (_mode == Mode.Ink) return true; // the stroke at its edge stays straight
        if (Vector2.Distance(screen, _rulerPress) > 8f) _rulerTap = false;
        if (_rulerTouches.Count == 1) { SetRuler(r with { Center = r.Center + screen - from }); return true; }
        Vector2 other = default;
        foreach (var (k, v) in _rulerTouches) if (k != id) other = v;
        SetRuler(r.Follow(from, other, screen, other, ref _rulerTurn));
        return true;
    }

    private bool RulerTouchUp(uint id, Vector2 screen)
    {
        if (!_rulerTouches.Remove(id)) return false;
        if (_rulerTap && _rulerTouches.Count == 0) TapRuler(screen);
        _rulerTap = false;
        RequestRender();
        return true;
    }

    /// <summary>Ink that starts next to an edge runs along it, touching it with its side.</summary>
    private void BeginRuled(Vector2 screen, float width)
    {
        _ruled = false;
        if (_renderer!.Ruler is not { } r || r.EdgeAt(screen) is not (not 0 and var edge)) return;
        _ruled = true;
        _ruledAlong = r.Along; // the view never turns: directions are the same on the page
        var on = r.EdgePoint(edge, width * 0.5f * _view.State.Zoom);
        _ruledAt = _view.State.ToPage(on.X, on.Y);
    }
}
