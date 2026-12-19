using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.App.Shell;
using Nib.Core.Model;
using Windows.Foundation;

namespace Nib.App.Text;

/// <summary>
/// The bar above the text being typed: paragraph style, font, size, bold to strikethrough, text color, highlight, indent and
/// clear. Its buttons never take the focus, so the caret stays where it is; its popovers hold the edit open while they show.
/// </summary>
internal sealed class TextFormatBar
{
    private static readonly float[] s_sizes = { 8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 36, 48, 72 };
    private static readonly uint[] s_highlights = { 0xFFFFF29A, 0xFFC9F2C0, 0xFFBDE3FF, 0xFFFFD0E8, 0xFFFFDCB0, 0xFFDFD0FF };
    private static string[]? s_fonts;

    private readonly Border _bar;
    private readonly FrameworkElement _area;
    private readonly FrameworkElement _avoid;
    private readonly TextEditorOverlay _editor;
    private readonly StackPanel _items = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly TranslateTransform _translate = new();
    private readonly TextBlock _styleText = new(), _fontText = new(), _sizeText = new();
    private readonly ToggleButton _bold, _italic, _underline, _strike;
    private readonly Microsoft.UI.Xaml.Shapes.Rectangle _colorLine, _highlightLine;
    private readonly List<ButtonBase> _buttons = new();
    private readonly List<FrameworkElement> _wide = new(); // left out when the page area is narrow
    private readonly Button _styleButton, _fontButton, _sizeButton, _colorButton, _highlightButton, _outdent;
    private readonly ToggleButton _link;

    /// <summary>The pages a link can go to. Set by the window.</summary>
    public Func<System.Threading.Tasks.Task<IReadOnlyList<PageSummary>>>? Pages { get; set; }
    /// <summary>Where the text's page starts inside the area, when it isn't the area's corner.</summary>
    public Func<Point>? Origin { get; set; }
    private uint _lastHighlight = s_highlights[0];
    private bool _below;

    /// <param name="bar">The empty bar in the window.</param>
    /// <param name="area">The page area the bar stays inside.</param>
    /// <param name="avoid">The floating toolbar, which the bar does not cover.</param>
    public TextFormatBar(Border bar, FrameworkElement area, FrameworkElement avoid, TextEditorOverlay editor)
    {
        _bar = bar; _area = area; _avoid = avoid; _editor = editor;
        _bar.Child = _items;
        _bar.RenderTransform = _translate;

        _styleButton = DropButton(_styleText, "Paragraph style", 92, ShowStyles);
        _fontButton = DropButton(_fontText, "Font", 112, ShowFonts);
        _sizeButton = DropButton(_sizeText, "Font size", 46, ShowSizes);
        DesignTokens.SetTabularNumbers(_sizeText);
        _wide.Add(Divider());
        _bold = Toggle("\uE8DD", "Bold (Ctrl+B)", f => f.Bold = Flip(_bold!));
        _italic = Toggle("\uE8DB", "Italic (Ctrl+I)", f => f.Italic = Flip(_italic!));
        _underline = Toggle("\uE8DC", "Underline (Ctrl+U)", f => f.Underline = _underline!.IsChecked == true ? UnderlineType.Single : UnderlineType.None);
        _strike = Toggle("\uEDE0", "Strikethrough", f => f.Strikethrough = Flip(_strike!));
        _wide.Add(_strike);
        _wide.Add(Divider());
        _colorButton = ColorButton("\uE8D3", "Text color", out _colorLine, ShowColors);
        _highlightButton = ColorButton("\uE7E6", "Highlight", out _highlightLine, ShowHighlights);
        _link = Add(new ToggleButton { Width = 32, Content = new FontIcon { Glyph = "\uE71B", FontSize = 14 } }, "Link to a page or website");
        _link.Click += (_, _) => { _link!.IsChecked = _editor.LinkAtCaret() is not null; ShowLink(_link); };
        _wide.Add(Divider());
        _outdent = Plain("\uE290", "Decrease indent (Shift+Tab)", () => _editor.ChangeIndent(-1));
        _wide.Add(_outdent);
        _wide.Add(Plain("\uE291", "Increase indent (Tab)", () => _editor.ChangeIndent(1)));
        Plain("\uE75C", "Clear formatting", _editor.ClearFormatting);
        Divider();
        var delete = Plain("\uE74D", "Delete this note or text", _editor.Delete);
        ((FontIcon)delete.Content).Foreground = new SolidColorBrush(Colors2D.From(0xFFE04848));

        _editor.FormatChanged += Sync;
        _editor.BoundsChanged += Place;
    }

    public void ApplyTheme(bool dark, bool solid)
    {
        _bar.Background = DesignTokens.ElevatedSurface(dark, solid);
        _bar.BorderBrush = DesignTokens.CardBorder(dark);
        _bar.CornerRadius = new CornerRadius(DesignTokens.PanelRadius(10, 18));
        GlassEffects.AttachPanel(_bar, (float)_bar.CornerRadius.TopLeft, sheenRadius: 160f);
        foreach (var b in _buttons)
        {
            if (b is ToggleButton t) DesignTokens.ApplySubtleToggleResources(t, dark, borderlessWhenChecked: true);
            else DesignTokens.ApplyGhostButtonResources(b, dark);
        }
        _colorLine.Stroke = _highlightLine.Stroke = DesignTokens.SwatchRing(dark);
    }

    // ---------- building blocks

    private static FormatEffect Flip(ToggleButton b) => b.IsChecked == true ? FormatEffect.On : FormatEffect.Off;

    private T Add<T>(T b, string name, double pressScale = 0.94) where T : ButtonBase
    {
        b.Height = 30;
        b.Padding = new Thickness(0);
        b.CornerRadius = new CornerRadius(6);
        b.BorderThickness = new Thickness(0);
        b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        b.AllowFocusOnInteraction = false; // the caret stays in the text
        b.IsTabStop = false;
        ToolTipService.SetToolTip(b, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
        UiAnimator.AttachPressFeedback(b, (float)pressScale);
        _buttons.Add(b);
        _items.Children.Add(b);
        return b;
    }

    private Microsoft.UI.Xaml.Shapes.Rectangle Divider()
    {
        var d = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = 1, Height = 16, Margin = new Thickness(4, 0, 4, 0),
            Fill = Toolbar.Divider(), VerticalAlignment = VerticalAlignment.Center,
        };
        _items.Children.Add(d);
        return d;
    }

    private Button Plain(string glyph, string name, Action act)
    {
        var b = Add(new Button { Width = 32, Content = new FontIcon { Glyph = glyph, FontSize = 14 } }, name);
        b.Click += (_, _) => act();
        return b;
    }

    private ToggleButton Toggle(string glyph, string name, Action<ITextCharacterFormat> apply)
    {
        var b = Add(new ToggleButton { Width = 32, Content = new FontIcon { Glyph = glyph, FontSize = 14 } }, name);
        b.Click += (_, _) => _editor.FormatText(apply);
        return b;
    }

    private Button DropButton(TextBlock label, string name, double width, Action<Button> open)
    {
        label.FontSize = 12.5;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.VerticalAlignment = VerticalAlignment.Center;
        var face = new Grid { ColumnSpacing = 4, Padding = new Thickness(8, 0, 6, 0) };
        face.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        face.Children.Add(label);
        var chevron = new FontIcon { Glyph = "\uE70D", FontSize = 8, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        face.Children.Add(chevron);
        var b = Add(new Button { Width = width, Content = face, HorizontalContentAlignment = HorizontalAlignment.Stretch }, name, 0.97);
        b.Click += (_, _) => open(b);
        return b;
    }

    private Button ColorButton(string glyph, string name, out Microsoft.UI.Xaml.Shapes.Rectangle line, Action<Button> open)
    {
        line = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 16, Height = 4, RadiusX = 2, RadiusY = 2, StrokeThickness = 0.5 };
        var face = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        face.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        face.Children.Add(line);
        var b = Add(new Button { Width = 34, Content = face }, name);
        b.Click += (_, _) => open(b);
        return b;
    }

    // ---------- popovers

    private void Open(FlyoutBase flyout, FrameworkElement at)
    {
        _editor.HoldOpen = true;
        flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
        flyout.Closed += (_, _) =>
        {
            _editor.HoldOpen = false;
            _editor.Refocus();
        };
        flyout.ShowAt(at);
    }

    private void ShowStyles(Button at)
    {
        var menu = new MenuFlyout();
        var now = _editor.Format().Kind;
        void Item(string text, ParagraphKind kind)
        {
            if (kind == ParagraphKind.Bullet) menu.Items.Add(new MenuFlyoutSeparator());
            var i = new RadioMenuFlyoutItem { Text = text, GroupName = "kind", IsChecked = now == kind };
            if (kind is ParagraphKind.Heading1 or ParagraphKind.Heading2 or ParagraphKind.Heading3) i.FontWeight = FontWeights.SemiBold;
            i.Click += (_, _) => _editor.SetParagraphKind(kind);
            menu.Items.Add(i);
        }
        Item("Normal", ParagraphKind.Normal);
        Item("Heading 1", ParagraphKind.Heading1);
        Item("Heading 2", ParagraphKind.Heading2);
        Item("Heading 3", ParagraphKind.Heading3);
        Item("Bulleted list", ParagraphKind.Bullet);
        Item("Numbered list", ParagraphKind.Numbered);
        Open(menu, at);
    }

    private void ShowSizes(Button at)
    {
        var menu = new MenuFlyout();
        float now = _editor.Format().Style.SizePt;
        foreach (float s in s_sizes)
        {
            float size = s;
            var i = new RadioMenuFlyoutItem { Text = s.ToString("0.#", CultureInfo.CurrentCulture), GroupName = "size", IsChecked = MathF.Abs(now - s) < 0.05f };
            i.Click += (_, _) => _editor.FormatText(f => f.Size = size);
            menu.Items.Add(i);
        }
        Open(menu, at);
    }

    private void ShowFonts(Button at)
    {
        s_fonts ??= SortedFonts();
        string now = FontName(_editor.Format().Style.Font);
        var root = new StackPanel { Spacing = 8, Width = 248 };
        var find = new TextBox { PlaceholderText = "Find a font", CornerRadius = new CornerRadius(6) };
        var list = new ListView { Height = 300, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true };
        root.Children.Add(find);
        root.Children.Add(list);
        var flyout = new Flyout { Content = root };
        void Fill()
        {
            list.Items.Clear();
            foreach (string name in s_fonts ?? Array.Empty<string>())
            {
                if (find.Text.Length > 0 && !name.Contains(find.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)) continue;
                var item = new ListViewItem
                {
                    MinHeight = 34, Tag = name,
                    Content = new TextBlock { Text = name, FontFamily = new FontFamily(name), FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap },
                };
                list.Items.Add(item);
                if (name == now) list.SelectedItem = item;
            }
            if (list.SelectedItem is not null) list.ScrollIntoView(list.SelectedItem);
        }
        void Choose(string name)
        {
            _editor.FormatText(f => f.Name = name);
            flyout.Hide();
        }
        find.TextChanged += (_, _) => Fill();
        find.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter || list.Items.Count == 0) return;
            e.Handled = true;
            Choose((string)((ListViewItem)list.Items[0]).Tag);
        };
        list.ItemClick += (_, e) => { if (e.ClickedItem is TextBlock t) Choose(t.Text); else if (e.ClickedItem is ListViewItem { Tag: string n }) Choose(n); };
        root.Loaded += (_, _) =>
        {
            DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
            Fill();
        };
        Open(flyout, at);
    }

    /// <summary>One box for both: typing finds a page by name, and an address becomes a web link.</summary>
    private async void ShowLink(FrameworkElement at)
    {
        _editor.HoldOpen = true;
        IReadOnlyList<PageSummary> pages = Array.Empty<PageSummary>();
        try { if (Pages is not null) pages = await Pages(); }
        catch (Exception) { /* a web address can still be linked */ }
        if (!_editor.IsEditing) return;

        string? now = _editor.LinkAtCaret();
        var root = new StackPanel { Spacing = 8, Width = 300 };
        var find = new TextBox { PlaceholderText = "Find a page or paste a web address", CornerRadius = new CornerRadius(6) };
        if (PageLink.Web(now) is not null) find.Text = now!;
        var list = new ListView { MaxHeight = 280, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
        // The list is rebuilt while typing: rows swap at once instead of sliding on every key.
        list.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection();
        var none = new TextBlock { Text = "No page with that name", FontSize = 12.5, Opacity = 0.62, Margin = new Thickness(4, 8, 4, 8), Visibility = Visibility.Collapsed };
        root.Children.Add(find);
        root.Children.Add(list);
        root.Children.Add(none);
        var flyout = new Flyout { Content = root };
        var found = new List<(string Link, string Title)>();

        void Row(UIElement mark, string title, string detail, string link, string words)
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
            text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = 0.62, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 5, 0, 5), Tag = found.Count };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(mark);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, title + ", " + detail);
            found.Add((link, words));
            list.Items.Add(row);
        }
        void Fill()
        {
            list.Items.Clear();
            found.Clear();
            string q = find.Text.Trim();
            if (PageLink.Web(q) is { } uri) Row(new FontIcon { Glyph = "\uE774", FontSize = 14, Width = 16, Opacity = 0.72 }, q, "Web address", uri.AbsoluteUri, q);
            else
            {
                var hits = QuickSwitchFilter.FilterPages(pages, q, false, false);
                // Where the link goes now is the first row.
                if (q.Length == 0 && PageLink.TryPage(now, out long linked) && hits.FindIndex(p => p.PageId == linked) is > 0 and var at)
                {
                    var target = hits[at];
                    hits.RemoveAt(at);
                    hits.Insert(0, target);
                }
                for (int i = 0; i < hits.Count && found.Count < 30; i++)
                {
                    var p = hits[i];
                    Row(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 9, Height = 9, Margin = new Thickness(3.5, 0, 3.5, 0), Fill = new SolidColorBrush(Colors2D.From(p.SectionColor)), VerticalAlignment = VerticalAlignment.Center }, p.DisplayTitle, p.Breadcrumb, PageLink.To(p.PageId), p.DisplayTitle);
                }
            }
            none.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Choose(int i)
        {
            if (i < 0 || i >= found.Count) return;
            _editor.SetLink(found[i].Link, found[i].Title);
            flyout.Hide();
        }
        find.TextChanged += (_, _) => Fill();
        find.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            Choose(0);
        };
        list.ItemClick += (_, e) => { if (e.ClickedItem is FrameworkElement { Tag: int i }) Choose(i); };
        if (now is not null)
        {
            var off = new Button { Content = "Remove link", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
            UiAnimator.AttachPressFeedback(off);
            off.Click += (_, _) => { _editor.RemoveLink(); flyout.Hide(); };
            root.Children.Add(off);
        }
        Fill();
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        Open(flyout, at);
    }

    private static string[] SortedFonts()
    {
        var names = CanvasTextFormat.GetSystemFontFamilies();
        Array.Sort(names, StringComparer.CurrentCultureIgnoreCase);
        return names;
    }

    private void ShowColors(Button at) => ShowPalette(at, ToolFlyouts.PenColors, _editor.Format().Style.Color, null,
        c => _editor.FormatText(f => f.ForegroundColor = Colors2D.From(c)));

    private void ShowHighlights(Button at) => ShowPalette(at, s_highlights, _editor.Format().Style.Highlight, "No highlight", c =>
    {
        if (c != 0) _lastHighlight = c;
        _editor.FormatText(f => RichTextBridge.SetHighlight(f, c));
    });

    private void ShowPalette(Button at, uint[] colors, uint now, string? none, Action<uint> choose)
    {
        var root = new StackPanel { Spacing = 10, Width = 288 };
        DesignTokens.ApplyDynamicAccentResources(root);
        var flyout = new Flyout { Content = root };
        root.Children.Add(ToolFlyouts.Palette(colors, now, c => { choose(c); flyout.Hide(); }));
        if (none is not null)
        {
            var off = new Button { Content = none, HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6), IsEnabled = now != 0 };
            UiAnimator.AttachPressFeedback(off);
            off.Click += (_, _) => { choose(0); flyout.Hide(); };
            root.Children.Add(off);
        }
        root.Children.Add(AdvancedColorPicker.Create(now == 0 ? _lastHighlight : now, choose, null, out _));
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        Open(flyout, at);
    }

    /// <summary>Opens one popover for the UI check.</summary>
    internal void UiCheckOpen(string which)
    {
        switch (which)
        {
            case "style": ShowStyles(_styleButton); break;
            case "font": ShowFonts(_fontButton); break;
            case "size": ShowSizes(_sizeButton); break;
            case "color": ShowColors(_colorButton); break;
            case "highlight": ShowHighlights(_highlightButton); break;
            case "link": ShowLink(_link); break;
        }
    }

    // ---------- state and place

    private static string FontName(string? font) => string.IsNullOrEmpty(font) ? "" : font;

    private void Sync()
    {
        if (!_editor.IsEditing) return;
        var f = _editor.Format();
        _styleText.Text = f.Kind switch
        {
            ParagraphKind.Heading1 => "Heading 1", ParagraphKind.Heading2 => "Heading 2", ParagraphKind.Heading3 => "Heading 3",
            ParagraphKind.Bullet => "Bullets", ParagraphKind.Numbered => "Numbers", _ => "Normal",
        };
        _fontText.Text = FontName(f.Style.Font);
        _sizeText.Text = f.Style.SizePt > 0 ? f.Style.SizePt.ToString("0.#", CultureInfo.CurrentCulture) : "";
        _bold.IsChecked = f.Style.Bold;
        _italic.IsChecked = f.Style.Italic;
        _underline.IsChecked = f.Style.Underline;
        _strike.IsChecked = f.Style.Strikethrough;
        _outdent.IsEnabled = f.Indent > 0;
        _link.IsChecked = _editor.LinkAtCaret() is not null;
        _colorLine.Fill = new SolidColorBrush(Colors2D.From(f.Style.Color));
        _highlightLine.Fill = f.Style.Highlight == 0
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : new SolidColorBrush(Colors2D.From(f.Style.Highlight));
    }

    private void Place(Rect? editor)
    {
        if (editor is not { } r)
        {
            UiAnimator.HideOverlay(_bar, slideY: _below ? -4f : 4f, originX: 0f, originY: _below ? 0f : 1f, scaleFromOrigin: true);
            return;
        }
        if (Origin?.Invoke() is { } o) r = new Rect(r.X + o.X, r.Y + o.Y, r.Width, r.Height);
        bool wasHidden = _bar.Visibility != Visibility.Visible || UiAnimator.IsHiding(_bar);
        if (wasHidden)
        {
            UiAnimator.SetOpacity(_bar, 0f);
            _bar.Visibility = Visibility.Visible;
            foreach (var w in _wide) w.Visibility = Visibility.Visible;
            Sync();
            _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (_bar.DesiredSize.Width + 16 > _area.ActualWidth)
            {
                foreach (var w in _wide) w.Visibility = Visibility.Collapsed;
                _bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
        }
        double width = _bar.DesiredSize.Width, height = _bar.DesiredSize.Height;
        double left = Math.Clamp(r.X, 8, Math.Max(8, _area.ActualWidth - width - 8));
        double above = r.Y - height - 10, under = r.Y + r.Height + 10;
        bool fitsAbove = above >= 8 && !Covered(left, above, width, height);
        _below = !fitsAbove;
        double top = Math.Clamp(_below ? under : above, 8, Math.Max(8, _area.ActualHeight - height - 8));
        _translate.X = Math.Round(left);
        _translate.Y = Math.Round(top);
        if (wasHidden) UiAnimator.ShowOverlay(_bar, slideY: _below ? -4f : 4f, originX: 0f, originY: _below ? 0f : 1f, scaleFromOrigin: true);
    }

    private bool Covered(double x, double y, double w, double h)
    {
        if (_avoid.Visibility != Visibility.Visible || _avoid.ActualWidth <= 0) return false;
        var p = _avoid.TransformToVisual(_area).TransformPoint(new Point(0, 0));
        return x < p.X + _avoid.ActualWidth && x + w > p.X && y < p.Y + _avoid.ActualHeight && y + h > p.Y;
    }
}
