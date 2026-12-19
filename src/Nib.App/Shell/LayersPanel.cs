using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Model;
using Windows.System;

namespace Nib.App.Shell;

/// <summary>What is done to a layer from the panel.</summary>
internal enum LayerAct { Use, ShowHide, Lock, Delete, Duplicate, MergeDown, Add }

/// <summary>
/// The layers of the open page as a list beside it, the top layer first: each with a picture of what is on it. Press a row to
/// write on that layer, drag it to change the order, double-click to rename.
/// </summary>
internal sealed partial class LayersPanel : Grid
{
    public const double PanelWidth = 256;
    private const double RowHeight = 70, Spacing = 2;

    private readonly StackPanel _rows = new() { Spacing = Spacing, Padding = new Thickness(6, 2, 6, 8) };
    private readonly Grid _head = new() { Height = 44, Padding = new Thickness(14, 0, 6, 0) };
    private readonly StackPanel _foot = new() { Orientation = Orientation.Horizontal, Spacing = 2, Padding = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Border _footLine = new() { BorderThickness = new Thickness(0, 1, 0, 0) };
    private readonly TextBlock _title = new() { Text = "Layers", FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _close, _add, _copy, _merge, _delete;
    private readonly List<Row> _shown = new(); // as on screen: the top layer first
    private LayersNow? _now;
    private bool _dark;

    public Action<LayerAct, int>? Asked { get; set; }
    public Action<int, int>? Moved { get; set; }
    public Action<int, string>? Renamed { get; set; }
    public Action? CloseAsked { get; set; }

    private sealed class Row
    {
        public required int Id;
        public required Grid Root;
        public required Button Eye, Pick, Padlock;
        public required TextBlock Name;
        public required Border Frame;
        public required Image Picture;
        public PageLayer Layer = new();
    }

    public LayersPanel()
    {
        Width = PanelWidth;
        AutomationProperties.SetName(this, "Layers");
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _head.Children.Add(_title);
        _close = IconButton("\uE711", "Close layers (F7)", 12);
        _close.HorizontalAlignment = HorizontalAlignment.Right;
        _close.Click += (_, _) => CloseAsked?.Invoke();
        _head.Children.Add(_close);
        Children.Add(_head);

        var scroll = new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        SetRow(scroll, 1);
        Children.Add(scroll);

        _add = FootButton("\uE710", "New layer", LayerAct.Add);
        _copy = FootButton("\uE8C8", "Duplicate layer", LayerAct.Duplicate);
        _merge = FootButton("\uE896", "Merge into the layer below", LayerAct.MergeDown);
        _delete = FootButton("\uE74D", "Delete layer", LayerAct.Delete);
        _footLine.Child = _foot;
        SetRow(_footLine, 2);
        Children.Add(_footLine);
    }

    private Button FootButton(string glyph, string name, LayerAct act)
    {
        var b = IconButton(glyph, name, 15);
        b.Click += (_, _) => { if (_now is { } now) Asked?.Invoke(act, now.Active); };
        _foot.Children.Add(b);
        return b;
    }

    private static Button IconButton(string glyph, string name, double size)
    {
        var b = new Button
        {
            Width = 36, Height = 36, Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center, Content = new FontIcon { Glyph = glyph, FontSize = size },
        };
        UiAnimator.AttachPressFeedback(b, 0.94f);
        ToolTipService.SetToolTip(b, name);
        AutomationProperties.SetName(b, name);
        return b;
    }

    public void ApplyTheme(bool dark, bool onRight)
    {
        _dark = dark;
        Background = DesignTokens.NavigatorPane(dark);
        BorderBrush = DesignTokens.SubtleBorder(dark);
        BorderThickness = onRight ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
        _title.Foreground = DesignTokens.PrimaryText(dark);
        _footLine.BorderBrush = DesignTokens.RowDivider(dark);
        foreach (var b in new[] { _close, _add, _copy, _merge, _delete }) DesignTokens.ApplyGhostButtonResources(b, dark);
        foreach (var r in _shown) Dress(r);
        if (_now is { } now) ShowState(now);
        DesignTokens.ApplyDynamicAccentResources(this, dark);
    }

    private void Dress(Row r)
    {
        DesignTokens.ApplyGhostButtonResources(r.Eye, _dark);
        DesignTokens.ApplyGhostButtonResources(r.Pick, _dark);
        DesignTokens.ApplyGhostButtonResources(r.Padlock, _dark);
        r.Name.Foreground = DesignTokens.PrimaryText(_dark);
    }

    public void Show(LayersNow now)
    {
        if (_drag is not null) return; // shown again when it is dropped
        _now = now;
        bool same = _shown.Count == now.Layers.Count;
        for (int i = 0; same && i < _shown.Count; i++) same = _shown[i].Id == now.Layers[^(i + 1)].Id;
        if (!same)
        {
            var old = _shown.ToDictionary(r => r.Id);
            _shown.Clear();
            _rows.Children.Clear();
            for (int i = now.Layers.Count - 1; i >= 0; i--)
            {
                var r = old.GetValueOrDefault(now.Layers[i].Id) ?? MakeRow(now.Layers[i].Id);
                r.Root.TranslationTransition = null;
                r.Root.Translation = default;
                _shown.Add(r);
                _rows.Children.Add(r.Root);
            }
        }
        ShowState(now);
    }

    private void ShowState(LayersNow now)
    {
        for (int i = 0; i < _shown.Count; i++)
        {
            var r = _shown[i];
            var l = r.Layer = now.Layers[^(i + 1)];
            bool active = l.Id == now.Active;
            r.Root.Background = active ? DesignTokens.AccentSubtleFill(_dark) : null;
            r.Frame.BorderBrush = active ? DesignTokens.AccentBrush(_dark) : DesignTokens.CardBorder(_dark);
            r.Frame.BorderThickness = new Thickness(active ? 2 : 1);
            r.Frame.Opacity = l.Hidden ? 0.4 : 1;
            r.Name.Text = l.Name;
            r.Name.Opacity = l.Hidden ? 0.5 : 1;
            r.Name.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            Set(r.Eye, l.Hidden ? "\uED1A" : "\uE7B3", l.Hidden ? 0.45 : 0.9, (l.Hidden ? "Show " : "Hide ") + l.Name);
            Set(r.Padlock, l.Locked ? "\uE72E" : "\uE785", l.Locked ? 0.9 : 0.35, (l.Locked ? "Unlock " : "Lock ") + l.Name);
            AutomationProperties.SetName(r.Pick, active ? l.Name + ", writing on this layer" : "Write on " + l.Name);
        }
        _add.IsEnabled = _copy.IsEnabled = now.Layers.Count < PageLayers.Max;
        _delete.IsEnabled = now.Layers.Count > 1;
        _merge.IsEnabled = now.Layers[0].Id != now.Active;

        static void Set(Button b, string glyph, double opacity, string name)
        {
            var icon = (FontIcon)b.Content;
            icon.Glyph = glyph;
            icon.Opacity = opacity;
            ToolTipService.SetToolTip(b, name);
            AutomationProperties.SetName(b, name);
        }
    }

    public void SetPicture(int layer, ImageSource? picture, uint paper)
    {
        foreach (var r in _shown)
            if (r.Id == layer)
            {
                r.Picture.Source = picture;
                r.Frame.Background = new SolidColorBrush(Colors2D.From(paper | 0xFF000000u));
            }
    }

    private Row MakeRow(int id)
    {
        var root = new Grid { Height = RowHeight, CornerRadius = new CornerRadius(8), Padding = new Thickness(2, 0, 2, 0) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var eye = IconButton("\uE7B3", "", 14);
        eye.Click += (_, _) => Asked?.Invoke(LayerAct.ShowHide, id);
        root.Children.Add(eye);

        var picture = new Image { Stretch = Stretch.Uniform };
        var frame = new Border { Width = 58, Height = 62, CornerRadius = new CornerRadius(4), Child = picture };
        var name = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        var inside = new Grid { ColumnSpacing = 10 };
        inside.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inside.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inside.Children.Add(frame);
        SetColumn(name, 1);
        inside.Children.Add(name);
        var pick = new Button
        {
            Content = inside, Height = RowHeight - 4, Padding = new Thickness(3, 0, 4, 0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ManipulationMode = ManipulationModes.None, // a finger drags the row too
        };
        ToolTipService.SetToolTip(pick, "Drag to change the order, double-click to rename");
        SetColumn(pick, 1);
        root.Children.Add(pick);

        var padlock = IconButton("\uE785", "", 13);
        padlock.Click += (_, _) => Asked?.Invoke(LayerAct.Lock, id);
        SetColumn(padlock, 2);
        root.Children.Add(padlock);

        var row = new Row { Id = id, Root = root, Eye = eye, Pick = pick, Padlock = padlock, Name = name, Frame = frame, Picture = picture };
        pick.Click += (_, _) => { if (!_dragged) Asked?.Invoke(LayerAct.Use, id); };
        pick.DoubleTapped += (_, e) => { e.Handled = true; Rename(row); };
        pick.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.F2) { e.Handled = true; Rename(row); }
            else if (e.Key == VirtualKey.Delete && _delete.IsEnabled) { e.Handled = true; Asked?.Invoke(LayerAct.Delete, id); }
        };
        pick.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) => Press(row, e)), handledEventsToo: true);
        pick.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) => Drag(e)), handledEventsToo: true);
        pick.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => Let(keep: true)), handledEventsToo: true);
        pick.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => Let(keep: false)), handledEventsToo: true);

        root.ContextRequested += (_, e) => { e.Handled = true; ShowMenu(row); };
        Dress(row);
        return row;
    }

    private void ShowMenu(Row row)
    {
        if (_now is not { } now) return;
        int id = row.Id, at = _shown.IndexOf(row);
        var menu = new MenuFlyout();
        MenuKit.Item(menu, "Rename", "\uE8AC", () => Rename(row), shortcutText: "F2");
        MenuKit.Item(menu, "Duplicate", "\uE8C8", () => Asked?.Invoke(LayerAct.Duplicate, id), enabled: now.Layers.Count < PageLayers.Max);
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Move up", "\uE70E", () => Moved?.Invoke(id, +1), enabled: at > 0);
        MenuKit.Item(menu, "Move down", "\uE70D", () => Moved?.Invoke(id, -1), enabled: at < _shown.Count - 1);
        MenuKit.Item(menu, "Merge into the layer below", "\uE896", () => Asked?.Invoke(LayerAct.MergeDown, id), enabled: at < _shown.Count - 1);
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Delete layer", "\uE74D", () => Asked?.Invoke(LayerAct.Delete, id), enabled: now.Layers.Count > 1);
        menu.ShowAt(row.Padlock);
    }

    private void Rename(Row row)
    {
        var inside = (Grid)row.Pick.Content;
        if (inside.Children.Count > 2) return;
        string was = row.Layer.Name;
        var box = new TextBox { Text = was, FontSize = 13, MinWidth = 0, MinHeight = 0, Height = 32, MaxLength = 60, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, "Layer name");
        // Over the row and not in its button: a button takes the space key and the clicks for itself.
        SetColumn(box, 1);
        box.Margin = new Thickness(69, 0, 2, 0);
        row.Root.Children.Add(box);
        row.Name.Visibility = Visibility.Collapsed;
        bool done = false;
        void End(bool keep)
        {
            if (done) return;
            done = true;
            string text = box.Text.Trim();
            row.Root.Children.Remove(box);
            row.Name.Visibility = Visibility.Visible;
            if (keep && text.Length > 0 && text != was) Renamed?.Invoke(row.Id, text);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
            e.Handled = true;
            End(e.Key == VirtualKey.Enter);
            row.Pick.Focus(FocusState.Programmatic);
        };
        box.LostFocus += (_, _) => End(keep: true);
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
    }

    // ---- changing the order ----

    private Row? _drag;
    private bool _dragged; // the press became a drag: lifting is no click
    private Row? _pressed;
    private double _pressY;
    private int _dropAt;

    private void Press(Row row, PointerRoutedEventArgs e)
    {
        _dragged = false;
        _pressed = e.GetCurrentPoint(_rows).Properties.PointerUpdateKind is PointerUpdateKind.LeftButtonPressed || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse ? row : null;
        _pressY = e.GetCurrentPoint(_rows).Position.Y;
    }

    private void Drag(PointerRoutedEventArgs e)
    {
        if (_pressed is null) return;
        double dy = e.GetCurrentPoint(_rows).Position.Y - _pressY;
        if (_drag is null)
        {
            if (Math.Abs(dy) < 6 || _shown.Count < 2) return;
            _drag = _pressed;
            _dragged = true;
            _dropAt = _shown.IndexOf(_drag);
            _drag.Root.TranslationTransition = null;
            Canvas.SetZIndex(_drag.Root, 1);
            _drag.Root.Opacity = 0.85;
            foreach (var r in _shown) if (r != _drag) r.Root.TranslationTransition = UiAnimator.MicroEnabled ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(160) } : null;
        }
        const double step = RowHeight + Spacing;
        int from = _shown.IndexOf(_drag);
        // Past the ends the row follows less and less.
        double min = -from * step, max = (_shown.Count - 1 - from) * step;
        double at = dy < min ? min - Soft(min - dy) : dy > max ? max + Soft(dy - max) : dy;
        _drag.Root.Translation = new Vector3(0, (float)at, 0);
        _dropAt = Math.Clamp(from + (int)Math.Round(dy / step), 0, _shown.Count - 1);
        for (int i = 0; i < _shown.Count; i++)
        {
            if (i == from) continue;
            float shift = i > from && i <= _dropAt ? -(float)step : i < from && i >= _dropAt ? (float)step : 0;
            if (_shown[i].Root.Translation.Y != shift) _shown[i].Root.Translation = new Vector3(0, shift, 0);
        }

        static double Soft(double past) => past * 30 / (30 + past);
    }

    private void Let(bool keep)
    {
        _pressed = null;
        if (_drag is not { } row) return;
        _drag = null;
        Canvas.SetZIndex(row.Root, 0);
        row.Root.Opacity = 1;
        int steps = _shown.IndexOf(row) - _dropAt; // up the list is up the stack
        if (keep && steps != 0) { Moved?.Invoke(row.Id, steps); return; } // the rows come back in their new order
        row.Root.TranslationTransition = UiAnimator.MicroEnabled ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(160) } : null;
        foreach (var r in _shown) r.Root.Translation = default;
    }

    /// <summary>For the --ui-check run: the names from top to bottom, and how many rows have a picture.</summary>
    internal (string[] Names, int Pictures) UiCheckRows => (_shown.Select(r => r.Name.Text).ToArray(), _shown.Count(r => r.Picture.Source is not null));
}
