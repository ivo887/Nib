using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Ink;
using Windows.System;

namespace Nib.App.Shell;

/// <summary>
/// The pressure curve as a graph to shape by hand: how hard you press runs to the right, how thick the line gets runs up.
/// Drag a point to move it, press on the curve to add one, double-tap or Delete to remove one. With the keyboard, Page Up and
/// Page Down choose a point and the arrow keys move it.
/// </summary>
internal sealed partial class PressureCurveEditor : UserControl
{
    private const float Pad = 10f;
    private readonly CanvasControl _canvas;
    private readonly Action<PressureCurve> _changed;
    private PressureCurve _curve;
    private int _selected = -1, _dragging = -1, _hovered = -1;

    public PressureCurveEditor(PressureCurve curve, Action<PressureCurve> changed)
    {
        _curve = curve;
        _changed = changed;
        _canvas = new CanvasControl { Height = 148, ClearColor = Microsoft.UI.Colors.Transparent };
        _canvas.Draw += (s, e) => Draw(s, e.DrawingSession);
        var frame = new Border { Child = _canvas, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        Content = frame;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "Pressure curve");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(this, "Page Up and Page Down choose a point, arrow keys move it, Delete removes it");

        void Theme()
        {
            bool dark = ActualTheme == ElementTheme.Dark;
            frame.Background = DesignTokens.InputWell(dark);
            frame.BorderBrush = DesignTokens.CardBorder(dark);
            _canvas.Invalidate();
        }
        Loaded += (_, _) => Theme();
        ActualThemeChanged += (_, _) => Theme();
        Unloaded += (_, _) => _canvas.RemoveFromVisualTree();

        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { if (e.Pointer.PointerId != _pointer) return; _canvas.ReleasePointerCapture(e.Pointer); EndDrag(); };
        _canvas.PointerCaptureLost += (_, e) => { if (e.Pointer.PointerId == _pointer) EndDrag(); };
        _canvas.PointerExited += (_, _) => { if (_hovered >= 0) { _hovered = -1; _canvas.Invalidate(); } };
        _canvas.DoubleTapped += (_, e) =>
        {
            var p = e.GetPosition(_canvas);
            var (x, y) = ToCurve(p.X, p.Y);
            RemovePoint(Hit(x, y));
            e.Handled = true;
        };
        KeyDown += OnKey;
    }

    /// <summary>Shows another curve (a preset was chosen) without reporting it back.</summary>
    public void Show(PressureCurve curve)
    {
        if (_curve.Equals(curve)) return;
        _curve = curve;
        _selected = _dragging = -1;
        _canvas.Invalidate();
    }

    private (float W, float H) Size() => (MathF.Max(1f, (float)_canvas.ActualWidth - 2 * Pad), MathF.Max(1f, (float)_canvas.ActualHeight - 2 * Pad));

    private (float X, float Y) ToCurve(double px, double py)
    {
        var (w, h) = Size();
        return (((float)px - Pad) / w, 1f - ((float)py - Pad) / h);
    }

    private int Hit(float x, float y)
    {
        var (w, h) = Size();
        return PressureCurveEdit.Hit(_curve, x, y, 18f / w, 18f / h);
    }

    private void Apply(PressureCurve next)
    {
        if (next.Equals(_curve)) return;
        _curve = next;
        _canvas.Invalidate();
        _changed(next);
    }

    private uint _pointer;
    private float _grabX, _grabY; // from the pointer to the point it took

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging >= 0) return; // a second finger does not take over
        Focus(FocusState.Pointer);
        var p = e.GetCurrentPoint(_canvas).Position;
        var (x, y) = ToCurve(p.X, p.Y);
        int i = Hit(x, y);
        if (i < 0)
        {
            var (_, h) = Size();
            if (MathF.Abs(LineAt(x) - y) > 28f / h) return; // only a press on the curve itself adds a point
            var next = PressureCurveEdit.Insert(_curve, x, y, out i);
            if (i < 0) return;
            Apply(next);
        }
        _selected = _dragging = i;
        _pointer = e.Pointer.PointerId;
        (_grabX, _grabY) = (_curve.Points[i].X - x, _curve.Points[i].Y - y);
        _canvas.CapturePointer(e.Pointer);
        _canvas.Invalidate();
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        var (x, y) = ToCurve(p.X, p.Y);
        if (_dragging >= 0)
        {
            if (e.Pointer.PointerId != _pointer) return;
            Apply(PressureCurveEdit.Move(_curve, _dragging, x + _grabX, y + _grabY));
            e.Handled = true;
            return;
        }
        int over = Hit(x, y);
        if (over == _hovered) return;
        _hovered = over;
        _canvas.Invalidate();
    }

    private void EndDrag()
    {
        if (_dragging < 0) return;
        _dragging = -1;
        _canvas.Invalidate();
    }

    private void RemovePoint(int i)
    {
        var next = PressureCurveEdit.Remove(_curve, i);
        if (ReferenceEquals(next, _curve)) return;
        _selected = _hovered = _dragging = -1;
        Apply(next);
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        const float step = 0.02f;
        int last = _curve.Points.Count - 1;
        int sel = Math.Clamp(_selected, 0, last);
        var (x, y) = _curve.Points[sel];
        switch (e.Key)
        {
            case VirtualKey.PageUp: _selected = Math.Min(last, _selected + 1); _canvas.Invalidate(); break;
            case VirtualKey.PageDown: _selected = Math.Max(0, _selected - 1); _canvas.Invalidate(); break;
            case VirtualKey.Left: _selected = sel; Apply(PressureCurveEdit.Move(_curve, sel, x - step, y)); break;
            case VirtualKey.Right: _selected = sel; Apply(PressureCurveEdit.Move(_curve, sel, x + step, y)); break;
            case VirtualKey.Up: _selected = sel; Apply(PressureCurveEdit.Move(_curve, sel, x, y + step)); break;
            case VirtualKey.Down: _selected = sel; Apply(PressureCurveEdit.Move(_curve, sel, x, y - step)); break;
            case VirtualKey.Delete: RemovePoint(_selected); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>The curve without the pen's calibration: the graph runs over the calibrated range.</summary>
    private float LineAt(float x) => _curve.Evaluate(_curve.InputMin + Math.Clamp(x, 0f, 1f) * (_curve.InputMax - _curve.InputMin));

    private void Draw(CanvasControl c, CanvasDrawingSession ds)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        var (w, h) = Size();
        var ink = DesignTokens.PrimaryText(dark).Color;
        var accent = DesignTokens.AccentColor(dark);
        Vector2 At(float x, float y) => new(Pad + x * w, Pad + (1f - y) * h);

        var grid = Windows.UI.Color.FromArgb(22, ink.R, ink.G, ink.B);
        for (int i = 0; i <= 4; i++)
        {
            float t = i / 4f;
            ds.DrawLine(At(t, 0), At(t, 1), grid, 1f);
            ds.DrawLine(At(0, t), At(1, t), grid, 1f);
        }
        using (var dash = new CanvasStrokeStyle { CustomDashStyle = new[] { 3f, 4f } })
            ds.DrawLine(At(0, 0), At(1, 1), Windows.UI.Color.FromArgb(60, ink.R, ink.G, ink.B), 1f, dash);

        using var line = new CanvasPathBuilder(c);
        using var area = new CanvasPathBuilder(c);
        line.BeginFigure(At(0, LineAt(0)));
        area.BeginFigure(At(0, 0));
        area.AddLine(At(0, LineAt(0)));
        const int steps = 96;
        for (int i = 1; i <= steps; i++)
        {
            float x = i / (float)steps;
            var p = At(x, LineAt(x));
            line.AddLine(p);
            area.AddLine(p);
        }
        line.EndFigure(CanvasFigureLoop.Open);
        area.AddLine(At(1, 0));
        area.EndFigure(CanvasFigureLoop.Closed);
        using var areaShape = CanvasGeometry.CreatePath(area);
        using var lineShape = CanvasGeometry.CreatePath(line);
        ds.FillGeometry(areaShape, Windows.UI.Color.FromArgb(34, accent.R, accent.G, accent.B));
        ds.DrawGeometry(lineShape, accent, 2f);

        var paper = dark ? Windows.UI.Color.FromArgb(255, 30, 31, 36) : Microsoft.UI.Colors.White;
        for (int i = 0; i < _curve.Points.Count; i++)
        {
            var p = At(_curve.Points[i].X, _curve.Points[i].Y);
            bool active = i == _dragging || i == _selected;
            float r = active ? 6.5f : i == _hovered ? 6f : 5f;
            if (active) ds.FillCircle(p, 11f, Windows.UI.Color.FromArgb(46, accent.R, accent.G, accent.B));
            ds.FillCircle(p, r, active ? accent : paper);
            ds.DrawCircle(p, r, accent, 2f);
        }
    }
}
