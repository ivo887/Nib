using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Rendering;

namespace Nib.App.Shell;

/// <summary>
/// The "more colors" part of every color popover (pens, highlighter, fill, selection recolor): the recent custom colors,
/// an eyedropper that takes a color from the page, and a full color picker (spectrum, hue, RGB/HSV channels and hex).
/// Recent colors are shared by all tools; the window points <see cref="Recent"/> at its settings and saves on <see cref="RecentChanged"/>.
/// The picker itself is created the first time it is opened, so popovers stay quick to show.
/// </summary>
internal static class AdvancedColorPicker
{
    private static readonly string EyedropperGlyph = ((char)0xEF3C).ToString();
    private static readonly string SpectrumGlyph = ((char)0xE790).ToString();
    private const int RecentShown = 6;

    /// <summary>Recent custom colors, newest first (the window's settings list).</summary>
    public static List<uint> Recent { get; set; } = new();

    /// <summary>Raised on the UI thread when <see cref="Recent"/> changed.</summary>
    public static event Action? RecentChanged;

    /// <summary>Adds a color picked from the spectrum, hex or the page to the shared recent colors.</summary>
    public static void Remember(uint color)
    {
        if (RecentColors.Push(Recent, color)) RecentChanged?.Invoke();
    }

    /// <summary>Lets the popover move the picker when its color changes elsewhere (a palette swatch, a preset).</summary>
    public sealed class Handle
    {
        internal Action<uint>? SyncAction;
        public void Sync(uint color) => SyncAction?.Invoke(color | 0xFF000000u);
    }

    public static uint ToArgb(Windows.UI.Color c) => 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

    /// <param name="initial">The tool's current color.</param>
    /// <param name="changed">Called with every new color (live while dragging in the spectrum).</param>
    /// <param name="pickFromPage">Arms the eyedropper; null hides it.</param>
    /// <param name="expanded">Show the full picker straight away.</param>
    public static FrameworkElement Create(uint initial, Action<uint> changed, Action? pickFromPage, out Handle handle, bool expanded = false)
    {
        var h = new Handle();
        handle = h;
        uint current = initial | 0xFF000000u;
        uint? custom = null; // last color chosen in the picker, remembered when it closes
        bool syncing = false;
        ColorPicker? picker = null;

        var root = new StackPanel { Spacing = 8 };
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var recentPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(recentPanel);

        void Choose(uint c, bool fromPicker)
        {
            current = c | 0xFF000000u;
            if (fromPicker) custom = current;
            changed(current);
        }

        void RebuildRecent()
        {
            recentPanel.Children.Clear();
            bool dark = root.ActualTheme == ElementTheme.Dark;
            if (Recent.Count == 0)
            {
                recentPanel.Children.Add(new TextBlock
                {
                    Text = "Recent colors appear here",
                    FontSize = 11.5,
                    Opacity = 0.55,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                return;
            }
            for (int i = 0; i < Recent.Count && i < RecentShown; i++)
            {
                uint c = Recent[i];
                var b = new Button
                {
                    Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    Content = new Microsoft.UI.Xaml.Shapes.Ellipse
                    {
                        Width = 20, Height = 20, StrokeThickness = 1,
                        Fill = new SolidColorBrush(Colors2D.From(c)),
                        Stroke = DesignTokens.SwatchRing(dark),
                    },
                };
                DesignTokens.ApplyGhostButtonResources(b, dark);
                string name = "Recent color " + ColorUtil.ToHex(c);
                ToolTipService.SetToolTip(b, name);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
                UiAnimator.AttachPressFeedback(b, 0.92f);
                b.Click += (_, _) => { Choose(c, fromPicker: false); h.Sync(c); };
                recentPanel.Children.Add(b);
            }
        }

        if (pickFromPage is not null)
        {
            var pick = IconButton(EyedropperGlyph, "Pick a color from the page (then tap any ink or fill)");
            pick.Click += (_, _) => pickFromPage();
            Grid.SetColumn(pick, 1);
            row.Children.Add(pick);
        }

        var more = new ToggleButton
        {
            Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
            Content = new FontIcon { Glyph = SpectrumGlyph, FontSize = 14 },
        };
        ToolTipService.SetToolTip(more, "More colors: spectrum, RGB, HSV and hex");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, "More colors");
        UiAnimator.AttachPressFeedback(more, 0.94f);
        Grid.SetColumn(more, 2);
        row.Children.Add(more);
        root.Children.Add(row);

        var pickerHost = new Border { Visibility = Visibility.Collapsed };
        root.Children.Add(pickerHost);

        void RememberCustom()
        {
            if (custom is { } c) { custom = null; Remember(c); }
        }

        void ShowPicker(bool show)
        {
            if (show && picker is null)
            {
                picker = new ColorPicker
                {
                    ColorSpectrumShape = ColorSpectrumShape.Box,
                    IsAlphaEnabled = false,
                    IsColorPreviewVisible = true,
                    IsColorSliderVisible = true,
                    IsColorChannelTextInputVisible = true,
                    IsHexInputVisible = true,
                    IsMoreButtonVisible = true,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Color = Colors2D.From(current),
                };
                picker.ColorChanged += (_, e) =>
                {
                    if (syncing) return;
                    uint c = ToArgb(e.NewColor);
                    if (c != current) Choose(c, fromPicker: true);
                };
                pickerHost.Child = picker;
            }
            pickerHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) RememberCustom();
        }

        h.SyncAction = c =>
        {
            if (c == current && (picker is null || ToArgb(picker.Color) == c)) return;
            current = c;
            if (picker is null) return;
            syncing = true;
            try { picker.Color = Colors2D.From(c); }
            finally { syncing = false; }
        };

        more.Checked += (_, _) => ShowPicker(true);
        more.Unchecked += (_, _) => ShowPicker(false);
        if (expanded) more.IsChecked = true;

        void OnRecentChanged() => RebuildRecent();
        root.Loaded += (_, _) =>
        {
            bool dark = root.ActualTheme == ElementTheme.Dark;
            DesignTokens.ApplySubtleToggleResources(more, dark);
            RecentChanged -= OnRecentChanged;
            RecentChanged += OnRecentChanged;
            RebuildRecent();
        };
        root.ActualThemeChanged += (_, _) =>
        {
            DesignTokens.ApplySubtleToggleResources(more, root.ActualTheme == ElementTheme.Dark);
            RebuildRecent();
        };
        root.Unloaded += (_, _) =>
        {
            RecentChanged -= OnRecentChanged;
            RememberCustom(); // the popover closed
        };
        RebuildRecent();
        return root;

        Button IconButton(string glyph, string tip)
        {
            var b = new Button
            {
                Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            };
            root.Loaded += (_, _) => DesignTokens.ApplyGhostButtonResources(b, root.ActualTheme == ElementTheme.Dark);
            ToolTipService.SetToolTip(b, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, "Pick a color from the page");
            UiAnimator.AttachPressFeedback(b, 0.94f);
            return b;
        }
    }
}
