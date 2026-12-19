using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nib.App.Ink;
using Nib.Core.Ink;

namespace Nib.App.Shell;

/// <summary>
/// Floating canvas toolbar dock: grouped as pen | highlighter | eraser | lasso | text | shapes | fill | undo redo | more.
/// Edge-draggable to Top / Bottom / Left / Right (for any handedness) with zero canvas reflow.
/// Single Pen slot opens a rich color, thickness &amp; preset popover; tapping or right-clicking active tools opens their settings.
/// </summary>
public sealed partial class Toolbar : UserControl
{
    private readonly StackPanel _panel = new() { Spacing = 0 };
    private readonly Border _chrome = new() { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(4), VerticalAlignment = VerticalAlignment.Center };
    private readonly List<ToggleButton> _penButtons = new();
    private readonly List<ButtonBase> _actionButtons = new();
    private readonly List<(ToggleButton Button, Rectangle Indicator)> _toolIndicators = new();
    private readonly List<Shape> _themeShapes = new();
    private readonly List<Shape> _swatchDots = new();
    private readonly List<Shape> _fillShapes = new();
    private ToggleButton? _penSlot, _highlighter, _eraser, _lasso, _text, _shapes, _fill, _insertSpace, _note, _tape;
    private Ellipse? _fillDrop;
    private Polygon? _noteSheet, _tapeStrip;
    private readonly List<Shape> _noteShapes = new(), _tapeShapes = new();
    private uint _noteColor = 0xFFFFF1A6, _tapeColor = 0xFFFFE08A;
    private uint _fillColor = 0xFFFFE08A;
    private Border? _penPreviewBar, _dragHandle;
    private FontIcon? _penSlotIcon;
    private Button? _undo, _redo, _addPen;
    private bool _canUndo, _canRedo, _draggingDock;
    private uint _dragPointerId;
    private bool _updating;

    public ToolKind ActiveKind { get; private set; } = ToolKind.Pen;
    public int ActivePen { get; private set; }
    public MenuFlyout Overflow { get; } = new() { Placement = FlyoutPlacementMode.Bottom };

    public event Action<ToolKind, int>? ToolSelected;
    /// <summary>The active tool was tapped again (or right-clicked): show its popover anchored to the button.</summary>
    public event Action<ToolKind, int, FrameworkElement>? ToolSettingsRequested;
    public event Action? UndoClicked, RedoClicked, AddPenClicked;

    public event Action<PointerRoutedEventArgs>? DockDragStarted;
    public event Action<PointerRoutedEventArgs>? DockDragMoved;
    public event Action<PointerRoutedEventArgs>? DockDragEnded;

    /// <summary>Text on the quick-switch / navigator button (shown in focus mode dock).</summary>
    public string NavLabel
    {
        get => _navLabel;
        set { _navLabel = value; if (_navText is not null) _navText.Text = value; }
    }
    private string _navLabel = "Page";
    private TextBlock? _navText;

    /// <summary>Kept for API compatibility; floating dock always uses elevated translucent chrome over the canvas.</summary>
    public bool Floating
    {
        get => _floating;
        set { _floating = value; UpdateChrome(); }
    }
    private bool _floating = true, _solidChrome;

    /// <summary>Forces opaque chrome (skipping DWM alpha blending) in Ultra Fast / Energy Saver modes.</summary>
    public bool SolidChrome
    {
        get => _solidChrome;
        set { if (_solidChrome != value) { _solidChrome = value; UpdateChrome(); } }
    }

    public event Action<string, FrameworkElement>? CommandInvoked;
    public IReadOnlyList<string> Items { get; set; } = Nib.Core.Model.ToolbarLayout.Default;

    public Toolbar()
    {
        _chrome.Child = _panel;
        Content = _chrome;
        AutomationProperties.SetName(this, "Tools");
        Loaded += (_, _) => UpdateChrome();
        ActualThemeChanged += (_, _) => UpdateChrome();
    }

    public Orientation Orientation
    {
        get => _panel.Orientation;
        set
        {
            _panel.Orientation = value;
            _chrome.Padding = value == Orientation.Horizontal ? new Thickness(5, 3, 5, 3) : new Thickness(3, 5, 3, 5);
            Overflow.Placement = value == Orientation.Horizontal ? FlyoutPlacementMode.Bottom : FlyoutPlacementMode.Right;
        }
    }

    public void Build(IReadOnlyList<PenPreset> pens, PenPreset highlighter, ToolKind kind, int activePen)
    {
        _panel.Children.Clear();
        _penButtons.Clear();
        _penFaces.Clear();
        _highlighterDot = null;
        _actionButtons.Clear();
        _toolIndicators.Clear();
        _themeShapes.Clear();
        _swatchDots.Clear();
        _fillShapes.Clear();
        _noteShapes.Clear();
        _tapeShapes.Clear();
        _note = _tape = _ruler = null;
        _noteSheet = _tapeStrip = null;
        _penSlot = _highlighter = _eraser = _lasso = _text = _shapes = _fill = _insertSpace = null;
        _fillDrop = null;
        _penPreviewBar = _dragHandle = null;
        _penSlotIcon = null;
        _navText = null;
        _undo = _redo = _addPen = null;

        _panel.Children.Add(BuildDragHandle());

        int clampedPen = pens.Count == 0 ? 0 : Math.Clamp(activePen, 0, pens.Count - 1);
        var activePreset = pens.Count == 0 ? PenPreset.DefaultFavorites()[0] : pens[clampedPen];

        foreach (var id in Items)
        {
            switch (id)
            {
                case Nib.Core.Model.ToolbarLayout.Separator:
                    _panel.Children.Add(Separator());
                    break;
                case "pen":
                    _penSlot = BuildSinglePenButton(activePreset);
                    _penSlot.Click += (_, _) => OnToolClick(ToolKind.Pen, ActivePen, _penSlot);
                    _penSlot.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Pen, ActivePen, _penSlot); };
                    _panel.Children.Add(_penSlot);
                    break;
                case "pens":
                    for (int i = 0; i < pens.Count; i++) _panel.Children.Add(BuildPenButton(pens[i], i));
                    break;
                case "add-pen":
                    _addPen = ActionButton("\uE710", "Add pen", small: true);
                    _addPen.Click += (_, _) => AddPenClicked?.Invoke();
                    _panel.Children.Add(_addPen);
                    break;
                case "highlighter":
                    _highlighter = ToolButton("\uE7E6", highlighter.Color, HighlighterTip(highlighter));
                    _highlighterDot = _faceDot;
                    _highlighter.Click += (_, _) => OnToolClick(ToolKind.Highlighter, 0, _highlighter);
                    _highlighter.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Highlighter, 0, _highlighter); };
                    _panel.Children.Add(_highlighter);
                    break;
                case "eraser":
                    _eraser = ToolButton("\uE75C", null, "Eraser (3) · Tap again or right-click for mode & size");
                    _eraser.Click += (_, _) => OnToolClick(ToolKind.Eraser, 0, _eraser);
                    _eraser.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Eraser, 0, _eraser); };
                    _panel.Children.Add(_eraser);
                    break;
                case "lasso":
                    _lasso = ToolButton("\uE8B3", null, "Lasso select (4)");
                    _lasso.Click += (_, _) => OnToolClick(ToolKind.Lasso, 0, _lasso);
                    _panel.Children.Add(_lasso);
                    break;
                case "text":
                    _text = ToolButton("\uE8D2", null, "Type text (5)");
                    _text.Click += (_, _) => OnToolClick(ToolKind.Text, 0, _text);
                    _panel.Children.Add(_text);
                    break;
                case "shapes":
                    _shapes = BuildShapesButton();
                    _shapes.Click += (_, _) => OnToolClick(ToolKind.Shapes, 0, _shapes);
                    _shapes.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Shapes, 0, _shapes); };
                    _panel.Children.Add(_shapes);
                    break;
                case "fill":
                    _fill = BuildFillButton();
                    _fill.Click += (_, _) => OnToolClick(ToolKind.Fill, 0, _fill);
                    _fill.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Fill, 0, _fill); };
                    _panel.Children.Add(_fill);
                    break;
                case "note":
                    _note = BuildNoteButton();
                    _note.Click += (_, _) => OnToolClick(ToolKind.Note, 0, _note);
                    _note.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Note, 0, _note); };
                    _panel.Children.Add(_note);
                    break;
                case "tape":
                    _tape = BuildTapeButton();
                    _tape.Click += (_, _) => OnToolClick(ToolKind.Tape, 0, _tape);
                    _tape.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Tape, 0, _tape); };
                    _panel.Children.Add(_tape);
                    break;
                case "ruler":
                    _ruler = ToolButton("\uED5E", null, "Ruler (9)");
                    _ruler.IsChecked = _rulerOn;
                    _ruler.Click += (_, _) => { _ruler.IsChecked = _rulerOn; CommandInvoked?.Invoke("ruler", _ruler); };
                    _panel.Children.Add(_ruler);
                    break;
                case "insert-space":
                    _insertSpace = ToolButton("\uE75B", null, "Insert space");
                    _insertSpace.Click += (_, _) => OnToolClick(ToolKind.InsertSpace, 0, _insertSpace);
                    _panel.Children.Add(_insertSpace);
                    break;
                case "nav":
                {
                    var face = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    face.Children.Add(new FontIcon { Glyph = "\uE8F1", FontSize = 15 });
                    if (_panel.Orientation == Orientation.Horizontal)
                    {
                        _navText = new TextBlock { Text = _navLabel, MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                        face.Children.Add(_navText);
                        face.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
                    }
                    var navBtn = new Button { Content = face };
                    StyleToolButton(navBtn);
                    DesignTokens.ApplyGhostButtonResources(navBtn, ActualTheme == ElementTheme.Dark);
                    _actionButtons.Add(navBtn);
                    navBtn.Width = double.NaN; navBtn.Padding = new Thickness(10, 0, 10, 0);
                    ToolTipService.SetToolTip(navBtn, MenuKit.WithShortcut("Quick switch pages & commands", "QuickSwitch"));
                    AutomationProperties.SetName(navBtn, "Quick switch");
                    navBtn.Click += (_, _) => CommandInvoked?.Invoke("nav", navBtn);
                    _panel.Children.Add(navBtn);
                    break;
                }
                case "undo":
                    _undo = ActionButton("\uE7A7", MenuKit.WithShortcut("Undo", "Undo"));
                    _undo.Click += (_, _) => UndoClicked?.Invoke();
                    _undo.IsEnabled = _canUndo;
                    _panel.Children.Add(_undo);
                    break;
                case "redo":
                    _redo = ActionButton("\uE7A6", MenuKit.WithShortcut("Redo", "Redo"));
                    _redo.Click += (_, _) => RedoClicked?.Invoke();
                    _redo.IsEnabled = _canRedo;
                    _panel.Children.Add(_redo);
                    break;
                case "more":
                    var more = ActionButton("\uE712", "More tools & layout");
                    more.AllowFocusOnInteraction = false;
                    more.Flyout = Overflow;
                    _panel.Children.Add(more);
                    break;
                default:
                    if (Catalog.TryGetValue(id, out var info))
                    {
                        string cmd = id;
                        var btn = ActionButton(info.Glyph, info.Label);
                        btn.Click += (_, _) => CommandInvoked?.Invoke(cmd, btn);
                        _panel.Children.Add(btn);
                    }
                    break;
            }
        }

        ApplyButtonSize();
        SetActive(kind, clampedPen);
        UpdateChrome();
    }

    private readonly List<(FontIcon Icon, Shape Dot)> _penFaces = new();
    private FontIcon? _faceIcon; // the parts of the button ToolButton made last
    private Shape? _faceDot, _highlighterDot;

    private ToggleButton BuildPenButton(PenPreset pen, int index)
    {
        var b = ToolButton(PenGlyph(pen.Kind), pen.Color, PenTip(pen, index));
        b.Click += (_, _) => OnToolClick(ToolKind.Pen, index, b);
        b.RightTapped += (_, e) => { e.Handled = true; ToolSettingsRequested?.Invoke(ToolKind.Pen, index, b); };
        _penButtons.Add(b);
        _penFaces.Add((_faceIcon!, _faceDot!));
        return b;
    }

    private static string PenTip(PenPreset pen, int index) => $"{pen.Kind} pen {index + 1} (tap again or right-click for settings)";

    /// <summary>Shows changed, added and removed favorite pens on their buttons, without building the toolbar again under an open popover.</summary>
    public void SyncPens(IReadOnlyList<PenPreset> pens)
    {
        if (_penButtons.Count == 0) return;
        while (_penButtons.Count > Math.Max(1, pens.Count))
        {
            _panel.Children.Remove(_penButtons[^1]);
            _penButtons.RemoveAt(_penButtons.Count - 1);
            _penFaces.RemoveAt(_penFaces.Count - 1);
        }
        for (int i = 0; i < pens.Count; i++)
        {
            if (i == _penButtons.Count)
            {
                int at = _panel.Children.IndexOf(_penButtons[^1]) + 1;
                _panel.Children.Insert(at, BuildPenButton(pens[i], i));
                ApplyButtonSize();
                UpdateChrome();
                continue;
            }
            _penFaces[i].Icon.Glyph = PenGlyph(pens[i].Kind);
            _penFaces[i].Dot.Fill = new SolidColorBrush(Colors2D.From(pens[i].Color));
            ToolTipService.SetToolTip(_penButtons[i], PenTip(pens[i], i));
        }
        SetActive(ActiveKind, ActivePen);
    }

    public void ShowHighlighter(PenPreset p)
    {
        if (_highlighterDot is not null) _highlighterDot.Fill = new SolidColorBrush(Colors2D.From(p.Color));
        if (_highlighter is not null) ToolTipService.SetToolTip(_highlighter, HighlighterTip(p));
    }

    private static string HighlighterTip(PenPreset p) => $"Highlighter ({p.Width:0.#} pt) (2) · Tap again or right-click for settings";

    public void UpdateActivePenVisual(PenPreset active, int index)
    {
        ActivePen = index;
        if (_penSlotIcon is not null) _penSlotIcon.Glyph = PenGlyph(active.Kind);
        if (_penPreviewBar is not null)
        {
            _penPreviewBar.Background = new SolidColorBrush(Colors2D.From(active.Color));
            _penPreviewBar.Height = Math.Clamp(2.2 + active.Width * 0.3, 2.5, 5.5);
        }
        if (_penSlot is not null)
        {
            string tip = $"Pen · {active.Kind} ({active.Width:0.#} pt) (1) · Tap again or right-click for colors & presets";
            ToolTipService.SetToolTip(_penSlot, tip);
        }
    }

    private UIElement BuildDragHandle()
    {
        bool horiz = _panel.Orientation == Orientation.Horizontal;
        var dotFill = new SolidColorBrush(Colors2D.From(0xFF808088));
        var dots = new Grid
        {
            RowSpacing = 2.5,
            ColumnSpacing = 2.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        int rows = horiz ? 3 : 2;
        int cols = horiz ? 2 : 3;
        for (int r = 0; r < rows; r++) dots.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < cols; c++) dots.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var dot = new Ellipse { Width = 2.5, Height = 2.5, Fill = dotFill };
                Grid.SetRow(dot, r);
                Grid.SetColumn(dot, c);
                dots.Children.Add(dot);
            }
        }
        UiAnimator.SetOpacity(dots, 0.42f);

        var handle = new Border
        {
            Width = horiz ? 16 : ButtonSize,
            Height = horiz ? ButtonSize : 16,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = dots,
        };
        ToolTipService.SetToolTip(handle, "Drag to move toolbar to Top, Bottom, Left, or Right edge");
        AutomationProperties.SetName(handle, "Move toolbar");

        handle.PointerEntered += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch)
                UiAnimator.FadeOpacity(dots, 0.82f, isMicro: true);
        };
        handle.PointerExited += (_, _) => { if (!_draggingDock) UiAnimator.FadeOpacity(dots, 0.42f, isMicro: true); };
        handle.PointerPressed += (_, e) =>
        {
            if (_draggingDock) return; // multi-touch guard
            _draggingDock = true;
            _dragPointerId = e.Pointer.PointerId;
            handle.CapturePointer(e.Pointer);
            DockDragStarted?.Invoke(e);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (!_draggingDock || e.Pointer.PointerId != _dragPointerId) return;
            DockDragMoved?.Invoke(e);
            e.Handled = true;
        };
        void EndDrag(PointerRoutedEventArgs e)
        {
            if (!_draggingDock || e.Pointer.PointerId != _dragPointerId) return;
            _draggingDock = false;
            _dragPointerId = 0;
            UiAnimator.FadeOpacity(dots, 0.42f, isMicro: true);
            handle.ReleasePointerCapture(e.Pointer);
            DockDragEnded?.Invoke(e);
            e.Handled = true;
        }
        handle.PointerReleased += (_, e) => EndDrag(e);
        handle.PointerCaptureLost += (_, e) => EndDrag(e);
        _dragHandle = handle;
        return handle;
    }

    private ToggleButton BuildSinglePenButton(PenPreset active)
    {
        double iconSize = ButtonSize <= 32 ? 15 : ButtonSize <= 36 ? 16 : 17;
        var grid = new Grid();
        _penSlotIcon = new FontIcon
        {
            Glyph = PenGlyph(active.Kind),
            FontSize = iconSize,
            Margin = new Thickness(0, -3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _penPreviewBar = new Border
        {
            Width = 18,
            Height = Math.Clamp(2.2 + active.Width * 0.3, 2.5, 5.5),
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Colors2D.From(active.Color)),
            BorderBrush = DesignTokens.SwatchRing(ActualTheme == ElementTheme.Dark),
            BorderThickness = new Thickness(0.75),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 6.5),
        };
        var chevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 7,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 3.5, 4),
        };
        grid.Children.Add(_penSlotIcon);
        grid.Children.Add(_penPreviewBar);
        grid.Children.Add(chevron);

        var b = WrapToolToggle(grid, $"Pen · {active.Kind} ({active.Width:0.#} pt) (1) · Tap again or right-click for colors & presets", "Pen");
        return b;
    }

    private ToggleButton BuildShapesButton()
    {
        // Pure vector mini circle + square so the Shapes icon is crisp and independent of font glyphs.
        var canvas = new Canvas { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var sq = new Rectangle { Width = 10, Height = 10, RadiusX = 1.5, RadiusY = 1.5, StrokeThickness = 1.5 };
        Canvas.SetLeft(sq, 1); Canvas.SetTop(sq, 6.5);
        var circle = new Ellipse { Width = 10, Height = 10, StrokeThickness = 1.5 };
        Canvas.SetLeft(circle, 7); Canvas.SetTop(circle, 1.5);
        canvas.Children.Add(sq);
        canvas.Children.Add(circle);
        _themeShapes.Add(sq);
        _themeShapes.Add(circle);

        return WrapToolToggle(canvas, "Shapes (6) · Draw & snap lines, arrows, circles, triangles, rectangles (tap again for options)", "Shapes");
    }

    /// <summary>Fill bucket color shown on the toolbar button's drop.</summary>
    public uint FillColor
    {
        get => _fillColor;
        set
        {
            _fillColor = value;
            if (_fillDrop is not null) _fillDrop.Fill = new SolidColorBrush(Colors2D.From(value));
        }
    }

    private ToggleButton BuildFillButton()
    {
        // Vector paint bucket (a tipped square pail with a handle) and a drop in the current fill color, drawn like the Shapes icon.
        var canvas = new Canvas { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var pail = new Polygon { StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
        foreach (var (x, y) in new[] { (1.5, 8.5), (7.5, 2.5), (13.5, 8.5), (7.5, 14.5) }) pail.Points.Add(new Windows.Foundation.Point(x, y));
        var handle = new Polyline { StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        foreach (var (x, y) in new[] { (4.5, 5.5), (4.5, 1.5), (7.5, 2.5) }) handle.Points.Add(new Windows.Foundation.Point(x, y));
        _fillDrop = new Ellipse
        {
            Width = 5.5, Height = 7,
            Fill = new SolidColorBrush(Colors2D.From(_fillColor)),
            Stroke = DesignTokens.SwatchRing(ActualTheme == ElementTheme.Dark),
            StrokeThickness = 1.0,
        };
        Canvas.SetLeft(_fillDrop, 12.25); Canvas.SetTop(_fillDrop, 10.5);
        canvas.Children.Add(pail);
        canvas.Children.Add(handle);
        canvas.Children.Add(_fillDrop);
        _fillShapes.Add(pail);
        _fillShapes.Add(handle);
        _swatchDots.Add(_fillDrop);
        return WrapToolToggle(canvas, "Fill (7) · Tap inside a closed area to fill it, or tap a fill to recolor it (tap again for colors)", "Fill");
    }

    private ToggleButton? _ruler;
    private bool _rulerOn;

    /// <summary>The ruler lies on the page.</summary>
    public bool RulerOn
    {
        get => _rulerOn;
        set { _rulerOn = value; if (_ruler is not null) { _ruler.IsChecked = value; UpdateChrome(); } }
    }

    /// <summary>Paper of the next sticky note, shown on its button.</summary>
    public uint NoteColor
    {
        get => _noteColor;
        set { _noteColor = value; if (_noteSheet is not null) _noteSheet.Fill = new SolidColorBrush(Colors2D.From(value)); }
    }

    public uint TapeColor
    {
        get => _tapeColor;
        set { _tapeColor = value; if (_tapeStrip is not null) _tapeStrip.Fill = new SolidColorBrush(Colors2D.From(value)); }
    }

    private ToggleButton BuildNoteButton()
    {
        // A square of paper in the current note color with its corner turned up.
        var canvas = new Canvas { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _noteSheet = new Polygon { StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round, Fill = new SolidColorBrush(Colors2D.From(_noteColor)) };
        foreach (var (x, y) in new[] { (2.0, 2.0), (16.0, 2.0), (16.0, 10.5), (10.5, 16.0), (2.0, 16.0) }) _noteSheet.Points.Add(new Windows.Foundation.Point(x, y));
        var fold = new Polyline { StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
        foreach (var (x, y) in new[] { (16.0, 10.5), (10.5, 10.5), (10.5, 16.0) }) fold.Points.Add(new Windows.Foundation.Point(x, y));
        canvas.Children.Add(_noteSheet);
        canvas.Children.Add(fold);
        _noteShapes.Add(_noteSheet);
        _noteShapes.Add(fold);
        return WrapToolToggle(canvas, "Sticky note (8) · Tap the page to put one there (tap again for colors)", "Sticky note");
    }

    private ToggleButton BuildTapeButton()
    {
        var canvas = new Canvas { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _tapeStrip = new Polygon { StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round, Fill = new SolidColorBrush(Colors2D.From(_tapeColor)) };
        foreach (var (x, y) in new[] { (1.0, 11.5), (12.5, 2.0), (17.0, 6.5), (5.5, 16.0), (4.6, 13.9), (2.6, 13.6) }) _tapeStrip.Points.Add(new Windows.Foundation.Point(x, y));
        canvas.Children.Add(_tapeStrip);
        _tapeShapes.Add(_tapeStrip);
        return WrapToolToggle(canvas, "Tape · Drag over something to hide it, tap the tape to peek (tap again for colors)", "Tape");
    }

    /// <summary>Everything that can sit on the toolbar, for the customise screen.</summary>
    public sealed record ItemInfo(string Id, string Label, string Glyph);

    public static readonly IReadOnlyDictionary<string, ItemInfo> Catalog = new Dictionary<string, ItemInfo>
    {
        ["pen"] = new("pen", "Pen (single slot with presets)", "\uE76D"),
        ["pens"] = new("pens", "Favorite pens (individual buttons)", "\uE76D"),
        ["add-pen"] = new("add-pen", "Add pen (+)", "\uE710"),
        ["highlighter"] = new("highlighter", "Highlighter", "\uE7E6"),
        ["eraser"] = new("eraser", "Eraser", "\uE75C"),
        ["lasso"] = new("lasso", "Lasso select", "\uE8B3"),
        ["text"] = new("text", "Type text", "\uE8D2"),
        ["shapes"] = new("shapes", "Shapes (auto-snap)", "\uE91B"),
        ["fill"] = new("fill", "Fill bucket", "\uE771"),
        ["note"] = new("note", "Sticky note", "\uE70B"),
        ["tape"] = new("tape", "Tape (hide and peek)", "\uE8A5"),
        ["ruler"] = new("ruler", "Ruler", "\uED5E"),
        ["insert"] = new("insert", "Insert picture, PDF and more", "\uE710"),
        ["nav"] = new("nav", "Quick switch", "\uE721"),
        ["exit-focus"] = new("exit-focus", "Exit focus mode", "\uE73F"),
        ["undo"] = new("undo", "Undo", "\uE7A7"),
        ["redo"] = new("redo", "Redo", "\uE7A6"),
        ["zoom"] = new("zoom", "Zoom", "\uE71E"),
        ["insert-space"] = new("insert-space", "Insert space", "\uE75B"),
        ["side-by-side"] = new("side-by-side", "Two pages side by side", "\uE89F"),
        ["layers"] = new("layers", "Layers", "\uE81E"),
        ["page-setup"] = new("page-setup", "Page setup", "\uE7C3"),
        ["export"] = new("export", "Export", "\uEA90"),
        ["focus"] = new("focus", "Focus mode", "\uE740"),
        ["sidebar"] = new("sidebar", "Navigator", "\uE700"),
        ["settings"] = new("settings", "Settings", "\uE713"),
        ["more"] = new("more", "More menu (always shown)", "\uE712"),
    };

    /// <summary>Button edge in DIPs: 40 normally, 48 (touch-sized) when a convertible is in tablet posture.</summary>
    public double ButtonSize { get; set; } = 40;

    private void ApplyButtonSize()
    {
        if (_dragHandle is not null)
        {
            if (_panel.Orientation == Orientation.Horizontal) { _dragHandle.Width = 16; _dragHandle.Height = Math.Max(24, ButtonSize - 4); }
            else { _dragHandle.Width = Math.Max(24, ButtonSize - 4); _dragHandle.Height = 16; }
        }
        for (int i = 0; i < _panel.Children.Count; i++)
        {
            if (_panel.Children[i] is not ButtonBase b) continue;
            bool small = ReferenceEquals(b, _addPen);
            if (small)
            {
                if (_panel.Orientation == Orientation.Horizontal) { b.Width = 28; b.Height = ButtonSize; }
                else { b.Width = ButtonSize; b.Height = 28; }
                continue;
            }
            if (!double.IsNaN(b.Width)) b.Width = ButtonSize;
            b.Height = ButtonSize;
        }
    }

    public void SetUndoState(bool canUndo, bool canRedo)
    {
        _canUndo = canUndo;
        _canRedo = canRedo;
        if (_undo is not null) _undo.IsEnabled = canUndo;
        if (_redo is not null) _redo.IsEnabled = canRedo;
    }

    public void SetActive(ToolKind kind, int pen)
    {
        _updating = true;
        ActiveKind = kind;
        ActivePen = pen;
        if (_penSlot is not null) _penSlot.IsChecked = kind == ToolKind.Pen;
        for (int i = 0; i < _penButtons.Count; i++) _penButtons[i].IsChecked = kind == ToolKind.Pen && i == pen;
        if (_highlighter is not null) _highlighter.IsChecked = kind == ToolKind.Highlighter;
        if (_eraser is not null) _eraser.IsChecked = kind == ToolKind.Eraser;
        if (_lasso is not null) _lasso.IsChecked = kind == ToolKind.Lasso;
        if (_text is not null) _text.IsChecked = kind == ToolKind.Text;
        if (_shapes is not null) _shapes.IsChecked = kind == ToolKind.Shapes;
        if (_fill is not null) _fill.IsChecked = kind == ToolKind.Fill;
        if (_note is not null) _note.IsChecked = kind == ToolKind.Note;
        if (_tape is not null) _tape.IsChecked = kind == ToolKind.Tape;
        if (_insertSpace is not null) _insertSpace.IsChecked = kind == ToolKind.InsertSpace;
        for (int i = 0; i < _toolIndicators.Count; i++)
        {
            var (btn, ind) = _toolIndicators[i];
            ind.Visibility = btn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateShapesStroke();
        _updating = false;
    }

    private void OnToolClick(ToolKind kind, int index, ToggleButton button)
    {
        if (_updating) return;
        bool wasActive = ActiveKind == kind && (kind != ToolKind.Pen || ActivePen == index || ReferenceEquals(button, _penSlot));
        SetActive(kind, index);
        if (wasActive && kind is not (ToolKind.Lasso or ToolKind.Text or ToolKind.InsertSpace))
            ToolSettingsRequested?.Invoke(kind, index, button);
        else
            ToolSelected?.Invoke(kind, index);
    }

    public static string PenGlyph(PenKind k) => k switch
    {
        PenKind.Fountain => "\uEDFB",
        PenKind.Pencil => "\uE70F",
        PenKind.Highlighter => "\uE7E6",
        PenKind.Brush => "\uE790",
        PenKind.Calligraphy => "\uEDC6",
        PenKind.Marker => "\uED64",
        PenKind.Watercolor => "\uEDA8",
        _ => "\uE76D",
    };

    private ToggleButton WrapToolToggle(UIElement face, string tip, string automationName)
    {
        bool horiz = _panel.Orientation == Orientation.Horizontal;
        var host = new Grid();
        host.Children.Add(face);
        var indicator = new Rectangle
        {
            Width = horiz ? 14 : 2.5,
            Height = horiz ? 2.5 : 14,
            RadiusX = 1.25,
            RadiusY = 1.25,
            Fill = DesignTokens.AccentBrush(ActualTheme == ElementTheme.Dark),
            HorizontalAlignment = horiz ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            VerticalAlignment = horiz ? VerticalAlignment.Bottom : VerticalAlignment.Center,
            Margin = horiz ? new Thickness(0, 0, 0, 2) : new Thickness(2, 0, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        host.Children.Add(indicator);

        var b = new ToggleButton { Content = host };
        StyleToolButton(b);
        DesignTokens.ApplySubtleToggleResources(b, ActualTheme == ElementTheme.Dark, borderlessWhenChecked: true);
        _toolIndicators.Add((b, indicator));
        ToolTipService.SetToolTip(b, tip);
        AutomationProperties.SetName(b, automationName);
        return b;
    }

    private ToggleButton ToolButton(string glyph, uint? color, string name)
    {
        double iconSize = ButtonSize <= 32 ? 15 : ButtonSize <= 36 ? 16 : 18;
        double dotSize = ButtonSize <= 32 ? 6.5 : ButtonSize <= 36 ? 7.5 : 8.5;
        var grid = new Grid();
        var icon = new FontIcon { Glyph = glyph, FontSize = iconSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(icon);
        (_faceIcon, _faceDot) = (icon, null);
        if (color is { } c)
        {
            var dot = new Ellipse
            {
                Width = dotSize, Height = dotSize,
                Fill = new SolidColorBrush(Colors2D.From(c)),
                Stroke = DesignTokens.SwatchRing(ActualTheme == ElementTheme.Dark),
                StrokeThickness = 1.0,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 5, 5),
            };
            _swatchDots.Add(dot);
            _faceDot = dot;
            grid.Children.Add(dot);
        }
        return WrapToolToggle(grid, name, name);
    }

    // Styles are applied as plain properties: a Style fetched from Application.Resources comes back as a
    // bare DependencyObject under Native AOT, and the (Style) cast throws InvalidCastException.
    internal static void StyleToolButton(ButtonBase b)
    {
        b.Width = 40; b.Height = 40; b.Padding = new Thickness(0); b.Margin = new Thickness(1.5, 1, 1.5, 1);
        b.CornerRadius = new CornerRadius(8); b.BorderThickness = new Thickness(0);
        b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.VerticalContentAlignment = VerticalAlignment.Stretch;
        UiAnimator.AttachPressFeedback(b, 0.96f);
    }

    public void RefreshTheme() => UpdateChrome();

    private void UpdateChrome()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        DesignTokens.ApplyDynamicAccentResources(_chrome, dark);
        _chrome.Background = DesignTokens.ElevatedSurface(dark, _solidChrome);
        // Glass: a capsule dock with round buttons, floating 24 DIPs off the page with pointer light and a focus edge.
        double chromeRadius = DesignTokens.PanelRadius(12, (ButtonSize + 10) / 2);
        _chrome.CornerRadius = new CornerRadius(chromeRadius);
        _chrome.BorderBrush = DesignTokens.CardBorder(dark);
        GlassEffects.AttachPanel(_chrome, (float)chromeRadius);
        GlassEffects.SetDepth(_chrome, 24f);
        for (int i = 0; i < _panel.Children.Count; i++)
        {
            if (_panel.Children[i] is not ButtonBase b) continue;
            double w = double.IsNaN(b.Width) ? ButtonSize : b.Width, h = double.IsNaN(b.Height) ? ButtonSize : b.Height;
            b.CornerRadius = new CornerRadius(DesignTokens.PanelRadius(8, Math.Min(w, h) / 2));
        }
        var accent = DesignTokens.AccentBrush(dark);
        var swatchRing = DesignTokens.SwatchRing(dark);
        if (_penPreviewBar is not null) _penPreviewBar.BorderBrush = swatchRing;
        for (int i = 0; i < _swatchDots.Count; i++) _swatchDots[i].Stroke = swatchRing;
        for (int i = 0; i < _actionButtons.Count; i++) DesignTokens.ApplyGhostButtonResources(_actionButtons[i], dark);
        for (int i = 0; i < _toolIndicators.Count; i++)
        {
            var (btn, ind) = _toolIndicators[i];
            DesignTokens.ApplySubtleToggleResources(btn, dark, borderlessWhenChecked: true);
            ind.Fill = accent;
        }
        UpdateShapesStroke();
    }

    private void UpdateShapesStroke()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Paint(_themeShapes, ActiveKind == ToolKind.Shapes);
        Paint(_fillShapes, ActiveKind == ToolKind.Fill);
        Paint(_noteShapes, ActiveKind == ToolKind.Note);
        Paint(_tapeShapes, ActiveKind == ToolKind.Tape);

        void Paint(List<Shape> shapes, bool checkedState)
        {
            if (shapes.Count == 0) return;
            var color = checkedState
                ? (dark ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0xFF, 0x14, 0x15, 0x18))
                : (dark ? Windows.UI.Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0xE0, 0x1A, 0x1A, 0x1A));
            var strokeBrush = new SolidColorBrush(color);
            for (int i = 0; i < shapes.Count; i++) shapes[i].Stroke = strokeBrush;
        }
    }

    /// <summary>Hairline color that reads cleanly on both light and dark surfaces.</summary>
    internal static Brush Divider() => DesignTokens.NeutralDivider();

    private Button ActionButton(string glyph, string name, bool small = false)
    {
        double iconSize = small ? 12 : (ButtonSize <= 32 ? 14 : ButtonSize <= 36 ? 15 : 16);
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = iconSize },
        };
        StyleToolButton(b);
        DesignTokens.ApplyGhostButtonResources(b, ActualTheme == ElementTheme.Dark);
        _actionButtons.Add(b);
        if (small) { b.Width = 28; }
        ToolTipService.SetToolTip(b, name);
        AutomationProperties.SetName(b, name);
        return b;
    }

    private UIElement Separator()
    {
        double len = Math.Max(14, Math.Round(ButtonSize * 0.44));
        return new Rectangle
        {
            Width = _panel.Orientation == Orientation.Horizontal ? 1 : len,
            Height = _panel.Orientation == Orientation.Horizontal ? len : 1,
            Margin = _panel.Orientation == Orientation.Horizontal ? new Thickness(4, 0, 4, 0) : new Thickness(0, 4, 0, 4),
            Fill = Divider(),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
    }
}
